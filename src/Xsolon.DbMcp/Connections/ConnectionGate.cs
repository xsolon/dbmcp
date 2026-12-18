using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Xsolon.DbMcp.Connections;

/// <summary>Where a call was when its time ran out, so the timeout can say what it was doing.</summary>
internal enum CallPhase
{
    Waiting,
    Connecting,
    Running,
}

/// <summary>Opening a connection failed, after any retries. Nothing was sent.</summary>
internal sealed class ConnectFailedException : Exception
{
    public ConnectFailedException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Calls queue here, one at a time per key (per login on Postgres, per connection and database on SQL Server), so
/// one session never holds two connections on a login at once. Inside its turn a call opens a new connection for
/// each thing it does and closes it: there is no pool, and an idle session holds nothing, not even a key's queue.
/// </summary>
internal sealed class ConnectionGate
{
    /// <summary>The waits before each retry of a transient failure to open: three retries, 7 s in all.</summary>
    internal static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    /// <summary>A key's queue, kept while a call holds it or waits for it. A key comes from the call's arguments (the
    /// database on SQL Server), so a queue kept after its last call would let each new name leave one behind.</summary>
    private readonly Dictionary<string, Queue> _gates = new(StringComparer.Ordinal);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public ConnectionGate()
        : this(Task.Delay)
    {
    }

    /// <param name="delay">The wait between retries; tests pass one that doesn't sleep.</param>
    internal ConnectionGate(Func<TimeSpan, CancellationToken, Task> delay)
    {
        _delay = delay;
    }

    /// <summary>Runs <paramref name="body"/> when it is this key's turn. The wait counts toward the call's
    /// budget (<paramref name="cancellationToken"/>), and the phase says the call was waiting.</summary>
    public async Task<T> RunAsync<T>(string key, CallState state, Func<CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        Queue queue = Join(key);
        try
        {
            state.Phase = CallPhase.Waiting;
            await queue.Turn.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await body(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                queue.Turn.Release();
            }
        }
        finally
        {
            Leave(key, queue);
        }
    }

    /// <summary>The keys with a call that holds or waits for their turn.</summary>
    internal int QueueCount
    {
        get
        {
            lock (_gates)
            {
                return _gates.Count;
            }
        }
    }

    private Queue Join(string key)
    {
        lock (_gates)
        {
            if (!_gates.TryGetValue(key, out Queue? queue))
            {
                queue = new Queue();
                _gates.Add(key, queue);
            }

            queue.Calls++;
            return queue;
        }
    }

    private void Leave(string key, Queue queue)
    {
        lock (_gates)
        {
            if (--queue.Calls == 0)
            {
                _gates.Remove(key);
            }
        }
    }

    /// <summary>A key's turn, and how many calls hold it or wait for it. Both change only under the lock.</summary>
    private sealed class Queue
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);

        public int Calls { get; set; }
    }

    /// <summary>
    /// Opens a new connection. A transient failure to open (the engine decides which) is retried after 1 s, 2 s
    /// and 4 s; a statement is never retried, because nothing here sends one. Each attempt's connect timeout is cut to
    /// what is left of the call's budget, because Npgsql doesn't stop connecting when the budget's token is cancelled:
    /// once the TCP connection is up, it waits for the server's first reply until its own timeout.
    /// </summary>
    public async Task<DbConnection> OpenAsync(IDbEngine engine, string connectionString, string target, CallState state, CancellationToken cancellationToken)
    {
        state.Phase = CallPhase.Connecting;
        TimeSpan waited = TimeSpan.Zero;
        for (int attempt = 1; ; attempt++)
        {
            DbConnection connection;
            try
            {
                connection = engine.CreateConnection(AttemptConnectionString(engine, connectionString, state, cancellationToken));
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                throw Refused(target, ex);
            }

            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                state.Phase = CallPhase.Running;
                return connection;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await connection.DisposeAsync().ConfigureAwait(false);

                // The call's time ran out, or the client cancelled it. SqlClient can say so with a SqlException, which
                // is neither retried nor a failure to connect: the caller says what ran out.
                cancellationToken.ThrowIfCancellationRequested();
                if (engine.IsTransientConnectFailure(ex) && attempt <= RetryDelays.Length)
                {
                    TimeSpan delay = RetryDelays[attempt - 1];
                    await _delay(delay, cancellationToken).ConfigureAwait(false);
                    waited += delay;
                    continue;
                }

                string message = $"couldn't connect to {target}: {engine.DescribeFailure(ex)}";
                string? advice = engine.ExplainConnectFailure(ex, attempt, waited);
                throw new ConnectFailedException(advice is null ? message : $"{message}\n{advice}", ex);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>The time a call's budget leaves an attempt to connect, past which the budget always runs out first.</summary>
    internal static readonly TimeSpan BudgetMargin = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The string an attempt opens with: its connect timeout no longer than what is left of the call's budget, plus
    /// <see cref="BudgetMargin"/>, in whole seconds rounded up, as Npgsql takes it. The margin makes the budget run out
    /// first, so the call says it timed out, not that the server didn't answer. Unchanged for a call without a budget.
    /// </summary>
    internal static string AttemptConnectionString(IDbEngine engine, string connectionString, CallState state, CancellationToken cancellationToken)
    {
        if (state.Left?.Invoke() is not TimeSpan left)
        {
            return connectionString;
        }

        cancellationToken.ThrowIfCancellationRequested();
        double seconds = Math.Ceiling((left + BudgetMargin).TotalSeconds);
        return engine.LimitConnectTimeout(connectionString, (int)Math.Clamp(seconds, 1, int.MaxValue));
    }

    /// <summary>
    /// For a login refused for its password: what the configured string's password may have lost to an unquoted ';'.
    /// The string the call opened with was rebuilt by the provider, so only the configured one shows whether the
    /// password was quoted. Null when there is nothing to add, or should explaining fail.
    /// </summary>
    internal static string? LoginHint(IDbEngine engine, Exception? failure, string configured)
    {
        if (failure is null)
        {
            return null;
        }

        try
        {
            return engine.ExplainLoginFailure(failure, configured);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// The provider refused the string as it built or created a connection, before anything was sent: settings that
    /// don't go together. The registry makes such a connection unavailable at startup, so this is the guard behind it.
    /// The provider's message isn't shown, because it may quote the string.
    /// </summary>
    internal static ConnectFailedException Refused(string target, Exception refusal) =>
        new($"couldn't connect to {target}: the provider refused the connection string before connecting " +
            $"({refusal.GetType().Name}), as it does for settings that don't go together. Nothing was sent", refusal);
}

/// <summary>A call's mutable state: the phase it is in, for its timeout message.</summary>
internal sealed class CallState
{
    public CallPhase Phase { get; set; } = CallPhase.Waiting;

    /// <summary>What is left of the call's budget, or null for a call without one.</summary>
    public Func<TimeSpan>? Left { get; init; }

    /// <summary>A state whose budget of <paramref name="seconds"/> starts now.</summary>
    public static CallState WithBudget(int seconds)
    {
        long start = Stopwatch.GetTimestamp();
        TimeSpan budget = TimeSpan.FromSeconds(seconds);
        return new CallState { Left = () => budget - Stopwatch.GetElapsedTime(start) };
    }
}

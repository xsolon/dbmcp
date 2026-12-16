using System;
using System.Collections.Concurrent;
using System.Data.Common;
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
/// each thing it does and closes it: there is no pool, and an idle session holds nothing.
/// </summary>
internal sealed class ConnectionGate
{
    /// <summary>The waits before each retry of a transient failure to open: three retries, 7 s in all.</summary>
    internal static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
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
        SemaphoreSlim gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        state.Phase = CallPhase.Waiting;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await body(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Opens a new connection. A transient failure to open (the engine decides which) is retried after 1 s, 2 s
    /// and 4 s; a statement is never retried, because nothing here sends one.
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
                connection = engine.CreateConnection(connectionString);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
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
}

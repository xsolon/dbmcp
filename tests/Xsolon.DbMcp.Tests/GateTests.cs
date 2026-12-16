using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Sql;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class GateTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Two_connections_with_one_login_run_one_after_the_other()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(
            ("dev", "server=pg1;user=dev_x;database=app", false),
            ("test", "server=pg1;user=dev_x;database=app_test", false)));
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnExecute = async (query, _) =>
        {
            if (query == "SELECT 1")
            {
                firstRunning.SetResult();
                await releaseFirst.Task;
            }
        };

        Task<string> first = runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None);
        await firstRunning.Task.WaitAsync(Patience);
        Task<string> second = runner.ExecuteQueryAsync("test", "SELECT 2", null, null, null, null, CancellationToken.None);

        await Task.Delay(200);
        Assert.False(second.IsCompleted);
        Assert.Equal(["SELECT 1"], engine.Executed);

        releaseFirst.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Patience);
        Assert.Equal(["SELECT 1", "SELECT 2"], engine.Executed);
    }

    [Fact]
    public async Task Different_logins_run_in_parallel()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(
            ("dev", "server=pg1;user=dev_x;database=app", false),
            ("other", "server=pg1;user=dev_y;database=app", false)));
        var bothRunning = new CountdownEvent(2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnExecute = async (_, _) =>
        {
            bothRunning.Signal();
            await release.Task;
        };

        Task<string> one = runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None);
        Task<string> two = runner.ExecuteQueryAsync("other", "SELECT 2", null, null, null, null, CancellationToken.None);

        Assert.True(bothRunning.Wait(Patience));
        release.SetResult();
        await Task.WhenAll(one, two).WaitAsync(Patience);
    }

    [Fact]
    public async Task The_role_limit_is_retried_three_times_and_then_explained()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)));
        engine.OnOpen = (_, _) => throw new FakeTransientException();

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None));

        Assert.Equal(1 + ConnectionGate.RetryDelays.Length, engine.OpenAttempts.Count);
        Assert.Contains("couldn't connect", ex.Message);
        Assert.Contains("connection limit is reached (tried 4 times)", ex.Message);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task A_transient_failure_that_clears_is_invisible()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)));
        int failures = 2;
        engine.OnOpen = (_, _) => Interlocked.Decrement(ref failures) >= 0 ? throw new FakeTransientException() : Task.CompletedTask;

        string result = await runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None);

        Assert.Equal("ran: SELECT 1", result);
        Assert.Equal(3, engine.OpenAttempts.Count);
    }

    [Fact]
    public async Task Any_other_failure_to_open_is_not_retried()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)));
        engine.OnOpen = (_, _) => throw new InvalidOperationException("password authentication failed");

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None));

        Assert.Single(engine.OpenAttempts);
        Assert.Contains("password authentication failed", ex.Message);
    }

    [Fact]
    public async Task A_call_that_times_out_waiting_says_it_was_waiting()
    {
        var (runner, engine, _) = Fixtures.Runner(
            Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)),
            limits => { limits.CommandTimeoutSeconds = 1; limits.ToolCallTimeoutSeconds = 2; });
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnExecute = async (query, _) =>
        {
            if (query == "SELECT 1")
            {
                firstRunning.SetResult();
                await releaseFirst.Task;
            }
        };

        Task<string> first = runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None);
        await firstRunning.Task.WaitAsync(Patience);
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 2", null, null, null, null, CancellationToken.None));
        releaseFirst.SetResult();
        await first.WaitAsync(Patience);

        Assert.Equal(
            "timed out after 2 s waiting for this session's other call on the same login (pg1 as dev_x (connection 'dev')) to finish. " +
            "Calls on one Postgres login run one at a time, whatever their database. Nothing was sent.",
            ex.Message);
        Assert.DoesNotContain("SELECT 2", engine.Executed);
    }

    /// <summary>Issue 31: on SQL Server the queue is per connection and database, not per login.</summary>
    [Fact]
    public async Task On_SQL_Server_a_call_that_times_out_waiting_names_the_connection_and_database()
    {
        var (runner, engine, _) = Fixtures.Runner(
            Fixtures.SettingsFor("sqlserver", ("ss", "server=ss1;user=dev_x;database=app", false)),
            limits => { limits.CommandTimeoutSeconds = 1; limits.ToolCallTimeoutSeconds = 2; },
            engine: new FakeEngine("sqlserver", SqlDialect.TSql));
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnExecute = async (query, _) =>
        {
            if (query == "SELECT 1")
            {
                firstRunning.SetResult();
                await releaseFirst.Task;
            }
        };

        Task<string> first = runner.ExecuteQueryAsync("ss", "SELECT 1", null, null, null, null, CancellationToken.None);
        await firstRunning.Task.WaitAsync(Patience);
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("ss", "SELECT 2", null, null, null, null, CancellationToken.None));
        releaseFirst.SetResult();
        await first.WaitAsync(Patience);

        Assert.Equal(
            "timed out after 2 s waiting for this session's other call on the same connection and database " +
            "(ss1 as dev_x (connection 'ss'), database app) to finish. Nothing was sent.",
            ex.Message);
    }

    /// <summary>Issue 25: SqlClient reports a command its token cancelled as a SqlException, which came back as the
    /// provider's "Operation cancelled by user" instead of the budget's timeout. Any exception is the timeout once the
    /// budget has run out.</summary>
    [Theory]
    [InlineData("provider error")]
    [InlineData("other exception")]
    [InlineData("cancellation")]
    public async Task A_budget_that_runs_out_while_running_is_the_timeout_whatever_the_provider_throws(string thrown)
    {
        var (runner, engine, _) = Fixtures.Runner(
            Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)),
            limits => { limits.CommandTimeoutSeconds = 1; limits.ToolCallTimeoutSeconds = 2; });
        engine.OnExecute = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException) when (thrown != "cancellation")
            {
                throw thrown == "provider error" ? new FakeDbException() : new InvalidOperationException("The connection is broken.");
            }
        };

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None));

        Assert.Equal(
            "the call ran past its 2 s budget and was cancelled; a transaction it held was rolled back. " +
            "Pass timeoutSeconds, up to 600, for a longer statement.",
            ex.Message);
    }

    /// <summary>A budget that runs out while connecting is the timeout too. The open isn't retried, even when the
    /// provider's error looks transient, and isn't said as a failure to connect.</summary>
    [Theory]
    [InlineData("transient")]
    [InlineData("provider error")]
    public async Task A_budget_that_runs_out_while_connecting_is_the_timeout_and_isnt_retried(string thrown)
    {
        var (runner, engine, _) = Fixtures.Runner(
            Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)),
            limits => { limits.CommandTimeoutSeconds = 1; limits.ToolCallTimeoutSeconds = 2; });
        engine.OnOpen = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                throw thrown == "transient" ? new FakeTransientException() : new FakeDbException();
            }
        };

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None));

        Assert.Equal("timed out after 2 s connecting to pg1 as dev_x (connection 'dev'). Nothing was sent.", ex.Message);
        Assert.Single(engine.OpenAttempts);
        Assert.Empty(engine.Executed);
    }

    /// <summary>A message the engine says as the budget runs out is kept: it can say that what ran may have been
    /// committed, which "a transaction it held was rolled back" would contradict.</summary>
    [Fact]
    public async Task A_message_the_engine_says_as_the_budget_runs_out_is_kept()
    {
        var (runner, engine, _) = Fixtures.Runner(
            Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)),
            limits => { limits.CommandTimeoutSeconds = 1; limits.ToolCallTimeoutSeconds = 2; });
        engine.OnExecute = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                throw new McpException("What ran may have been committed.");
            }
        };

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None));

        Assert.Equal("What ran may have been committed.", ex.Message);
    }

    [Fact]
    public async Task A_call_the_client_cancels_is_cancelled_whatever_the_provider_throws()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)));
        engine.OnExecute = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                throw new FakeDbException();
            }
        };
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        OperationCanceledException ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, cancel.Token));

        Assert.Equal(cancel.Token, ex.CancellationToken);
    }

    /// <summary>Issue 31: the SQL Server key holds the call's database argument, checked only once the call opens, so
    /// every name an agent tried left a queue behind. A key keeps its queue only while a call holds or waits for it.</summary>
    [Fact]
    public async Task A_key_keeps_its_queue_only_while_a_call_holds_or_waits_for_it()
    {
        var gate = new ConnectionGate((_, _) => Task.CompletedTask);
        var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> first = gate.RunAsync("a", new CallState(), async _ =>
        {
            firstRunning.SetResult();
            await releaseFirst.Task;
            return 1;
        }, CancellationToken.None);
        await firstRunning.Task.WaitAsync(Patience);
        Task<int> second = gate.RunAsync("a", new CallState(), _ => Task.FromResult(2), CancellationToken.None);
        Assert.Equal(3, await gate.RunAsync("b", new CallState(), _ => Task.FromResult(3), CancellationToken.None));

        Assert.Equal(1, gate.QueueCount);
        Assert.False(second.IsCompleted);
        releaseFirst.SetResult();
        int[] results = await Task.WhenAll(first, second).WaitAsync(Patience);
        Assert.Equal([1, 2], results);
        Assert.Equal(0, gate.QueueCount);
    }

    [Fact]
    public async Task Calls_that_fail_or_give_up_waiting_leave_no_queue_behind()
    {
        var gate = new ConnectionGate((_, _) => Task.CompletedTask);
        var engine = new SqlServerEngine();
        for (int i = 0; i < 50; i++)
        {
            string key = engine.GateKey("ss", "Server=ss1;User ID=dev_x", $"no_such_database_{i}");
            await Assert.ThrowsAsync<McpException>(() =>
                gate.RunAsync<int>(key, new CallState(), _ => throw new McpException("no database of that name"), CancellationToken.None));
        }

        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> holder = gate.RunAsync("held", new CallState(), async _ =>
        {
            holding.SetResult();
            await release.Task;
            return 1;
        }, CancellationToken.None);
        await holding.Task.WaitAsync(Patience);
        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.RunAsync("held", new CallState(), _ => Task.FromResult(2), giveUp.Token));
        release.SetResult();
        await holder.WaitAsync(Patience);

        Assert.Equal(0, gate.QueueCount);
    }

    /// <summary>Issue 30's repro: every limit at the largest int, and a call that asks for the largest timeout. Before
    /// the caps, every call failed as the cancellation timer refused the budget.</summary>
    [Fact]
    public async Task A_call_runs_with_every_limit_set_to_the_largest_int()
    {
        string json = """
            { "Connections": { "dev": { "Engine": "postgres", "ConnectionString": "server=pg1;user=dev_x;database=app" } },
              "Limits": { "CommandTimeoutSeconds": 2147483647, "CommandTimeoutCeilingSeconds": 2147483647,
                          "ToolCallTimeoutSeconds": 2147483647, "ConnectTimeoutSeconds": 2147483647, "MaxRows": 2147483647,
                          "MaxRowsCeiling": 2147483647, "MaxCellLength": 2147483647, "MaxOutputChars": 2147483647 } }
            """;
        var (runner, engine, _) = Fixtures.Runner(json);

        string result = await runner.ExecuteQueryAsync("dev", "SELECT 1", null, int.MaxValue, int.MaxValue, int.MaxValue, CancellationToken.None);

        Assert.Equal("ran: SELECT 1", result);
        Assert.Equal(["SELECT 1"], engine.Executed);
    }

    [Fact]
    public async Task A_call_the_client_cancels_is_cancelled_not_timed_out()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)));
        engine.OnExecute = (_, token) => Task.Delay(Timeout.Infinite, token);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, cancel.Token));
    }

    [Fact]
    public async Task Each_call_opens_its_own_connection_and_closes_it()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)));

        await runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None);
        await runner.ExecuteQueryAsync("dev", "SELECT 2", null, null, null, null, CancellationToken.None);

        Assert.Equal(2, engine.CreateConnectionCalls);
        Assert.Equal(2, engine.Disposed);
    }

    [Fact]
    public async Task A_connection_that_fails_to_open_is_disposed_too()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("dev", "server=pg1;user=dev_x;database=app", false)));
        engine.OnOpen = (_, _) => throw new FakeTransientException();

        await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, CancellationToken.None));

        Assert.Equal(engine.CreateConnectionCalls, engine.Disposed);
    }
}

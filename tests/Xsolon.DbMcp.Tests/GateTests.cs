using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xsolon.DbMcp.Connections;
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

        Assert.Contains("timed out after 2 s waiting for this session's other call on the same login", ex.Message);
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.DoesNotContain("SELECT 2", engine.Executed);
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

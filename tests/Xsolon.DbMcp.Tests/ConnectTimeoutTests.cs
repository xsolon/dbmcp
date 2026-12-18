using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// Issue 37: Npgsql doesn't stop connecting when the call's budget is cancelled, so each attempt's connect timeout is
/// cut to what is left of the budget, plus a quarter second, in whole seconds rounded up.
/// </summary>
public class ConnectTimeoutTests
{
    private const string Target = "db as u (connection 'app')";

    /// <summary>Opens through a gate whose retry delays take time off the budget, and returns each attempt's connect
    /// timeout. The first <paramref name="failures"/> attempts fail as a transient failure does.</summary>
    private static async Task<int?[]> AttemptTimeouts(string connectionString, Func<TimeSpan>? start, int failures = 0)
    {
        TimeSpan left = start?.Invoke() ?? TimeSpan.Zero;
        var engine = new FakeEngine();
        int attempts = 0;
        engine.OnOpen = (_, _) => ++attempts <= failures ? throw new FakeTransientException() : Task.CompletedTask;
        var gate = new ConnectionGate((delay, _) =>
        {
            left -= delay;
            return Task.CompletedTask;
        });
        var state = new CallState { Left = start is null ? null : () => left };

        await using DbConnection open = await gate.OpenAsync(engine, connectionString, Target, state, CancellationToken.None);
        return engine.ConnectTimeouts.ToArray();
    }

    [Fact]
    public async Task Each_attempt_gets_what_is_left_of_the_budget_rounded_up()
    {
        int?[] timeouts = await AttemptTimeouts("server=db;user=u;database=app", () => TimeSpan.FromSeconds(9.5), failures: 2);

        // 9.5 s left, then 8.5 s after the 1 s retry delay, then 6.5 s after the 2 s one; each plus 0.25 s, rounded up.
        Assert.Equal([10, 9, 7], timeouts);
    }

    [Fact]
    public async Task A_shorter_connect_timeout_of_the_string_stays()
    {
        int?[] timeouts = await AttemptTimeouts("server=db;user=u;database=app;timeout=5", () => TimeSpan.FromSeconds(9.5), failures: 2);

        Assert.Equal([5, 5, 5], timeouts);
    }

    [Fact]
    public async Task A_budget_that_is_all_but_spent_still_gives_a_second_never_zero()
    {
        // A connect timeout of 0 would wait forever.
        int?[] timeouts = await AttemptTimeouts("server=db;user=u;database=app", () => TimeSpan.FromSeconds(-0.5));

        Assert.Equal([1], timeouts);
    }

    [Fact]
    public async Task A_budget_cancelled_before_an_attempt_is_a_cancellation_not_a_refused_string()
    {
        var engine = new FakeEngine();
        var state = new CallState { Left = () => TimeSpan.Zero };
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ConnectionGate((_, _) => Task.CompletedTask).OpenAsync(engine, "server=db;user=u;database=app", Target, state, cancelled.Token));
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Fact]
    public async Task A_call_without_a_budget_keeps_the_string_as_it_is()
    {
        int?[] timeouts = await AttemptTimeouts("server=db;user=u;database=app", start: null);

        Assert.Equal([null], timeouts);
    }

    [Fact]
    public async Task A_tool_call_connects_within_its_budget()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("app", "server=db;user=u;database=app", false)));

        await runner.ExecuteQueryAsync("app", "SELECT 1", null, null, null, null, CancellationToken.None);
        await runner.ExecuteQueryAsync("app", "SELECT 1", null, null, null, timeoutSeconds: 300, CancellationToken.None);

        // The default budget is ToolCallTimeoutSeconds, 110 s; a call that asks for a 300 s statement gets 210 s more.
        int?[] timeouts = engine.ConnectTimeouts.ToArray();
        Assert.Equal(2, timeouts.Length);
        Assert.InRange(timeouts[0]!.Value, 110, 111);
        Assert.InRange(timeouts[1]!.Value, 320, 321);
    }

    [Fact]
    public async Task Dbmcp_check_connects_within_ToolCallTimeoutSeconds()
    {
        DbMcpSettings settings = Fixtures.Parse(Fixtures.Settings(("app", "server=db;user=u;database=app", true)));
        var engine = new FakeEngine();
        var registry = new ConnectionRegistry(settings, [engine]);

        await LoginCheck.RunAsync(registry, new ConnectionGate((_, _) => Task.CompletedTask), System.IO.TextWriter.Null, CancellationToken.None);

        Assert.InRange(engine.ConnectTimeouts.Single()!.Value, 110, 111);
    }
}

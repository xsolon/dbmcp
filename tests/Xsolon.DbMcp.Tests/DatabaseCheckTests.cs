using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class DatabaseCheckTests
{
    private static readonly string Settings = Fixtures.Settings(("pg1", "server=pg1;user=dev_x;database=app", false));

    [Fact]
    public async Task The_connections_own_database_needs_no_check()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app", null, null, null, CancellationToken.None);
        await runner.ExecuteQueryAsync("pg1", "SELECT 1", null, null, null, null, CancellationToken.None);

        Assert.Equal(0, engine.ListCalls);
        Assert.Equal(["app", "app"], engine.OpenAttempts);
    }

    [Fact]
    public async Task Another_database_is_checked_once_and_then_cached()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app_test", null, null, null, CancellationToken.None);
        await runner.ExecuteQueryAsync("pg1", "SELECT 2", "app_test", null, null, null, CancellationToken.None);

        Assert.Equal(1, engine.ListCalls);
        Assert.Equal(["app", "app_test", "app_test"], engine.OpenAttempts);
    }

    [Fact]
    public async Task A_miss_refreshes_the_list_once()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);
        await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app_test", null, null, null, CancellationToken.None);
        engine.Databases = _ => ["app", "app_test", "app_new"];

        string result = await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app_new", null, null, null, CancellationToken.None);

        Assert.Equal("ran: SELECT 1", result);
        Assert.Equal(2, engine.ListCalls);
    }

    [Fact]
    public async Task A_database_the_connection_doesnt_reach_is_rejected_with_the_list()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("pg1", "SELECT 1", "ap_tset", null, null, null, CancellationToken.None));

        Assert.Contains("reaches no database named 'ap_tset'", ex.Message);
        Assert.Contains("app, app_test", ex.Message);
        Assert.DoesNotContain("ap_tset", engine.OpenAttempts);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task Postgres_names_compare_exactly()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("pg1", "SELECT 1", "APP_TEST", null, null, null, CancellationToken.None));
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task The_cache_lasts_five_minutes()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-11-16T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var (runner, engine, _) = Fixtures.Runner(Settings, clock: () => now);

        await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app_test", null, null, null, CancellationToken.None);
        now = now.AddMinutes(4);
        await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app_test", null, null, null, CancellationToken.None);
        Assert.Equal(1, engine.ListCalls);

        now = now.AddMinutes(2);
        await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app_test", null, null, null, CancellationToken.None);
        Assert.Equal(2, engine.ListCalls);
    }

    [Fact]
    public async Task When_the_own_database_cant_be_opened_the_list_is_read_through_the_requested_one()
    {
        // A restore of the connection's own database must not block calls to the other one.
        var (runner, engine, _) = Fixtures.Runner(Settings);
        engine.OnOpen = (database, _) =>
            database == "app" ? throw new InvalidOperationException("database \"app\" is being restored") : Task.CompletedTask;

        string result = await runner.ExecuteQueryAsync("pg1", "SELECT 1", "app_test", null, null, null, CancellationToken.None);

        Assert.Equal("ran: SELECT 1", result);
        Assert.Equal(["app", "app_test", "app_test"], engine.OpenAttempts);
    }

    [Fact]
    public async Task List_databases_always_reads_afresh()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        string first = await runner.ListDatabasesAsync("pg1", CancellationToken.None);
        await runner.ListDatabasesAsync("pg1", CancellationToken.None);

        Assert.Equal(2, engine.ListCalls);
        Assert.Contains("- app_test", first);
        Assert.Contains("Its own database is app.", first);
    }

    [Fact]
    public async Task A_connection_without_a_database_asks_for_one()
    {
        var (runner, engine, _) = Fixtures.Runner(Fixtures.Settings(("server-level", "server=s;user=u", false)));

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("server-level", "SELECT 1", null, null, null, null, CancellationToken.None));

        Assert.Contains("names no database of its own", ex.Message);
        Assert.Contains("app, app_test", ex.Message);
        Assert.Equal(["postgres"], engine.OpenAttempts);
    }
}

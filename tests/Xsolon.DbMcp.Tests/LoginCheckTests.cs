using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>dbmcp check over the fake engine: which databases it opens, what it prints and its exit code.</summary>
public class LoginCheckTests
{
    private static readonly LoginReport Writer = new("Fake 1.0", "owner", "app", true, [], ["owns the database"]);

    private static async Task<(int Exit, string Output, FakeEngine Engine)> Check(
        string json, Func<string?, LoginReport>? login = null, Action<FakeEngine>? setUp = null, Action<LimitSettings>? limits = null)
    {
        DbMcpSettings settings = Fixtures.Parse(json);
        limits?.Invoke(settings.Limits);
        var engine = new FakeEngine();
        if (login is not null)
        {
            engine.Login = login;
        }

        setUp?.Invoke(engine);
        var registry = new ConnectionRegistry(settings, [engine]);
        var output = new StringWriter { NewLine = "\n" };
        int exit = await LoginCheck.RunAsync(registry, new ConnectionGate((_, _) => Task.CompletedTask), output, CancellationToken.None);
        return (exit, output.ToString(), engine);
    }

    [Fact]
    public async Task A_read_only_connection_whose_login_can_write_fails_the_check()
    {
        (int exit, string output, _) = await Check(Fixtures.Settings(("prod", "server=db;user=owner;database=app", true)), _ => Writer);

        Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, exit);
        Assert.Equal(
            "prod (postgres, read-only): Fake 1.0 as owner, TLS on\n" +
            "  database app: can write: owns the database\n" +
            "  PROBLEM: the connection is read-only, but its login can write. dbmcp's read-only check reads text and isn't a " +
            "boundary: sign this connection in with a login that can only read.\n" +
            "\n" +
            "Read-only connections whose login can write: prod.\n",
            output);
    }

    [Fact]
    public async Task A_writable_connection_says_what_its_login_can_do_and_passes()
    {
        (int exit, string output, _) = await Check(Fixtures.Settings(("dev", "server=db;user=owner;database=app", false)), _ => Writer);

        Assert.Equal(0, exit);
        Assert.Contains("dev (postgres): Fake 1.0 as owner, TLS on\n  database app: can write: owns the database\n", output);
        Assert.DoesNotContain("PROBLEM", output);
        Assert.EndsWith("No read-only connection's login can write, as far as its roles and grants show.\n", output);
    }

    [Fact]
    public async Task A_read_only_connection_whose_login_cant_write_passes()
    {
        (int exit, string output, _) = await Check(Fixtures.Settings(("prod", "server=db;user=reader;database=app", true)));

        Assert.Equal(0, exit);
        Assert.StartsWith("prod (postgres, read-only): Fake 1.0 as fake_user, TLS off\n  database app: no write rights found\n\n", output);
    }

    [Fact]
    public async Task What_the_login_can_do_everywhere_is_said_once_and_each_database_points_to_it()
    {
        const string Json = """
            { "Connections": { "prod": { "Engine": "postgres", "ConnectionString": "server=db;user=sa;database=app", "ReadOnly": true,
                                          "Databases": ["app", "app_archive"] } } }
            """;

        (int exit, string output, _) = await Check(Json, d => new LoginReport("Fake 1.0", "sa", d!, null, ["superuser"], []));

        Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, exit);
        Assert.StartsWith(
            "prod (postgres, read-only): Fake 1.0 as sa, TLS unknown\n" +
            "  login: can write in any database: superuser\n" +
            "  database app: can write, through its login\n" +
            "  database app_archive: can write, through its login\n" +
            "  PROBLEM:",
            output);
    }

    [Fact]
    public async Task It_opens_the_connections_own_database_then_the_others_its_settings_list()
    {
        const string Json = """
            { "Connections": {
                "listed": { "Engine": "postgres", "ConnectionString": "server=db;user=u;database=b", "Databases": ["a", "b", "c"] },
                "unlisted": { "Engine": "postgres", "ConnectionString": "server=db;user=u;database=d" },
                "none": { "Engine": "postgres", "ConnectionString": "server=db;user=u" },
                "listed-none": { "Engine": "postgres", "ConnectionString": "server=db;user=u", "Databases": ["e", "f"] } } }
            """;

        (int exit, _, FakeEngine engine) = await Check(Json);

        Assert.Equal(0, exit);
        string?[] expected = ["b", "a", "c", "d", null, "e", "f"];
        Assert.Equal(expected, engine.OpenAttempts.ToArray());
    }

    [Fact]
    public async Task An_unavailable_connection_isnt_checked_and_says_why()
    {
        const string Json = """{ "Connections": { "gone": { "Engine": "postgres" } } }""";

        (int exit, string output, FakeEngine engine) = await Check(Json);

        Assert.Equal(LoginCheck.ExitNotChecked, exit);
        Assert.StartsWith("gone (postgres): unavailable: no connection string:", output);
        Assert.EndsWith(
            "No read-only connection checked has a login that can write, as far as its roles and grants show.\n" +
            "Not checked, in whole or in part: gone.\n",
            output);
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Fact]
    public async Task A_database_that_cant_be_opened_is_said_and_the_rest_are_still_checked()
    {
        const string Json = """
            { "Connections": { "prod": { "Engine": "postgres", "ConnectionString": "server=db;user=u;database=a", "ReadOnly": true,
                                          "Databases": ["a", "b"] } } }
            """;

        (int exit, string output, _) = await Check(Json, setUp: engine => engine.OnOpen = (database, _) =>
            database == "a" ? throw new FakeDbException("database \"a\" is being restored") : Task.CompletedTask);

        Assert.Equal(LoginCheck.ExitNotChecked, exit);
        Assert.Contains("  database a: couldn't connect to db as u (connection 'prod'), database a: database \"a\" is being restored\n", output);
        Assert.Contains("  database b: no write rights found\n", output);
        Assert.StartsWith("prod (postgres, read-only): Fake 1.0 as fake_user, TLS off\n", output);
        Assert.EndsWith("Not checked, in whole or in part: prod.\n", output);
    }

    [Fact]
    public async Task A_login_that_can_write_fails_the_check_even_when_something_else_wasnt_checked()
    {
        const string Json = """
            { "Connections": {
                "prod": { "Engine": "postgres", "ConnectionString": "server=db;user=owner;database=app", "ReadOnly": true },
                "gone": { "Engine": "postgres" } } }
            """;

        (int exit, string output, _) = await Check(Json, _ => Writer);

        Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, exit);
        Assert.EndsWith("Read-only connections whose login can write: prod.\nNot checked, in whole or in part: gone.\n", output);
    }

    [Fact]
    public async Task A_check_that_fails_on_the_server_says_so()
    {
        (int exit, string output, _) = await Check(
            Fixtures.Settings(("prod", "server=db;user=u;database=app", true)),
            _ => throw new FakeDbException("permission denied for view pg_stat_ssl"));

        Assert.Equal(LoginCheck.ExitNotChecked, exit);
        Assert.Contains("  database app: the check failed: permission denied for view pg_stat_ssl\n", output);
    }

    [Fact]
    public async Task A_check_that_runs_past_the_call_budget_says_so()
    {
        (int exit, string output, _) = await Check(
            Fixtures.Settings(("prod", "server=db;user=u;database=app", true)),
            setUp: engine => engine.OnOpen = (_, token) => Task.Delay(Timeout.Infinite, token),
            limits: l => l.ToolCallTimeoutSeconds = 1);

        Assert.Equal(LoginCheck.ExitNotChecked, exit);
        Assert.Contains("  database app: the check ran past ToolCallTimeoutSeconds, 1 s\n", output);
    }

    [Theory]
    [InlineData(1, "s1")]
    [InlineData(5, "s1, s2, s3, s4, s5")]
    [InlineData(8, "s1, s2, s3, s4, s5 and 3 more")]
    public void Long_lists_of_names_are_cut(int count, string said)
    {
        Assert.Equal(said, LoginCheck.Names(Enumerable.Range(1, count).Select(i => "s" + i).ToArray()));
    }
}

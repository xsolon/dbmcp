using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Sql;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// A connection's Databases list. A bad list makes the connection unavailable. A database off the list is refused on
/// every tool that takes one, before anything is opened. list_databases shows only the listed databases that exist.
/// The connection's own database must be on the list. Names compare as the engine compares them.
/// </summary>
public class ConnectionDatabasesTests
{
    private const string Unlisted =
        "Refused, and nothing was sent. Connection 'dev' may reach only the databases its settings list, and 'app_prod' " +
        "isn't one of them. It may reach app and app_test.";

    private const string OwnUnlisted =
        "the database its connection string names isn't in Databases, which lists app and app_test. Add that database " +
        "to Databases, or name a listed one in the string";

    private static CancellationToken None => CancellationToken.None;

    /// <summary>"dev" lists its databases; "open", on the same server, lists none.</summary>
    private static string Settings(
        string connectionString = "server=pg1;user=dev_x;database=app",
        string databases = """["app", "app_test"]""",
        string engine = "postgres") =>
        $$"""
        { "Connections": {
            "dev": { "Engine": "{{engine}}", "ConnectionString": "{{connectionString}}", "Databases": {{databases}}, "Description": "dev" },
            "open": { "Engine": "{{engine}}", "ConnectionString": "server=pg1;user=other_x;database=app", "Description": "no list" } } }
        """;

    /// <summary>A fake server whose login reaches app, app_prod and app_test.</summary>
    private static FakeEngine Server(string engine = "postgres", SqlDialect dialect = SqlDialect.Postgres, StringComparer? comparer = null) =>
        new(engine, dialect) { DatabaseNameComparer = comparer ?? StringComparer.Ordinal, Databases = _ => ["app", "app_prod", "app_test"] };

    private static (ToolRunner Runner, FakeEngine Engine, ConnectionRegistry Registry) Runner(string? settings = null, FakeEngine? engine = null) =>
        Fixtures.Runner(settings ?? Settings(), engine: engine ?? Server());

    /// <summary>One connection, "db", through the real engines.</summary>
    private static ConnectionRegistry Registry(string engine, string connectionString, string databases) =>
        new(Fixtures.Parse($$"""{ "Connections": { "db": { "Engine": "{{engine}}", "ConnectionString": "{{connectionString}}", "Databases": {{databases}} } } }"""),
            [new PostgresEngine(), new SqlServerEngine()]);

    public static TheoryData<string> ToolsThatTakeADatabase() =>
        new() { "execute_query", "explain_query", "list_schemas", "list_objects", "describe_object" };

    private static Task<string> Call(ToolRunner runner, string tool, string connection, string? database) => tool switch
    {
        "execute_query" => runner.ExecuteQueryAsync(connection, "DELETE FROM orders", database, null, null, null, None),
        "explain_query" => runner.ExplainQueryAsync(connection, "SELECT 1", database, null, None),
        "list_schemas" => runner.ListSchemasAsync(connection, database, None),
        "list_objects" => runner.ListObjectsAsync(connection, database, null, null, null, None),
        "describe_object" => runner.DescribeObjectAsync(connection, "public.orders", database, None),
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    [Fact]
    public void The_settings_file_gives_the_list_trimmed()
    {
        DbMcpSettings settings = Fixtures.Parse(Settings(databases: """[" app ", "app_test"]"""));

        Assert.Equal(["app", "app_test"], settings.Connections.Single(c => c.Name == "dev").Databases);
        Assert.Null(settings.Connections.Single(c => c.Name == "open").Databases);
    }

    [Theory]
    [InlineData("\"app\"", "Databases must be a JSON array of database names")]
    [InlineData("""{ "app": true }""", "Databases must be a JSON array of database names")]
    [InlineData("null", "Databases must be a JSON array of database names")]
    [InlineData("[]", "Databases must name at least one database")]
    [InlineData("""["app", 5]""", "Databases entry 2 must be a non-empty string")]
    [InlineData("""["app", ""]""", "Databases entry 2 must be a non-empty string")]
    [InlineData("""["  ", "app"]""", "Databases entry 1 must be a non-empty string")]
    [InlineData("""[null]""", "Databases entry 1 must be a non-empty string")]
    [InlineData("""[["app"]]""", "Databases entry 1 must be a non-empty string")]
    public void A_bad_list_makes_the_connection_unavailable_with_its_reason(string databases, string reason)
    {
        var (runner, engine, registry) = Runner(Settings(databases: databases));

        RegisteredConnection dev = registry.Connections.Single(c => c.Name == "dev");
        Assert.False(dev.IsAvailable);
        Assert.Equal(reason, dev.Problem);
        Assert.True(registry.Connections.Single(c => c.Name == "open").IsAvailable);
        McpException ex = Assert.Throws<McpException>(() => registry.Get("dev"));
        Assert.Equal($"connection 'dev' is unavailable: {reason}.", ex.Message);
        Assert.Contains($"| dev | postgres |  |  |  |  | no | dev | unavailable: {reason} |", runner.ListConnections());
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Theory]
    [InlineData("postgres", "Host=h;Username=u;Database=app", """["app", "app"]""", "Databases names 'app' twice")]
    [InlineData("sqlserver", "Server=h;User ID=u;Database=app", """["app", "app_test", "app"]""", "Databases names 'app' twice")]
    [InlineData("sqlserver", "Server=h;User ID=u;Database=app", """["App", "app_test", "APP"]""", "Databases names one database twice, as 'App' and 'APP'")]
    public void The_same_database_twice_makes_the_connection_unavailable(string engine, string connectionString, string databases, string reason)
    {
        RegisteredConnection connection = Registry(engine, connectionString, databases).Connections.Single();

        Assert.False(connection.IsAvailable);
        Assert.Equal(reason, connection.Problem);
    }

    [Fact]
    public void On_postgres_names_that_differ_in_case_are_two_databases()
    {
        RegisteredConnection connection = Registry("postgres", "Host=h;Username=u;Database=app", """["app", "APP"]""").Connections.Single();

        Assert.True(connection.IsAvailable, connection.Problem);
        Assert.True(connection.Allows("APP"));
        Assert.False(connection.Allows("App"));
    }

    [Theory]
    [InlineData("postgres", "Host=h;Username=u;Database=app_prod")]
    [InlineData("postgres", "Host=h;Username=u;Database=APP")]
    [InlineData("sqlserver", "Server=h;User ID=u;Database=app_prod")]
    [InlineData("sqlserver", "Server=h;User ID=u;Initial Catalog=app_prod")]
    public void An_own_database_off_the_list_makes_the_connection_unavailable(string engine, string connectionString)
    {
        ConnectionRegistry registry = Registry(engine, connectionString, """["app", "app_test"]""");
        RegisteredConnection connection = registry.Connections.Single();

        Assert.False(connection.IsAvailable);
        Assert.Equal(OwnUnlisted, connection.Problem);
        Assert.Null(connection.Target);
        Assert.DoesNotContain("app_prod", connection.Problem);
        Assert.DoesNotContain("APP", connection.Problem);
    }

    [Fact]
    public void On_sql_server_the_own_database_matches_the_list_without_case()
    {
        RegisteredConnection connection = Registry("sqlserver", "Server=h;User ID=u;Database=APP", """["app", "app_test"]""").Connections.Single();

        Assert.True(connection.IsAvailable, connection.Problem);
        Assert.Equal("APP", connection.DefaultDatabase);
    }

    [Theory]
    [InlineData("postgres", "Host=h;Username=u")]
    [InlineData("sqlserver", "Server=h;User ID=u")]
    public void A_string_that_names_no_database_takes_any_list(string engine, string connectionString)
    {
        RegisteredConnection connection = Registry(engine, connectionString, """["app", "app_test"]""").Connections.Single();

        Assert.True(connection.IsAvailable, connection.Problem);
        Assert.Null(connection.DefaultDatabase);
    }

    /// <summary>After a password with an unquoted ';', the string's database can be the rest of the password, so the
    /// reason names no database from the string.</summary>
    [Theory]
    [InlineData("postgres", "Host=h;Username=u;Password=ab;Database=Vq8Jt3Lx")]
    [InlineData("sqlserver", "Server=h;User ID=u;Password=ab;Database=Vq8Jt3Lx")]
    public async Task An_own_database_off_the_list_is_never_shown(string engine, string connectionString)
    {
        ConnectionRegistry registry = Registry(engine, connectionString, """["app", "app_test"]""");
        var runner = new ToolRunner(registry, new ConnectionGate((_, _) => Task.CompletedTask));

        McpException call = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("db", "SELECT 1", "app", null, null, null, None));
        string shown = string.Join("\n", registry.Connections.Single().Problem, registry.StartupSummary("1.0.0"), call.Message, runner.ListConnections());

        Assert.Contains(OwnUnlisted, call.Message);
        Assert.DoesNotContain("Vq8Jt3Lx", shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("8jt3", shown, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void List_connections_shows_the_list_or_any()
    {
        var (runner, _, _) = Runner();

        string text = runner.ListConnections();

        Assert.Contains("| dev | postgres | pg1 | dev_x | app | app, app_test | no | dev | ok |", text);
        Assert.Contains("| open | postgres | pg1 | other_x | app | any | no | no list | ok |", text);
    }

    [Theory]
    [MemberData(nameof(ToolsThatTakeADatabase))]
    public async Task Every_tool_refuses_an_unlisted_database_before_anything_is_opened(string tool)
    {
        var (runner, engine, _) = Runner();

        McpException ex = await Assert.ThrowsAsync<McpException>(() => Call(runner, tool, "dev", "app_prod"));

        Assert.Equal(Unlisted, ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
        Assert.Equal(0, engine.ListCalls);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task A_database_argument_is_trimmed_before_the_check()
    {
        var (runner, engine, _) = Runner();

        string listed = await runner.ExecuteQueryAsync("dev", "SELECT 1", " app_test ", null, null, null, None);
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", " app_prod ", null, null, null, None));

        Assert.Equal("ran: SELECT 1", listed);
        Assert.Equal(Unlisted, ex.Message);
        Assert.Equal(["app", "app_test"], engine.OpenAttempts);
    }

    [Theory]
    [InlineData("execute_query")]
    [InlineData("explain_query")]
    [InlineData("describe_object")]
    public async Task A_listed_database_is_reachable(string tool)
    {
        var (runner, engine, _) = Runner();

        await Call(runner, tool, "dev", "app_test");

        // The list is read through the connection's own database, then the call opens the one it names.
        Assert.Equal(["app", "app_test"], engine.OpenAttempts);
    }

    [Fact]
    public async Task A_connection_without_a_list_reaches_any_database_its_login_can()
    {
        var (runner, engine, _) = Runner();

        string result = await runner.ExecuteQueryAsync("open", "SELECT 1", "app_prod", null, null, null, None);
        string listed = await runner.ListDatabasesAsync("open", None);

        Assert.Equal("ran: SELECT 1", result);
        Assert.Equal(["app", "app_prod", "app"], engine.OpenAttempts);
        Assert.Equal("Connection 'open' reaches 3 databases. Its own database is app.\n- app\n- app_prod\n- app_test", listed);
    }

    [Fact]
    public async Task A_listed_database_the_server_lacks_is_rejected_after_the_list_is_read()
    {
        var (runner, engine, _) = Runner(Settings(databases: """["app", "app_old"]"""));

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", "app_old", null, null, null, None));

        Assert.Equal("connection 'dev' reaches no database named 'app_old'. Its databases: app.", ex.Message);
        Assert.Equal(["app"], engine.OpenAttempts);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task List_databases_shows_only_the_listed_databases_that_exist()
    {
        var (runner, _, registry) = Runner(Settings(databases: """["app_test", "app", "app_old"]"""));

        string text = await runner.ListDatabasesAsync("dev", None);

        Assert.Equal(
            "Connection 'dev' reaches 2 databases of the 3 its settings list. Its own database is app. It can't reach app_old.\n- app\n- app_test",
            text);
        Assert.True(registry.Connections.Single(c => c.Name == "dev").Databases.TryGetFresh(out IReadOnlyList<string> cached));
        Assert.Equal(["app", "app_test"], cached);
    }

    [Fact]
    public async Task List_databases_says_when_no_listed_database_exists()
    {
        var (runner, _, _) = Runner(Settings(connectionString: "server=pg1;user=dev_x", databases: """["gone", "also_gone"]"""));

        string text = await runner.ListDatabasesAsync("dev", None);

        Assert.Equal("Connection 'dev' reaches none of the databases its settings list, which are gone and also_gone.", text);
    }

    [Fact]
    public async Task On_postgres_a_name_in_another_case_is_refused()
    {
        var (runner, engine, _) = Runner(engine: Server(comparer: new PostgresEngine().DatabaseNameComparer));

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", "APP_TEST", null, null, null, None));

        Assert.StartsWith("Refused, and nothing was sent. Connection 'dev' may reach only the databases its settings list, and 'APP_TEST' isn't one of them.", ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Fact]
    public async Task On_sql_server_a_name_in_another_case_is_the_listed_database()
    {
        FakeEngine engine = Server("sqlserver", SqlDialect.TSql, new SqlServerEngine().DatabaseNameComparer);
        var (runner, _, _) = Runner(Settings(engine: "sqlserver"), engine);

        string result = await runner.ExecuteQueryAsync("dev", "SELECT 1", "APP_TEST", null, null, null, None);
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", "APP_PROD", null, null, null, None));

        Assert.Equal("ran: SELECT 1", result);
        Assert.Equal(["app", "app_test"], engine.OpenAttempts);
        Assert.StartsWith("Refused, and nothing was sent.", ex.Message);
        Assert.Contains("'APP_PROD' isn't one of them", ex.Message);
    }

    /// <summary>The fallback for a restore of the connection's own database reads the list through the database the
    /// call names. That database has passed the list first, so the fallback never opens an unlisted one.</summary>
    [Fact]
    public async Task When_the_own_database_cant_be_opened_the_fallback_opens_only_a_listed_one()
    {
        var (runner, engine, _) = Runner();
        engine.OnOpen = (database, _) =>
            database == "app" ? throw new InvalidOperationException("database \"app\" is being restored") : Task.CompletedTask;

        string listed = await runner.ExecuteQueryAsync("dev", "SELECT 1", "app_test", null, null, null, None);
        McpException refused = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", "app_prod", null, null, null, None));

        Assert.Equal("ran: SELECT 1", listed);
        Assert.Equal(["app", "app_test", "app_test"], engine.OpenAttempts);
        Assert.Equal(Unlisted, refused.Message);
    }

    [Fact]
    public async Task Without_a_database_of_its_own_the_list_is_read_through_the_first_listed_one()
    {
        var (runner, engine, _) = Runner(Settings(connectionString: "server=pg1;user=dev_x", databases: """["app_test", "app"]"""));

        string text = await runner.ListDatabasesAsync("dev", None);
        McpException none = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("dev", "SELECT 1", null, null, null, null, None));

        // Never through postgres or master, the engine's choice for a string without a database.
        Assert.Equal(["app_test"], engine.OpenAttempts);
        Assert.Equal("Connection 'dev' reaches 2 databases of the 2 its settings list.\n- app\n- app_test", text);
        Assert.Equal("connection 'dev' names no database of its own: pass database, one of: app_test, app.", none.Message);
    }

    [Fact]
    public async Task Without_a_database_of_its_own_a_first_listed_one_that_cant_be_opened_falls_back_to_the_one_the_call_names()
    {
        var (runner, engine, _) = Runner(Settings(connectionString: "server=pg1;user=dev_x", databases: """["app_test", "app"]"""));
        engine.OnOpen = (database, _) =>
            database == "app_test" ? throw new InvalidOperationException("database \"app_test\" is being restored") : Task.CompletedTask;

        string result = await runner.ExecuteQueryAsync("dev", "SELECT 1", "app", null, null, null, None);

        Assert.Equal("ran: SELECT 1", result);
        Assert.Equal(["app_test", "app", "app"], engine.OpenAttempts);
    }
}

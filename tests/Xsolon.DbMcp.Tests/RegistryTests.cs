using System.Linq;
using ModelContextProtocol;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class RegistryTests
{
    private static ConnectionRegistry Registry(string json) => new(Fixtures.Parse(json), [new PostgresEngine()]);

    [Fact]
    public void An_engine_this_build_lacks_makes_the_connection_unavailable()
    {
        ConnectionRegistry registry = Registry("""{ "Connections": { "sql1": { "Engine": "sqlserver", "ConnectionString": "Server=x" } } }""");

        RegisteredConnection connection = registry.Connections.Single();
        Assert.False(connection.IsAvailable);
        Assert.Equal("this build of dbmcp has no sqlserver engine", connection.Problem);
        McpException ex = Assert.Throws<McpException>(() => registry.Get("sql1"));
        Assert.Contains("is unavailable: this build of dbmcp has no sqlserver engine", ex.Message);
    }

    [Fact]
    public void A_connection_string_that_doesnt_parse_makes_it_unavailable_without_showing_it()
    {
        ConnectionRegistry registry = Registry("""{ "Connections": { "bad": { "Engine": "postgres", "ConnectionString": "Host=h;Password=s3cret;NoSuchKeyword=1" } } }""");

        RegisteredConnection connection = registry.Connections.Single();
        Assert.False(connection.IsAvailable);
        Assert.StartsWith("its connection string doesn't parse", connection.Problem);
        Assert.DoesNotContain("s3cret", connection.Problem);
    }

    /// <summary>Npgsql 11 removed multiplexing and refuses its keyword with either value. No string can turn it on, so
    /// the engine has nothing to force off. The reason names the keyword from dbmcp's list of removed ones, never by
    /// quoting the string.</summary>
    [Theory]
    [InlineData("Multiplexing=true")]
    [InlineData("Multiplexing=false")]
    public void A_postgres_string_that_names_multiplexing_makes_it_unavailable(string keyword)
    {
        ConnectionRegistry registry = Registry($$"""{ "Connections": { "pg": { "Engine": "postgres", "ConnectionString": "Host=h;Username=u;{{keyword}}" } } }""");

        RegisteredConnection connection = registry.Connections.Single();
        Assert.False(connection.IsAvailable);
        Assert.StartsWith("its connection string doesn't parse", connection.Problem);
        Assert.Contains("part 3 names Multiplexing, which Npgsql 11 removed", connection.Problem);
    }

    [Fact]
    public void An_unknown_connection_names_the_known_ones()
    {
        ConnectionRegistry registry = Registry("""{ "Connections": { "a": { "Engine": "postgres", "ConnectionString": "Host=h" }, "b": { "Engine": "postgres", "ConnectionString": "Host=h" } } }""");

        McpException ex = Assert.Throws<McpException>(() => registry.Get("c"));

        Assert.Contains("unknown connection 'c'. The connections are: a, b", ex.Message);
        Assert.Throws<McpException>(() => registry.Get(" "));
    }

    [Fact]
    public void The_startup_summary_names_what_is_served_and_what_is_not()
    {
        ConnectionRegistry registry = Registry("""
            { "Connections": {
                "dev": { "Engine": "postgres", "ConnectionString": "Host=h" },
                "prod": { "Engine": "postgres", "ConnectionString": "Host=p", "ReadOnly": true },
                "gone": { "Engine": "postgres" } } }
            """);

        string summary = registry.StartupSummary("1.0.0");

        Assert.StartsWith("dbmcp 1.0.0: 2 connection(s) (dev, prod, read-only); unavailable: gone: no connection string", summary);
        Assert.DoesNotContain("Host=", summary);
    }

    /// <summary>Issue 28: each string parses, so the registry served it as ok, and the provider refused it as a call
    /// created a connection. Every call then failed as "dbmcp failed unexpectedly", with a stack trace on stderr.</summary>
    [Fact]
    public void A_string_SqlClient_refuses_as_it_creates_a_connection_makes_it_unavailable()
    {
        var registry = new ConnectionRegistry(Fixtures.Parse("""
            { "Connections": {
                "ad": { "Engine": "sqlserver", "ConnectionString": "Server=db.example;User ID=app_user;Password=Zq7Kx9Wv;Authentication=ActiveDirectoryIntegrated" },
                "ok": { "Engine": "sqlserver", "ConnectionString": "Server=db.example;User ID=app_user;Password=Zq7Kx9Wv" } } }
            """), [new SqlServerEngine()]);

        RegisteredConnection ad = registry.Connections.Single(c => c.Name == "ad");
        Assert.False(ad.IsAvailable);
        Assert.Equal(
            "the SQL Server provider refuses its connection string: Cannot use 'Authentication=Active Directory Integrated' with 'Password' or 'PWD' connection string keywords",
            ad.Problem);
        Assert.Null(ad.Target);
        Assert.True(registry.Connections.Single(c => c.Name == "ok").IsAvailable);
        McpException ex = Assert.Throws<McpException>(() => registry.Get("ad"));
        Assert.EndsWith("connection string keywords.", ex.Message);
    }

    [Fact]
    public void A_string_Npgsql_refuses_as_it_creates_a_connection_makes_it_unavailable()
    {
        ConnectionRegistry registry = Registry("""
            { "Connections": {
                "one": { "Engine": "postgres", "ConnectionString": "Host=db.example;Username=app_user;Password=Zq7Kx9Wv;Target Session Attributes=primary" },
                "two": { "Engine": "postgres", "ConnectionString": "Host=db1.example,db2.example;Username=app_user;Password=Zq7Kx9Wv;Target Session Attributes=primary" } } }
            """);

        RegisteredConnection one = registry.Connections.Single(c => c.Name == "one");
        Assert.Equal(
            "the Postgres provider refuses its connection string: Target Session Attributes other then Any is only supported with multiple hosts",
            one.Problem);
        Assert.True(registry.Connections.Single(c => c.Name == "two").IsAvailable);
    }

    /// <summary>The provider's message is shown only when it quotes none of the string's values.</summary>
    [Theory]
    [InlineData("the value Zq7Kx9Wv isn't allowed here")]
    [InlineData("bad host DB.EXAMPLE")]
    public void A_refusal_that_quotes_the_string_is_said_without_its_message(string message)
    {
        string? reason = PostgresEngine.Diagnosis.Refusal(
            "Host=db.example;Username=app_user;Password=Zq7Kx9Wv", () => throw new System.ArgumentException(message));

        Assert.Equal(
            "the Postgres provider refuses its connection string (ArgumentException), as it does when two of its settings " +
            "don't go together. dbmcp doesn't show the provider's message, which quotes part of the string",
            reason);
    }

    [Fact]
    public void A_string_the_provider_takes_is_never_opened_by_the_check()
    {
        int created = 0;
        string? reason = PostgresEngine.Diagnosis.Refusal("Host=db.example", () =>
        {
            created++;
            return new Npgsql.NpgsqlConnection("Host=db.example");
        });

        Assert.Null(reason);
        Assert.Equal(1, created);
    }

    /// <summary>The guard behind the registry's check: should the provider still refuse a string as a call creates a
    /// connection, the call fails as a connect failure that says so, never as a bug, and nothing is retried.</summary>
    [Fact]
    public async System.Threading.Tasks.Task A_provider_refusal_at_call_time_is_a_connect_failure()
    {
        var engine = new FakeEngine { CreateFailure = _ => new System.ArgumentException("Cannot use s3cret here") };
        var (runner, _, _) = Fixtures.Runner(Fixtures.Settings(("pg1", "server=pg1.example;user=dev_x;database=app", false)), engine: engine);

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("pg1", "SELECT 1", null, null, null, null, System.Threading.CancellationToken.None));

        Assert.Equal(
            "couldn't connect to pg1.example as dev_x (connection 'pg1'), database app: the provider refused the connection string before " +
            "connecting (ArgumentException), as it does for settings that don't go together. Nothing was sent",
            ex.Message);
        Assert.Equal(1, engine.CreateConnectionCalls);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public void The_registry_takes_the_engines_reason_for_a_refused_string()
    {
        var engine = new FakeEngine { Refusal = _ => "the fake provider refuses its connection string: two settings clash" };
        var (runner, _, registry) = Fixtures.Runner(Fixtures.Settings(("pg1", "server=pg1.example;user=dev_x;database=app", false)), engine: engine);

        Assert.Equal("the fake provider refuses its connection string: two settings clash", registry.Connections.Single().Problem);
        Assert.Contains("| unavailable: the fake provider refuses its connection string: two settings clash |", runner.ListConnections());
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Fact]
    public void List_connections_shows_the_target_and_never_the_password()
    {
        var (runner, _, _) = Fixtures.Runner(Fixtures.Settings(("pg1", "server=pg1.example;user=dev_x;database=app;password=s3cret", false)));

        string text = runner.ListConnections();

        Assert.Contains("| connection | engine | server | login | default database | databases | read-only | description | status |", text);
        Assert.Contains("| pg1 | postgres | pg1.example | dev_x | app | any | no | pg1 for tests | ok |", text);
        Assert.DoesNotContain("s3cret", text);
    }
}

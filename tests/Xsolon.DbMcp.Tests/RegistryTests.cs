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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Npgsql;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// A password that holds an unquoted ';' can split a connection string into pairs that still parse. When the rest of
/// the password sets a keyword the string already set, the connection is unavailable and shows no server, login or
/// database. When a login is refused for its password, the error names what the part after an unquoted password sets.
/// Neither says anything taken from the string.
/// </summary>
public class SplitPasswordTests
{
    /// <summary>A password no message may hold, and a piece of it.</summary>
    private const string Secret = "Vq8Jt3Lx";

    private const string Piece = "8jt3";

    private const string PasswordHint = "The part before it sets the password, so if the password holds a ';', quote it, as in Password='a;b'";

    private const string LoginHint = " If the password holds a ';', quote it, as in Password='a;b'.";

    private static (ConnectionRegistry Registry, DatabaseTools Tools) Serve(string engine, string connectionString)
    {
        DbMcpSettings settings = Fixtures.Parse(
            $$"""{ "Connections": { "db": { "Engine": "{{engine}}", "Description": "the database" } } }""",
            new Dictionary<string, string> { [DbMcpSettings.ConnectionStringVariable("db")] = connectionString });
        var registry = new ConnectionRegistry(settings, [new PostgresEngine(), new SqlServerEngine()]);
        var runner = new ToolRunner(registry, new ConnectionGate((_, _) => Task.CompletedTask));
        return (registry, new DatabaseTools(runner));
    }

    private static RegisteredConnection Connection(string engine, string connectionString) =>
        Serve(engine, connectionString).Registry.Connections.Single();

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static void AssertNoPartOfTheSecret(string shown)
    {
        Assert.DoesNotContain(Secret, shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Piece, shown, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The rest of the password sets the database, the server or the login a second time. Before the fix,
    /// list_connections showed it there.</summary>
    [Theory]
    [InlineData("postgres", "Host=db.example;Database=app;Username=app;Password=ab;Database=" + Secret)]
    [InlineData("postgres", "Host=db.example;DB=app;Username=app;Password=ab;Database=" + Secret)]
    [InlineData("postgres", "Host=db.example;Username=app;Password=ab;Host=" + Secret)]
    [InlineData("postgres", "Host=db.example;Username=app;Password=ab;Server=" + Secret)]
    [InlineData("postgres", "Host=db.example;User ID=app;Password=ab;Username=" + Secret)]
    [InlineData("postgres", "Host=db.example;Database=app;Username=app;Password=" + Secret + ";Database=" + Secret)]
    [InlineData("sqlserver", "Server=db.example;Database=app;User ID=sa;Password=ab;Database=" + Secret)]
    [InlineData("sqlserver", "Server=db.example;Initial Catalog=app;User ID=sa;Password=ab;Database=" + Secret)]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password=ab;Data Source=" + Secret)]
    [InlineData("sqlserver", "Address=db.example;User ID=sa;Password=ab;Server=" + Secret)]
    [InlineData("sqlserver", "Server=db.example;UID=sa;Password=ab;User ID=" + Secret)]
    [InlineData("sqlserver", "Server=db.example;Database=app;User ID=sa;PWD=" + Secret + ";Initial Catalog=" + Secret)]
    public async Task A_keyword_set_twice_makes_the_connection_unavailable_and_shows_no_part_of_the_password(string engine, string connectionString)
    {
        var (registry, tools) = Serve(engine, connectionString);
        RegisteredConnection connection = registry.Connections.Single();
        McpException refused = Assert.Throws<McpException>(() => registry.Get("db"));
        CallToolResult call = await tools.ExecuteQuery("db", "SELECT 1");
        string listed = Text(await tools.ListConnections());

        Assert.False(connection.IsAvailable);
        Assert.Null(connection.Target);
        Assert.StartsWith("part ", connection.Problem);
        Assert.True(call.IsError);
        Assert.Contains("connection 'db' is unavailable: part ", Text(call));
        Assert.Contains($"| db | {engine} |  |  |  |  | no | the database | unavailable: part ", listed);
        AssertNoPartOfTheSecret(string.Join("\n", connection.Problem, registry.StartupSummary("1.0.0"), refused.Message, Text(call), listed));
    }

    [Theory]
    [InlineData("postgres", "Host=db.example;Database=app;Username=app;Password=ab;Database=cd", "part 5 of its connection string sets Database, which part 2 already set. " + PasswordHint)]
    [InlineData("postgres", "Host=db.example;Database=app;;Password=ab;Database=cd", "part 5 of its connection string sets Database, which part 2 already set. " + PasswordHint)]
    [InlineData("postgres", "Server=db.example;Host=other", "part 2 of its connection string sets Host, which part 1 already set")]
    [InlineData("postgres", "Host=db.example;Database=app;Password='ab';Database=cd", "part 4 of its connection string sets Database, which part 2 already set")]
    [InlineData("postgres", "Host=db.example;Database=app;Password=ab;Port=5432;Database=cd", "part 5 of its connection string sets Database, which part 2 already set")]
    [InlineData("sqlserver", "Server=db.example;Database=app;User ID=sa;Password=ab;Database=cd", "part 5 of its connection string sets Initial Catalog, which part 2 already set. " + PasswordHint)]
    [InlineData("sqlserver", "Server=db.example;Database=app;PWD=ab;Initial Catalog=cd", "part 4 of its connection string sets Initial Catalog, which part 2 already set. " + PasswordHint)]
    [InlineData("sqlserver", "Server=db.example;UID=sa;User ID=other", "part 3 of its connection string sets User ID, which part 2 already set")]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password=\"ab\";Address=other", "part 4 of its connection string sets Data Source, which part 1 already set")]
    public void The_reason_names_both_parts_and_the_keyword_as_the_provider_names_it(string engine, string connectionString, string reason)
    {
        var (registry, _) = Serve(engine, connectionString);

        McpException refused = Assert.Throws<McpException>(() => registry.Get("db"));

        Assert.Equal(reason, registry.Connections.Single().Problem);
        Assert.Equal($"connection 'db' is unavailable: {reason}.", refused.Message);
    }

    /// <summary>A part after the password that sets a keyword once is what an ordinary string looks like, so it stays
    /// available. A pair with no value removes its keyword and sets nothing.</summary>
    [Theory]
    [InlineData("postgres", "Host=db.example;Username=app;Password=pw;Database=app")]
    [InlineData("postgres", "Host=db.example;Database=;Database=app")]
    [InlineData("postgres", "Host=db.example;Username=app;Password='ab;Database=x';Database=app")]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password=pw;Database=app;TrustServerCertificate=true")]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password='ab;Database=x';Database=app")]
    public void A_string_that_sets_each_keyword_once_stays_available(string engine, string connectionString)
    {
        RegisteredConnection connection = Connection(engine, connectionString);

        Assert.True(connection.IsAvailable, connection.Problem);
        Assert.Equal("app", connection.DefaultDatabase);
    }

    [Theory]
    [InlineData("Host=h;Username=app;Password=ab;Database=cd", "Database")]
    [InlineData("Host=h;Password=ab;User ID=app", "Username")]
    [InlineData("Username=app;PWD=ab;Server=h", "Host")]
    [InlineData("Host=h;Password=ab;;Database=cd", "Database")]
    [InlineData("Host=h;Username=app;Password=" + Secret + ";Database=cd", "Database")]
    public void A_postgres_password_refused_after_an_unquoted_password_names_the_next_keyword(string connectionString, string keyword)
    {
        string? hint = new PostgresEngine().ExplainLoginFailure(InvalidPassword(), connectionString);

        Assert.Equal($"The part after the password sets {keyword}.{LoginHint}", hint);
    }

    [Theory]
    [InlineData("Server=h;User ID=sa;Password=ab;Database=cd", "Initial Catalog")]
    [InlineData("Server=h;PWD=ab;UID=sa", "User ID")]
    [InlineData("Password=ab;Address=h", "Data Source")]
    public void A_sql_server_login_hint_names_the_next_keyword(string connectionString, string keyword)
    {
        Assert.Equal($"The part after the password sets {keyword}.{LoginHint}", SqlServerEngine.Diagnosis.LoginHint(connectionString));
    }

    /// <summary>A password that is last, quoted or missing can't have lost a part to a ';'.</summary>
    [Theory]
    [InlineData("Host=h;Username=app;Database=cd;Password=ab")]
    [InlineData("Host=h;Username=app;Database=cd;Password=ab;")]
    [InlineData("Host=h;Username=app;Password='ab';Database=cd")]
    [InlineData("Host=h;Username=app;Password=\"ab\";Database=cd")]
    [InlineData("Host=h;Username=app;Database=cd")]
    public void No_hint_when_the_password_is_last_quoted_or_missing(string connectionString)
    {
        Assert.Null(new PostgresEngine().ExplainLoginFailure(InvalidPassword(), connectionString));
        Assert.Null(SqlServerEngine.Diagnosis.LoginHint(connectionString.Replace("Host=", "Server=", StringComparison.Ordinal).Replace("Username=", "User ID=", StringComparison.Ordinal)));
    }

    [Fact]
    public void No_hint_for_a_failure_that_isnt_the_password()
    {
        var engine = new PostgresEngine();
        const string split = "Host=h;Username=app;Password=ab;Database=cd";

        Assert.Null(engine.ExplainLoginFailure(new PostgresException("database \"cd\" does not exist", "FATAL", "FATAL", "3D000"), split));
        Assert.Null(engine.ExplainLoginFailure(new NpgsqlException("Failed to connect"), split));
        Assert.Null(new SqlServerEngine().ExplainLoginFailure(InvalidPassword(), "Server=h;User ID=sa;Password=ab;Database=cd"));
    }

    /// <summary>The hint reaches the error a tool call gets, after the provider's own message, and holds no part of
    /// the password.</summary>
    [Theory]
    [InlineData("Host=h;Username=app;Password=" + Secret + ";Database=app", true)]
    [InlineData("Host=h;Username=app;Password='" + Secret + "';Database=app", false)]
    [InlineData("Host=h;Username=app;Database=app;Password=" + Secret, false)]
    public async Task A_refused_login_gets_the_hint_in_the_tool_error(string connectionString, bool hinted)
    {
        var engine = new FakeEngine
        {
            OnOpen = (_, _) => throw InvalidPassword(),
            LoginFailure = new PostgresEngine().ExplainLoginFailure,
        };
        var (runner, _, _) = Fixtures.Runner(Fixtures.Settings(("db", connectionString, false)), engine: engine);

        CallToolResult call = await new DatabaseTools(runner).ExecuteQuery("db", "SELECT 1");
        string text = Text(call);

        Assert.True(call.IsError);
        Assert.Contains("couldn't connect to ", text);
        Assert.Contains("password authentication failed for user", text);
        if (hinted)
        {
            Assert.EndsWith("\nThe part after the password sets Database." + LoginHint, text);
        }
        else
        {
            Assert.DoesNotContain("The part after the password", text);
        }

        AssertNoPartOfTheSecret(text);
    }

    private static PostgresException InvalidPassword() =>
        new("password authentication failed for user \"app\"", "FATAL", "FATAL", PostgresEngine.InvalidPassword);
}

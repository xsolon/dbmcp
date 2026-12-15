using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Npgsql;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// A connection string that doesn't parse makes its connection unavailable, with a reason that holds none of the
/// string's text. Both providers quote everything before a pair's '=' as the keyword, and in a pasted URI, or after a
/// password with an unquoted ';', that text is the password. The strings come from the environment, as a launcher
/// sets them, and go through the real engines.
/// </summary>
public class ParseFailureTests
{
    /// <summary>A password no reason may hold, and a piece of it.</summary>
    private const string Secret = "Vq8Jt3Lx";

    private const string Piece = "8jt3";

    private const string PasswordHint = "The part before it sets the password, so if the password holds a ';', quote it, as in Password='a;b'";

    private const string SemicolonHint = "A value that holds a ';' must be quoted, as in Password='a;b'";

    private const string QuoteHint = "A quote inside a quoted value is written twice, as in Password='it''s'";

    private static (ConnectionRegistry Registry, DatabaseTools Tools) Serve(string engine, string connectionString)
    {
        DbMcpSettings settings = Fixtures.Parse(
            $$"""{ "Connections": { "db": { "Engine": "{{engine}}", "Description": "the database" } } }""",
            new Dictionary<string, string> { [DbMcpSettings.ConnectionStringVariable("db")] = connectionString });
        var registry = new ConnectionRegistry(settings, [new PostgresEngine(), new SqlServerEngine()]);
        var runner = new ToolRunner(registry, new ConnectionGate((_, _) => Task.CompletedTask));
        return (registry, new DatabaseTools(runner));
    }

    private static string Problem(string engine, string connectionString)
    {
        RegisteredConnection connection = Serve(engine, connectionString).Registry.Connections.Single();
        Assert.False(connection.IsAvailable);
        return connection.Problem!;
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    /// <summary>All a person or an agent sees of the connection: its reason, the startup line, the error the registry
    /// gives a call, a tool call's error result, and list_connections.</summary>
    private static async Task<string> EverythingShownAsync(string engine, string connectionString)
    {
        var (registry, tools) = Serve(engine, connectionString);
        RegisteredConnection connection = registry.Connections.Single();
        Assert.False(connection.IsAvailable);
        Assert.StartsWith("its connection string doesn't parse: ", connection.Problem);

        McpException refused = Assert.Throws<McpException>(() => registry.Get("db"));
        CallToolResult call = await tools.ExecuteQuery("db", "SELECT 1");
        string listed = Text(await tools.ListConnections());

        Assert.True(call.IsError);
        Assert.Contains("connection 'db' is unavailable: its connection string doesn't parse: ", Text(call));
        Assert.Contains($"| db | {engine} |", listed);
        Assert.Contains("| unavailable: its connection string doesn't parse: ", listed);
        return string.Join("\n", connection.Problem, registry.StartupSummary("1.0.0"), refused.Message, Text(call), listed);
    }

    private static void AssertNoPartOfTheSecret(string shown)
    {
        Assert.DoesNotContain(Secret, shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Piece, shown, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The four strings from the issue. Before the fix, each reason held the password, lowercased.</summary>
    [Theory]
    [InlineData("postgres", "postgresql://app:" + Secret + "@db.example:5432/app?sslmode=require")]
    [InlineData("postgres", "Host=db.example;Username=app;Password=ab;" + Secret + "=x")]
    [InlineData("sqlserver", "sqlserver://sa:" + Secret + "@db.example:1433?database=app")]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password=ab;" + Secret + "=x")]
    public async Task A_uri_or_a_password_with_an_unquoted_semicolon_shows_no_part_of_the_password(string engine, string connectionString)
    {
        AssertNoPartOfTheSecret(await EverythingShownAsync(engine, connectionString));
    }

    /// <summary>Every way a string can fail: its form, a keyword, a value. SqlClient's own message quotes a value it
    /// can't convert, and Npgsql's inner one does too. Each reason also finds the part the provider stopped at, rather
    /// than falling back to a general one.</summary>
    [Theory]
    [InlineData("postgres", "Host=db.example;Username=app;Password=ab;" + Secret + "=x;Database=app")]
    [InlineData("postgres", "Host=db.example;Password=ab;cd;" + Secret + "=x")]
    [InlineData("postgres", "Host=db.example;Password=ab;" + Secret)]
    [InlineData("postgres", "Host=db.example;Password=ab;" + Secret + "=")]
    [InlineData("postgres", "Host=db.example;Password='" + Secret)]
    [InlineData("postgres", "Host=db.example;Password='ab'" + Secret)]
    [InlineData("postgres", "Host=db.example;Password=" + Secret + "'")]
    [InlineData("postgres", "Host=db.example;Password=ab\u0001" + Secret)]
    [InlineData("postgres", "Host=db.example;Port=" + Secret)]
    [InlineData("postgres", "Host=db.example;SSL Mode=" + Secret)]
    [InlineData("postgres", "Host=db.example;Password=ab;=" + Secret)]
    [InlineData("postgres", "jdbc:postgresql://db.example/app?user=app&password=" + Secret)]
    [InlineData("postgres", "postgres://app:" + Secret + "@db.example")]
    [InlineData("sqlserver", "Server=db.example;Password=ab;cd;" + Secret + "=x")]
    [InlineData("sqlserver", "Server=db.example;Password=ab;" + Secret)]
    [InlineData("sqlserver", "Server=db.example;Password='" + Secret)]
    [InlineData("sqlserver", "Server=db.example;Connect Timeout=" + Secret)]
    [InlineData("sqlserver", "Server=db.example;Pooling=" + Secret)]
    [InlineData("sqlserver", "Server=db.example;Encrypt=" + Secret)]
    [InlineData("sqlserver", "jdbc:sqlserver://db.example:1433;databaseName=app;user=sa;password=" + Secret)]
    public async Task No_string_that_doesnt_parse_shows_any_of_its_text(string engine, string connectionString)
    {
        string shown = await EverythingShownAsync(engine, connectionString);

        AssertNoPartOfTheSecret(shown);
        Assert.DoesNotContain(ConnectionStringDiagnosis.NotPairs, shown);
    }

    [Fact]
    public void A_postgres_uri_says_so_and_shows_the_form_postgres_takes()
    {
        string problem = Problem("postgres", "postgresql://app:" + Secret + "@db.example:5432/app?sslmode=require");

        Assert.Equal(
            "its connection string doesn't parse: it looks like a URI (scheme://...), and dbmcp takes Key=value pairs " +
            "separated by ';', such as Host=...;Port=5432;Database=...;Username=...;Password=... for Postgres",
            problem);
    }

    [Fact]
    public void A_sql_server_uri_says_so_and_shows_the_form_sql_server_takes()
    {
        string problem = Problem("sqlserver", "sqlserver://sa:" + Secret + "@db.example:1433?database=app");

        Assert.Equal(
            "its connection string doesn't parse: it looks like a URI (scheme://...), and dbmcp takes Key=value pairs " +
            "separated by ';', such as Server=...,1433;Database=...;User ID=...;Password=... for SQL Server",
            problem);
    }

    [Theory]
    [InlineData("postgres", "Host=db.example;Username=app;Password=ab;" + Secret + "=x", "Postgres")]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password=ab;" + Secret + "=x", "SQL Server")]
    public void A_part_after_the_password_is_named_by_its_number_and_points_at_the_password(string engine, string connectionString, string title)
    {
        Assert.Equal(
            $"its connection string doesn't parse: part 4 names a keyword that {title} doesn't take. {PasswordHint}",
            Problem(engine, connectionString));
    }

    [Theory]
    [InlineData("postgres", "Host=db.example;Usernme=app", "Username")]
    [InlineData("postgres", "Host=db.example;Databse=app", "Database")]
    [InlineData("postgres", "Hots=db.example", "Host")]
    [InlineData("sqlserver", "Server=db.example;User IDD=sa", "User ID")]
    [InlineData("sqlserver", "Server=db.example;Initial Catalogue=app", "Initial Catalog")]
    public void A_misspelled_keyword_gets_a_suggestion_from_the_providers_list(string engine, string connectionString, string suggestion)
    {
        ConnectionRegistry registry = Serve(engine, connectionString).Registry;

        McpException ex = Assert.Throws<McpException>(() => registry.Get("db"));

        Assert.EndsWith($" doesn't take. Did you mean '{suggestion}'?", registry.Connections.Single().Problem);
        Assert.EndsWith($" doesn't take. Did you mean '{suggestion}'?", ex.Message);
    }

    /// <summary>A part after the password may be the rest of it, so it gets no suggestion: one would say what the
    /// password's text is close to.</summary>
    [Fact]
    public void A_part_after_the_password_gets_no_suggestion()
    {
        string problem = Problem("postgres", "Host=db.example;Password=ab;Usernme=app");

        Assert.Equal($"its connection string doesn't parse: part 3 names a keyword that Postgres doesn't take. {PasswordHint}", problem);
    }

    [Theory]
    [InlineData("postgres", "Host=db.example;NoSuchKeyword=1", "part 2 names a keyword that Postgres doesn't take. " + SemicolonHint)]
    [InlineData("postgres", "Host=db.example;Password=ab;cd", "part 3 has no '='. " + PasswordHint)]
    [InlineData("postgres", "Host=db.example;Password=ab;cd;Port=5", "part 3 has no '='. " + PasswordHint)]
    [InlineData("postgres", "Host=db.example;;Password=ab;cd", "part 4 has no '='. " + PasswordHint)]
    [InlineData("postgres", "Host=db.example;=x", "part 2 has no keyword before its '='. " + SemicolonHint)]
    [InlineData("postgres", "Host=db.example;Password='ab;cd", "part 2 opens a quote that doesn't close. " + QuoteHint)]
    [InlineData("postgres", "Host=db.example;Password='it's'", "part 2 has more text after its closing quote. " + QuoteHint)]
    [InlineData("postgres", "Host=db.example;Password=ab'", "part 2 has a value that ends in a quote but doesn't start with one. Quote a value that ends in a quote with the other kind, as in Password=\"ab'\"")]
    [InlineData("postgres", "Host=db.example;Password=ab\u0001cd", "part 2 holds a control character")]
    [InlineData("postgres", "Host=db.example;Port=x", "part 2 has a value that its keyword doesn't take")]
    [InlineData("postgres", "Host=db.example;Password=ab;Port=x", "part 3 has a value that its keyword doesn't take. " + PasswordHint)]
    [InlineData("postgres", "Host='a;b';Password=ab;Port=x", "part 3 has a value that its keyword doesn't take. " + PasswordHint)]
    [InlineData("sqlserver", "Server=db.example;Connect Timeout=x", "part 2 has a value that its keyword doesn't take")]
    [InlineData("sqlserver", "Server=db.example;Password=ab;cd", "part 3 has no '='. " + PasswordHint)]
    [InlineData("sqlserver", "Server=db.example;PWD=ab;cd=1", "part 3 names a keyword that SQL Server doesn't take. " + PasswordHint)]
    public void The_reason_names_the_part_the_provider_stopped_at_and_why(string engine, string connectionString, string reason)
    {
        Assert.Equal("its connection string doesn't parse: " + reason, Problem(engine, connectionString));
    }

    /// <summary>Npgsql 11 removed multiplexing. The reason names the keyword from dbmcp's own list, not the string.</summary>
    [Theory]
    [InlineData("Write Coalescing Buffer Threshold Bytes=1000", "Write Coalescing Buffer Threshold Bytes")]
    [InlineData("write coalescing buffer threshold bytes=1000", "Write Coalescing Buffer Threshold Bytes")]
    [InlineData("MULTIPLEXING=true", "Multiplexing")]
    public void A_keyword_npgsql_removed_is_named_as_removed(string pair, string keyword)
    {
        Assert.Equal(
            $"its connection string doesn't parse: part 3 names {keyword}, which Npgsql 11 removed. Take it out of the string",
            Problem("postgres", "Host=db.example;Username=app;" + pair));
    }

    [Theory]
    [InlineData("postgres", "Host=db.example;Username=app;Password='ab;" + Secret + "=x'")]
    [InlineData("postgres", "Host=db.example;Username=app;Password=\"ab;" + Secret + "=x\"")]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password='ab;" + Secret + "=x'")]
    [InlineData("sqlserver", "Server=db.example;User ID=sa;Password=\"ab;" + Secret + "=x\"")]
    public async Task A_quoted_password_with_a_semicolon_parses_and_stays_hidden(string engine, string connectionString)
    {
        var (registry, tools) = Serve(engine, connectionString);
        RegisteredConnection connection = registry.Connections.Single();
        string listed = Text(await tools.ListConnections());
        string summary = registry.StartupSummary("1.0.0");

        Assert.True(connection.IsAvailable, connection.Problem);
        string password = engine == "postgres"
            ? new NpgsqlConnectionStringBuilder(connection.ConnectionString).Password!
            : new SqlConnectionStringBuilder(connection.ConnectionString).Password;
        Assert.Equal("ab;" + Secret + "=x", password);
        Assert.Contains("| the database | ok |", listed);
        Assert.Equal("dbmcp 1.0.0: 1 connection(s) (db)", summary);
        AssertNoPartOfTheSecret(listed + "\n" + summary);
    }
}

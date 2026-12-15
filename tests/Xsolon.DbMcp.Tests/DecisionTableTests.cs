using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// | The call's target       | execute_query                                                     |
/// |-------------------------|-------------------------------------------------------------------|
/// | A ReadOnly connection   | runs a read, in a read-only transaction; refuses anything else first |
/// | Any other connection    | runs it: the login decides what it may do                         |
/// </summary>
public class DecisionTableTests
{
    private static readonly string Settings = Fixtures.Settings(
        ("prod", "server=prod;user=ro_x;database=prod_app", true),
        ("dev", "server=pg1;user=dev_x;database=app", false));

    [Theory]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("COMMIT; CREATE TABLE x (i int)")]
    [InlineData("CREATE TEMP TABLE x (i int)")]
    [InlineData("SELECT 1; DELETE FROM t")]
    [InlineData("WITH x AS (DELETE FROM t RETURNING *) SELECT * FROM x")]
    public async Task A_read_only_connection_refuses_anything_but_a_read_before_opening_anything(string query)
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("prod", query, null, null, null, null, CancellationToken.None));

        Assert.StartsWith("Refused, and nothing was sent: connection 'prod'", ex.Message);
        Assert.Contains("read-only by its settings", ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task A_read_only_connection_runs_a_read_read_only()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        string result = await runner.ExecuteQueryAsync("prod", "SELECT * FROM t", null, null, null, null, CancellationToken.None);

        Assert.Equal("ran: SELECT * FROM t", result);
        Assert.Equal([true], engine.ExecutedReadOnly);
    }

    [Theory]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("SELECT 1; DELETE FROM t")]
    [InlineData("CREATE TABLE x (i int)")]
    public async Task Any_other_connection_runs_it(string query)
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        string result = await runner.ExecuteQueryAsync("dev", query, null, null, null, null, CancellationToken.None);

        Assert.Equal("ran: " + query, result);
        Assert.Equal([false], engine.ExecutedReadOnly);
    }

    [Theory]
    [InlineData("prod")]
    [InlineData("dev")]
    public async Task Explain_refuses_more_than_one_statement_on_every_connection(string connection)
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExplainQueryAsync(connection, "SELECT 1; DELETE FROM t", null, null, CancellationToken.None));

        Assert.Contains("takes one statement", ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Fact]
    public async Task Explain_without_analyze_plans_any_single_statement()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        string result = await runner.ExplainQueryAsync("prod", "DELETE FROM t WHERE id = 1;", null, null, CancellationToken.None);

        Assert.Equal("plan for: DELETE FROM t WHERE id = 1", result);
    }

    [Fact]
    public async Task Explain_analyze_on_a_read_only_connection_must_be_a_read()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExplainQueryAsync("prod", "DELETE FROM t", null, true, CancellationToken.None));
        string read = await runner.ExplainQueryAsync("prod", "SELECT * FROM t", null, true, CancellationToken.None);
        string write = await runner.ExplainQueryAsync("dev", "DELETE FROM t", null, true, CancellationToken.None);

        Assert.Contains("with analyze the statement runs", ex.Message);
        Assert.Equal(["EXPLAIN ANALYZE SELECT * FROM t", "EXPLAIN ANALYZE DELETE FROM t"], engine.Executed);
        Assert.NotNull(read);
        Assert.NotNull(write);
    }

    [Fact]
    public async Task Explain_keeps_only_the_statement()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        await runner.ExplainQueryAsync("dev", "SELECT ';' AS x;  -- note", null, null, CancellationToken.None);

        Assert.Equal(["EXPLAIN SELECT ';' AS x"], engine.Executed);
    }

    /// <summary>
    /// A read-only connection sends the one statement the read check read, and nothing after its ';'. Whatever the
    /// check took for white space or a comment there never reaches the server, and the engine sends the statement as
    /// one statement of the protocol.
    /// </summary>
    [Theory]
    [InlineData("SELECT * FROM t", "SELECT * FROM t")]
    [InlineData("SELECT * FROM t;", "SELECT * FROM t")]
    [InlineData("SELECT * FROM t;  -- note\n", "SELECT * FROM t")]
    [InlineData("SELECT ';' AS x; /* ; DELETE FROM t */", "SELECT ';' AS x")]
    [InlineData("SELECT 1 -- note", "SELECT 1 -- note")]
    [InlineData("SELECT $$;$$ AS x;\r\n", "SELECT $$;$$ AS x")]
    public async Task A_read_only_connection_sends_only_the_statement_it_read(string query, string sent)
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        await runner.ExecuteQueryAsync("prod", query, null, null, null, null, CancellationToken.None);

        Assert.Equal([sent], engine.Executed);
        Assert.Equal([true], engine.ExecutedReadOnly);
    }

    [Fact]
    public async Task Any_other_connection_sends_the_text_as_given()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        await runner.ExecuteQueryAsync("dev", "SELECT 1; SELECT 2; -- note", null, null, null, null, CancellationToken.None);

        Assert.Equal(["SELECT 1; SELECT 2; -- note"], engine.Executed);
    }

    [Theory]
    [MemberData(nameof(StatementClassifierTests.PostgresRepros), MemberType = typeof(StatementClassifierTests))]
    public async Task The_review_texts_are_refused_before_anything_is_opened(string query)
    {
        var (runner, engine, _) = Fixtures.Runner(Settings);

        McpException execute = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("prod", query, null, null, null, null, CancellationToken.None));
        McpException explain = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExplainQueryAsync("prod", query, null, null, CancellationToken.None));
        McpException explainElsewhere = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExplainQueryAsync("dev", query, null, null, CancellationToken.None));

        Assert.StartsWith("Refused, and nothing was sent: connection 'prod'", execute.Message);
        Assert.Contains("holds more than one statement", execute.Message);
        Assert.Contains("takes one statement", explain.Message);
        Assert.Contains("takes one statement", explainElsewhere.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
        Assert.Empty(engine.Executed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_query_is_an_error(string query)
    {
        var (runner, _, _) = Fixtures.Runner(Settings);

        await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("dev", query, null, null, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<McpException>(() => runner.ExplainQueryAsync("dev", query, null, null, CancellationToken.None));
    }
}

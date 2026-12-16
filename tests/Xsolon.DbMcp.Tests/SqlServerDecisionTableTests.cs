using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xsolon.DbMcp.Sql;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// The decision table with SQL Server targets:
/// | The call's target       | execute_query                                                                      |
/// |-------------------------|------------------------------------------------------------------------------------|
/// | A ReadOnly connection   | runs a read batch, in a transaction that is rolled back; refuses anything else first |
/// | Any other connection    | runs it: the login decides what it may do                                          |
/// | Every connection        | refuses SET PARSEONLY first                                                        |
/// </summary>
public class SqlServerDecisionTableTests
{
    private static readonly string Settings = Fixtures.SettingsFor(
        "sqlserver",
        ("sql-prod", "server=sql-prod;user=ro_x;database=acme_prod_Orders", true),
        ("sql-dev", "server=sql-dev;user=dev_x;database=acme_dev_Orders", false));

    private static (Tools.ToolRunner Runner, FakeEngine Engine) Runner()
    {
        var (runner, engine, _) = Fixtures.Runner(Settings, engine: new FakeEngine("sqlserver", SqlDialect.TSql));
        return (runner, engine);
    }

    [Theory]
    [InlineData("UPDATE dbo.jobrequest SET status = 1")]
    [InlineData("EXEC dbo.usp_cleanup")]
    [InlineData("sp_rename 'dbo.a', 'b'")]
    [InlineData("BEGIN TRAN; SELECT 1; COMMIT")]
    [InlineData("SELECT * INTO dbo.copy FROM dbo.jobrequest")]
    [InlineData("COMMIT; INSERT INTO dbo.t VALUES (1)")]
    public async Task A_read_only_connection_refuses_anything_but_a_read_before_opening_anything(string query)
    {
        var (runner, engine) = Runner();

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("sql-prod", query, null, null, null, null, CancellationToken.None));

        Assert.StartsWith("Refused, and nothing was sent: connection 'sql-prod'", ex.Message);
        Assert.Contains("a batch that starts with SELECT, WITH, DECLARE", ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
        Assert.Empty(engine.Executed);
    }

    [Theory]
    [InlineData("DECLARE @x int; SET @x = 1; SELECT @x")]
    [InlineData("SELECT * INTO #t FROM dbo.jobrequest; SELECT count(*) FROM #t")]
    public async Task A_read_only_connection_runs_a_read_batch_read_only(string query)
    {
        var (runner, engine) = Runner();

        string result = await runner.ExecuteQueryAsync("sql-prod", query, null, null, null, null, CancellationToken.None);

        Assert.Equal("ran: " + query, result);
        Assert.Equal([true], engine.ExecutedReadOnly);
    }

    [Theory]
    [InlineData("UPDATE dbo.jobrequest SET status = 1")]
    [InlineData("EXEC dbo.usp_cleanup")]
    [InlineData("BEGIN TRAN; UPDATE dbo.t SET a = 1")]
    public async Task Any_other_connection_runs_it(string query)
    {
        var (runner, engine) = Runner();

        string result = await runner.ExecuteQueryAsync("sql-dev", query, null, null, null, null, CancellationToken.None);

        Assert.Equal("ran: " + query, result);
        Assert.Equal([false], engine.ExecutedReadOnly);
    }

    [Theory]
    [InlineData("sql-prod")]
    [InlineData("sql-dev")]
    public async Task SET_PARSEONLY_is_refused_on_every_connection_before_opening_anything(string connection)
    {
        var (runner, engine) = Runner();

        McpException execute = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync(
            connection, "SET PARSEONLY ON; CREATE TABLE dbo.x (i int); SET PARSEONLY OFF;", null, null, null, null, CancellationToken.None));
        McpException explain = await Assert.ThrowsAsync<McpException>(() => runner.ExplainQueryAsync(
            connection, "SET PARSEONLY ON", null, null, CancellationToken.None));

        Assert.StartsWith($"Refused on connection '{connection}': SET PARSEONLY is refused on every connection", execute.Message);
        Assert.Contains("SET PARSEONLY", explain.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Fact]
    public async Task Explain_analyze_refuses_a_statement_that_would_end_its_transaction()
    {
        var (runner, engine) = Runner();

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExplainQueryAsync("sql-dev", "UPDATE dbo.t SET a = 1 COMMIT", null, true, CancellationToken.None));
        string plan = await runner.ExplainQueryAsync("sql-dev", "UPDATE dbo.t SET a = 1 COMMIT", null, false, CancellationToken.None);

        Assert.Contains("holds COMMIT", ex.Message);
        Assert.Equal("plan for: UPDATE dbo.t SET a = 1 COMMIT", plan);
        Assert.Equal(["EXPLAIN UPDATE dbo.t SET a = 1 COMMIT"], engine.Executed);
    }

    /// <summary>Issue 26: on a connection that isn't read-only, analyze refused only COMMIT and its kin in the text, so
    /// a COMMIT inside EXEC ended the transaction and kept the write.</summary>
    [Theory]
    [InlineData("sql-dev")]
    [InlineData("sql-prod")]
    public async Task Explain_analyze_refuses_dynamic_sql_before_opening_anything(string connection)
    {
        const string query = "EXEC('COMMIT; DELETE FROM dbo.t WHERE id = 6')";
        var (runner, engine) = Runner();

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExplainQueryAsync(connection, query, null, true, CancellationToken.None));

        Assert.StartsWith($"Refused on connection '{connection}': explain_query with analyze runs the statement", ex.Message);
        Assert.Contains("starts with EXEC", ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
        Assert.Empty(engine.Executed);
    }

    [Fact]
    public async Task Explain_without_analyze_still_plans_dynamic_sql()
    {
        const string query = "EXEC('COMMIT; DELETE FROM dbo.t WHERE id = 6')";
        var (runner, engine) = Runner();

        string plan = await runner.ExplainQueryAsync("sql-dev", query, null, false, CancellationToken.None);

        Assert.Equal("plan for: " + query, plan);
        Assert.Equal(["EXPLAIN " + query], engine.Executed);
    }

    [Fact]
    public async Task Explain_analyze_on_a_read_only_connection_must_be_a_read()
    {
        var (runner, engine) = Runner();

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExplainQueryAsync("sql-prod", "DELETE FROM dbo.t", null, true, CancellationToken.None));
        await runner.ExplainQueryAsync("sql-prod", "SELECT * FROM dbo.t", null, true, CancellationToken.None);

        Assert.Contains("with analyze the statement runs", ex.Message);
        Assert.Equal(["EXPLAIN ANALYZE SELECT * FROM dbo.t"], engine.Executed);
    }

    /// <summary>The reviewer's SQL Server texts. Before 1.3.4 a read-only connection ran each of them.</summary>
    [Theory]
    [InlineData("SELECT 1 --\r COMMIT DELETE FROM dbo.rv_t WHERE id = 1", "holds COMMIT")]
    [InlineData("SELECT 1; UPDATE #a SET id = 98 FROM dbo.rv_t AS #a WHERE #a.id = 3; SELECT id FROM dbo.rv_t", "holds UPDATE #a with a FROM clause")]
    [InlineData("SELECT 1; DELETE #a FROM dbo.rv_t AS #a WHERE #a.id = 3; SELECT id FROM dbo.rv_t", "holds DELETE #a with a FROM clause")]
    [InlineData("WITH #c AS (SELECT * FROM dbo.rv_t) DELETE FROM #c WHERE id = 1", "holds DELETE #c, which may name")]
    public async Task The_review_texts_are_refused_before_anything_is_opened(string query, string reason)
    {
        var (runner, engine) = Runner();

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("sql-prod", query, null, null, null, null, CancellationToken.None));

        Assert.StartsWith("Refused, and nothing was sent: connection 'sql-prod'", ex.Message);
        Assert.Contains("this query " + reason, ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Theory]
    [InlineData("sql-prod")]
    [InlineData("sql-dev")]
    public async Task SET_PARSEONLY_after_a_lone_CR_is_refused_on_every_connection(string connection)
    {
        var (runner, engine) = Runner();

        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync(connection, "SELECT 1 --\r SET PARSEONLY ON", null, null, null, null, CancellationToken.None));

        Assert.Contains("SET PARSEONLY is refused on every connection", ex.Message);
        Assert.Equal(0, engine.CreateConnectionCalls);
    }

    [Fact]
    public async Task A_read_only_connection_sends_a_read_batch_whole()
    {
        var (runner, engine) = Runner();

        await runner.ExecuteQueryAsync("sql-prod", "DECLARE @x int = 1; SELECT @x; -- note", null, null, null, null, CancellationToken.None);

        Assert.Equal(["DECLARE @x int = 1; SELECT @x; -- note"], engine.Executed);
    }
}

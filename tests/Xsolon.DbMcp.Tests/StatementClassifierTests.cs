using Xsolon.DbMcp.Sql;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class StatementClassifierTests
{
    [Theory]
    [InlineData("SELECT * FROM orders")]
    [InlineData("select comment, lock, share from t")]
    [InlineData("SELECT update_date, deleted_at, inserted_by, merged FROM t")]
    [InlineData("SELECT \"update\", \"delete\" FROM t")]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT a FROM x")]
    [InlineData("VALUES (1), (2)")]
    [InlineData("TABLE orders")]
    [InlineData("SHOW search_path")]
    [InlineData("(SELECT 1) UNION (SELECT 2)")]
    [InlineData("SELECT 'DELETE FROM t; UPDATE t SET a = 1'")]
    [InlineData("SELECT 1 -- then DELETE FROM t")]
    [InlineData("/* DELETE */ SELECT 1")]
    [InlineData("SELECT $$; DELETE FROM t$$")]
    [InlineData("SELECT E'it\\'s; DELETE FROM t'")]
    [InlineData("SELECT 1;")]
    [InlineData("SELECT 1;  -- trailing comment\n")]
    [InlineData("  \n select now()")]
    [InlineData("SELECT * FROM t FOR SHAREHOLDERS")]
    public void Postgres_reads(string sql)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.Postgres);

        Assert.True(c.IsRead, c.Reason);
        Assert.Null(c.Reason);
        Assert.True(c.IsSingleStatement);
    }

    [Theory]
    [InlineData("UPDATE t SET a = 1", "starts with UPDATE")]
    [InlineData("WITH x AS (DELETE FROM t RETURNING *) SELECT * FROM x", "holds DELETE")]
    [InlineData("WITH x AS (INSERT INTO t VALUES (1) RETURNING *) SELECT * FROM x", "holds INSERT")]
    [InlineData("SELECT * INTO t2 FROM t", "holds INTO")]
    [InlineData("SELECT * FROM t FOR UPDATE", "holds UPDATE")]
    [InlineData("SELECT * FROM t FOR NO KEY UPDATE", "holds UPDATE")]
    [InlineData("SELECT * FROM t FOR SHARE", "FOR SHARE")]
    [InlineData("SELECT * FROM t FOR KEY SHARE", "FOR SHARE")]
    [InlineData("SELECT 1; DELETE FROM t", "more than one statement")]
    [InlineData("SET search_path = x; SELECT 1", "more than one statement")]
    [InlineData("SET search_path = x", "starts with SET")]
    [InlineData("COMMIT; CREATE TABLE x (i int)", "more than one statement")]
    [InlineData("CREATE TABLE x (i int)", "starts with CREATE")]
    [InlineData("CALL refresh_all()", "starts with CALL")]
    [InlineData("DO $$BEGIN DELETE FROM t; END$$", "starts with DO")]
    [InlineData("MERGE INTO t USING s ON t.id = s.id WHEN MATCHED THEN DELETE", "starts with MERGE")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t", "explain_query")]
    [InlineData("SELECT 'x'; DELETE FROM t", "more than one statement")]
    [InlineData("SELECT 'a\\'; DELETE FROM t", "more than one statement")]
    [InlineData("; SELECT 1", "more than one statement")]
    [InlineData("1", "starts with no keyword")]
    public void Postgres_may_write(string sql, string reason)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.Postgres);

        Assert.False(c.IsRead);
        Assert.Contains(reason, c.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-- only a comment")]
    [InlineData("/* only a comment */")]
    public void Empty_text_is_not_a_read(string sql)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.Postgres);

        Assert.True(c.IsEmpty);
        Assert.False(c.IsRead);
    }

    [Fact]
    public void The_statement_end_is_its_semicolon_in_the_original_text()
    {
        const string sql = "SELECT ';' AS x; -- done";
        Classification c = StatementClassifier.Classify(sql, SqlDialect.Postgres);

        Assert.True(c.IsSingleStatement);
        Assert.Equal("SELECT ';' AS x", sql[..c.StatementEnd]);
    }

    [Fact]
    public void A_statement_with_no_semicolon_ends_at_the_end()
    {
        const string sql = "SELECT 1 -- note";

        Assert.Equal(sql.Length, StatementClassifier.Classify(sql, SqlDialect.Postgres).StatementEnd);
    }

    [Fact]
    public void Write_statements_can_still_be_single_statements()
    {
        Classification c = StatementClassifier.Classify("DELETE FROM t WHERE id = 1;", SqlDialect.Postgres);

        Assert.False(c.IsRead);
        Assert.True(c.IsSingleStatement);
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.jobrequest")]
    [InlineData("DECLARE @x int; SET @x = 1; SELECT @x")]
    [InlineData("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SELECT * FROM dbo.t")]
    [InlineData("SELECT * INTO #t FROM dbo.t; SELECT * FROM #t")]
    [InlineData("SELECT [Delete], [Update], [Exec] FROM dbo.t")]
    [InlineData("SELECT update_date, deleted_at, inserted_by FROM dbo.t")]
    [InlineData("DECLARE @delete int = 1; SELECT @delete")]
    [InlineData("SELECT N'DELETE FROM t; DROP TABLE t'")]
    [InlineData("SELECT 1 -- EXEC sp_x")]
    [InlineData("/* DELETE */ SELECT 1")]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT a FROM x")]
    [InlineData(";WITH x AS (SELECT 1 AS a) SELECT a FROM x")]
    [InlineData("SET NOCOUNT ON; SELECT 1")]
    [InlineData("IF EXISTS (SELECT 1 FROM dbo.t) SELECT 1 ELSE SELECT 2")]
    [InlineData("USE acme_dev_Orders; SELECT 1")]
    [InlineData("PRINT 'hello'")]
    [InlineData("BEGIN TRY SELECT 1 END TRY BEGIN CATCH SELECT ERROR_MESSAGE() END CATCH")]
    [InlineData("WHILE 1 = 0 SELECT 1")]
    [InlineData("SELECT * FROM dbo.t WITH (UPDLOCK)")]
    [InlineData("DECLARE @t TABLE (i int); INSERT INTO @t VALUES (1); UPDATE @t SET i = 2; DELETE FROM @t; SELECT * FROM @t")]
    [InlineData("SET NOCOUNT ON; CREATE TABLE #t (i int); INSERT #t VALUES (1); UPDATE #t SET i = 2; DELETE #t; TRUNCATE TABLE #t; DROP TABLE IF EXISTS #t; SELECT 1")]
    [InlineData("SELECT * INTO ##shared FROM dbo.t")]
    public void TSql_reads(string sql)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.TSql);

        Assert.True(c.IsRead, c.Reason);
        Assert.Null(c.Reason);
    }

    [Theory]
    [InlineData("SELECT * INTO dbo.t FROM dbo.s", "holds INTO")]
    [InlineData("sp_rename 'a', 'b'", "starts with sp_rename (a procedure call)")]
    [InlineData("app.rename_item 1, N'x'", "starts with app.rename_item (a procedure call)")]
    [InlineData("EXEC sp_helptext 'x'", "starts with EXEC")]
    [InlineData("SELECT 1; EXEC('DELETE FROM t')", "holds EXEC")]
    [InlineData("BEGIN TRAN; SELECT 1; COMMIT", "holds BEGIN TRAN")]
    [InlineData("SELECT 1; BEGIN DISTRIBUTED TRANSACTION", "holds BEGIN DISTRIBUTED TRANSACTION")]
    [InlineData("SELECT 1; SAVE TRAN s", "holds SAVE TRAN")]
    [InlineData("SELECT 1; COMMIT", "holds COMMIT")]
    [InlineData("SELECT 1; ROLLBACK", "holds ROLLBACK")]
    [InlineData("DISABLE TRIGGER t ON dbo.x", "starts with DISABLE")]
    [InlineData("SELECT 1; DISABLE TRIGGER t ON dbo.x", "holds DISABLE TRIGGER")]
    [InlineData("UPDATE dbo.t SET a = 1", "starts with UPDATE")]
    [InlineData("SELECT 1; UPDATE dbo.t SET a = 1", "holds UPDATE")]
    [InlineData("DECLARE @x int; DELETE FROM dbo.t", "holds DELETE")]
    [InlineData("SET NOCOUNT ON; DROP TABLE #a, dbo.b", "holds DROP")]
    [InlineData("SET NOCOUNT ON; INSERT INTO dbo.t VALUES (1)", "holds INSERT")]
    [InlineData("SET NOCOUNT ON; INSERT INTO [#t] VALUES (1)", "holds INSERT")]
    [InlineData("WITH x AS (SELECT 1 AS a) INSERT INTO dbo.t SELECT a FROM x", "holds INSERT")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'x', 'SELECT 1')", "holds OPENROWSET")]
    [InlineData("SELECT * FROM OPENQUERY(linked, 'SELECT 1')", "holds OPENQUERY")]
    [InlineData("DECLARE c CURSOR FOR SELECT a FROM dbo.t FOR UPDATE", "holds UPDATE")]
    [InlineData("MERGE dbo.t USING dbo.s ON t.id = s.id WHEN MATCHED THEN DELETE;", "starts with MERGE")]
    [InlineData("SELECT 1; CREATE INDEX ix ON #t (i)", "holds CREATE")]
    [InlineData("SET NOCOUNT ON; TRUNCATE TABLE dbo.t", "holds TRUNCATE")]
    [InlineData("SELECT 1; EXECUTE AS USER = 'x'", "holds EXECUTE")]
    [InlineData("WAITFOR DELAY '00:00:01'", "starts with WAITFOR")]
    [InlineData("1", "starts with no keyword")]
    public void TSql_may_write(string sql, string reason)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.TSql);

        Assert.False(c.IsRead);
        Assert.Contains(reason, c.Reason);
    }

    [Fact]
    public void A_TSql_read_may_be_a_batch_but_is_still_seen_as_more_than_one_statement()
    {
        Classification c = StatementClassifier.Classify("DECLARE @x int = 1; SELECT @x;", SqlDialect.TSql);

        Assert.True(c.IsRead);
        Assert.False(c.IsSingleStatement);
    }

    [Theory]
    [InlineData("SET PARSEONLY ON; CREATE TABLE dbo.x (i int); SET PARSEONLY OFF;")]
    [InlineData("set parseonly on")]
    [InlineData("SET NOCOUNT ON\nSET PARSEONLY ON\nSELECT 1")]
    public void TSql_SET_PARSEONLY_is_refused_whatever_the_connection(string sql)
    {
        Assert.Contains("SET PARSEONLY is refused on every connection", StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: false));
        Assert.Contains("SET PARSEONLY", StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: true));
    }

    [Theory]
    [InlineData("SELECT 'SET PARSEONLY ON'")]
    [InlineData("SELECT 1 -- SET PARSEONLY ON")]
    [InlineData("SELECT [parseonly] FROM dbo.t")]
    public void PARSEONLY_in_a_literal_comment_or_bracketed_name_is_not_refused(string sql)
    {
        Assert.Null(StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: false));
    }

    [Fact]
    public void Postgres_has_no_refusal_of_its_own()
    {
        Assert.Null(StatementClassifier.Refusal("SET PARSEONLY ON", SqlDialect.Postgres, forExplainAnalyze: true));
    }

    [Theory]
    [InlineData("UPDATE dbo.t SET a = 1 COMMIT", "COMMIT")]
    [InlineData("BEGIN TRANSACTION UPDATE dbo.t SET a = 1", "BEGIN TRANSACTION")]
    [InlineData("DELETE FROM dbo.t ROLLBACK", "ROLLBACK")]
    public void Explain_analyze_refuses_what_would_end_its_transaction(string sql, string word)
    {
        string? refusal = StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: true);

        Assert.Contains("rolled back", refusal);
        Assert.Contains("holds " + word, refusal);
        Assert.Null(StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: false));
    }
}

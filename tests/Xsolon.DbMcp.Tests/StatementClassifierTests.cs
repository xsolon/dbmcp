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

    /// <summary>Issue 26: a COMMIT inside dynamic SQL or a procedure ended explain_query's transaction, and what ran
    /// after it stayed. With analyze, SQL Server takes only a SELECT, INSERT, UPDATE, DELETE or MERGE without EXEC or a
    /// pass-through query. Without analyze nothing runs, so the plan is still shown.</summary>
    [Theory]
    [InlineData("EXEC('COMMIT; DELETE FROM dbo.t WHERE id = 6')", "starts with EXEC")]
    [InlineData("execute sp_executesql N'COMMIT; DELETE FROM dbo.t'", "starts with EXECUTE")]
    [InlineData("sp_executesql N'COMMIT; DELETE FROM dbo.t'", "starts with sp_executesql (a procedure call)")]
    [InlineData("app.cleanup 6", "starts with app.cleanup (a procedure call)")]
    [InlineData("DECLARE @x int", "starts with DECLARE")]
    [InlineData("TRUNCATE TABLE dbo.t", "starts with TRUNCATE")]
    [InlineData("[dbo].[cleanup]", "starts with no keyword")]
    [InlineData("INSERT INTO dbo.t EXEC dbo.p", "holds EXEC")]
    [InlineData("INSERT dbo.t EXECUTE ('COMMIT; SELECT 1')", "holds EXECUTE")]
    [InlineData("SELECT * FROM OPENQUERY(ls, 'DELETE FROM t; SELECT 1')", "holds OPENQUERY")]
    [InlineData("SELECT * FROM OpenRowset('MSOLEDBSQL', 'Server=x;Trusted_Connection=yes', 'SELECT 1')", "holds OPENROWSET")]
    [InlineData("DELETE FROM OPENDATASOURCE('MSOLEDBSQL', 'Server=x').db.dbo.t", "holds OPENDATASOURCE")]
    public void Explain_analyze_on_TSql_refuses_what_runs_SQL_it_cant_read(string sql, string reason)
    {
        string? refusal = StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: true);

        Assert.NotNull(refusal);
        Assert.Contains("explain_query with analyze runs the statement inside a transaction that is rolled back", refusal);
        Assert.Contains(reason, refusal);
        Assert.Contains("Nothing was sent", refusal);
        Assert.Null(StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: false));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.t")]
    [InlineData("select id from dbo.t where id = 6;")]
    [InlineData("(SELECT 1) UNION (SELECT 2)")]
    [InlineData(";WITH c AS (SELECT 1 AS x) SELECT x FROM c")]
    [InlineData("WITH c AS (SELECT id FROM dbo.t) DELETE FROM c WHERE id = 6")]
    [InlineData("INSERT dbo.t (id) VALUES (6)")]
    [InlineData("UPDATE dbo.t SET a = 1 WHERE id = 6")]
    [InlineData("DELETE FROM dbo.t WHERE id = 6")]
    [InlineData("MERGE dbo.t AS t USING dbo.s AS s ON t.id = s.id WHEN MATCHED THEN DELETE;")]
    [InlineData("/* EXEC x */ SELECT 'EXEC(''COMMIT'')' AS t -- EXEC y")]
    [InlineData("SELECT [exec], \"execute\", exec_count, @exec, #exec FROM dbo.t")]
    [InlineData("SELECT * FROM OPENJSON(N'[1]')")]
    public void Explain_analyze_on_TSql_takes_a_plain_statement(string sql)
    {
        Assert.Null(StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: true));
    }

    [Theory]
    [InlineData("EXECUTE prepared_delete")]
    [InlineData("DELETE FROM t WHERE id = 6")]
    public void Explain_analyze_on_Postgres_has_no_refusal_of_its_own(string sql)
    {
        // Postgres runs the statement as one statement of the protocol, in a transaction no statement can end.
        Assert.Null(StatementClassifier.Refusal(sql, SqlDialect.Postgres, forExplainAnalyze: true));
    }

    /// <summary>The reviewer's Postgres texts, each of which a read-only connection ran to the end before 1.3.4: the
    /// COMMIT ended dbmcp's rolled-back transaction and the DELETE stayed.</summary>
    public static TheoryData<string> PostgresRepros() => new()
    {
        // A lone CR ends a -- comment.
        "SELECT 1 --\r; COMMIT; BEGIN READ WRITE; DELETE FROM rv_t WHERE id = 1; COMMIT",
        // E'…' continued on the next line keeps its backslash escapes.
        "SELECT E'a'\n'\\''; COMMIT; BEGIN READ WRITE; DELETE FROM rv_t WHERE id = 2; COMMIT; --'",
        // @ is an operator character, so $$ starts a dollar quote after <@.
        "SELECT '{a}'::text[] <@$${'}$$ ; COMMIT; BEGIN READ WRITE; DELETE FROM rv_t WHERE id = 77; COMMIT; --'",
        // and so does E'.
        "SELECT '{a}'::text[] <@E'{\\'}'; COMMIT; BEGIN READ WRITE; DELETE FROM rv_t WHERE id = 3; COMMIT; --'",
        // explain_query's text.
        "SELECT 1 --\r; COMMIT; BEGIN READ WRITE; DELETE FROM rv_t WHERE id = 10; COMMIT",
    };

    [Theory]
    [MemberData(nameof(PostgresRepros))]
    public void Postgres_the_review_texts_hold_more_than_one_statement(string sql)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.Postgres);

        Assert.False(c.IsRead);
        Assert.False(c.IsSingleStatement);
        Assert.Equal("holds more than one statement", c.Reason);
    }

    [Theory]
    [InlineData("SELECT 1 --\v INTO t2", true)]
    [InlineData("SELECT 1 --\r INTO t2", false)]
    [InlineData("SELECT 1 -- note\rFOR UPDATE", false)]
    [InlineData("SELECT E'a'\r\n'\\'' AS x INTO t2 --'", false)]
    [InlineData("SELECT 1 @E'\\'' INTO t2 --'", false)]
    [InlineData("SELECT $·$ INTO t2 $·$", true)]
    public void Postgres_a_write_word_after_a_lexing_edge_is_seen(string sql, bool isRead)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.Postgres);

        Assert.Equal(isRead, c.IsRead);
    }

    [Theory]
    [InlineData("SELECT 1 --\r COMMIT DELETE FROM dbo.rv_t WHERE id = 1", "holds COMMIT")]
    [InlineData("SELECT 1 --\r DELETE FROM dbo.rv_t WHERE id = 1", "holds DELETE")]
    [InlineData("SELECT 1 --\r ROLLBACK", "holds ROLLBACK")]
    [InlineData("SELECT 1 --\r BEGIN TRAN", "holds BEGIN TRAN")]
    [InlineData("SELECT 1 --\r SAVE TRANSACTION s", "holds SAVE TRANSACTION")]
    [InlineData("SELECT 1 --\r EXEC sp_who", "holds EXEC")]
    public void TSql_a_lone_CR_ends_a_comment(string sql, string reason)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.TSql);

        Assert.False(c.IsRead);
        Assert.Equal(reason, c.Reason);
    }

    [Theory]
    [InlineData("SELECT 1 --\r SET PARSEONLY ON")]
    [InlineData("SELECT 1 --\r\n SET PARSEONLY ON")]
    public void TSql_SET_PARSEONLY_after_a_lone_CR_is_refused(string sql)
    {
        Assert.Contains("SET PARSEONLY is refused on every connection", StatementClassifier.Refusal(sql, SqlDialect.TSql, forExplainAnalyze: false));
    }

    [Fact]
    public void Explain_analyze_sees_a_COMMIT_after_a_lone_CR()
    {
        Assert.Contains("holds COMMIT", StatementClassifier.Refusal("SELECT 1 --\r COMMIT", SqlDialect.TSql, forExplainAnalyze: true));
    }

    /// <summary>
    /// A #name in an UPDATE or DELETE can be an alias its FROM clause gives another table, and then the statement
    /// writes that table. The reviewer's texts updated and deleted rows of dbo.rv_t on a read-only connection: the
    /// rollback undid them, but its triggers fired.
    /// </summary>
    [Theory]
    [InlineData("SELECT 1; UPDATE #a SET id = 98 FROM dbo.rv_t AS #a WHERE #a.id = 3; SELECT id FROM dbo.rv_t", "holds UPDATE #a with a FROM clause")]
    [InlineData("SELECT 1; DELETE #a FROM dbo.rv_t AS #a WHERE #a.id = 3; SELECT id FROM dbo.rv_t", "holds DELETE #a with a FROM clause")]
    [InlineData("SELECT 1; DELETE FROM #a FROM dbo.rv_t #a WHERE #a.id = 3", "holds DELETE #a with a FROM clause")]
    [InlineData("SELECT 1; UPDATE #a SET id = 98 FROM dbo.rv_t AS [#a] WHERE id = 3", "holds UPDATE #a with a FROM clause")]
    [InlineData("SET NOCOUNT ON UPDATE #a SET id = 1 FROM dbo.rv_t #a", "holds UPDATE #a with a FROM clause")]
    [InlineData("SET NOCOUNT ON; UPDATE #t SET a = 1 SELECT a FROM #t", "holds UPDATE #t with a FROM clause")]
    [InlineData("SELECT 1; UPDATE [#a] SET id = 98 FROM dbo.rv_t AS #a", "holds UPDATE")]
    [InlineData("UPDATE #a SET id = 99 FROM dbo.rv_t AS #a WHERE #a.id = 2 COMMIT", "starts with UPDATE")]
    public void TSql_an_UPDATE_or_DELETE_of_a_hash_name_with_a_FROM_clause_may_write(string sql, string reason)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.TSql);

        Assert.False(c.IsRead);
        Assert.StartsWith(reason, c.Reason);
    }

    /// <summary>
    /// A #name can also name a common table expression, and WITH #c AS (SELECT … FROM dbo.t) DELETE FROM #c deletes
    /// from dbo.t. SQL Server matches the name by its collation, so a quoted name, #C or a full-width #ｃ match #c too.
    /// </summary>
    [Theory]
    [InlineData("WITH #c AS (SELECT * FROM dbo.rv_t) DELETE FROM #c WHERE id = 1", "holds DELETE #c, which may name")]
    [InlineData("WITH #c AS (SELECT * FROM dbo.rv_t) UPDATE #c SET id = 50 WHERE id = 2", "holds UPDATE #c, which may name")]
    [InlineData("WITH #c AS (SELECT * FROM dbo.rv_t) INSERT INTO #c (id) VALUES (60)", "holds INSERT #c, which may name")]
    [InlineData("WITH #c (id) AS (SELECT id FROM dbo.rv_t) INSERT #c VALUES (60)", "holds INSERT #c, which may name")]
    [InlineData("WITH [#c] AS (SELECT * FROM dbo.rv_t) DELETE FROM #c WHERE id = 1", "holds DELETE #c, which may name")]
    [InlineData("WITH \"#c\" AS (SELECT * FROM dbo.rv_t) DELETE FROM #c WHERE id = 1", "holds DELETE #c, which may name")]
    [InlineData("WITH #C AS (SELECT * FROM dbo.rv_t) DELETE FROM #c WHERE id = 1", "holds DELETE #c, which may name")]
    [InlineData("WITH #ｃ AS (SELECT * FROM dbo.rv_t) DELETE FROM #c WHERE id = 1", "holds DELETE #c, which may name")]
    [InlineData("WITH x AS (SELECT 1 AS n), #c AS (SELECT * FROM dbo.rv_t) DELETE FROM #c", "holds DELETE #c, which may name")]
    [InlineData("WITH /* c */ #c AS (SELECT * FROM dbo.rv_t) DELETE FROM #c", "holds DELETE #c, which may name")]
    [InlineData("WITH #c AS (SELECT * FROM dbo.rv_t) MERGE #c AS t USING (SELECT 1 AS id) AS s ON t.id = s.id WHEN MATCHED THEN DELETE;", "holds MERGE #c, which may name")]
    [InlineData("SELECT 1; WITH #c AS (SELECT * FROM dbo.rv_t) SELECT * INTO #c FROM #c", "holds INTO #c, which may name")]
    public void TSql_a_write_to_a_hash_name_that_may_name_a_common_table_expression_may_write(string sql, string reason)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.TSql);

        Assert.False(c.IsRead);
        Assert.StartsWith(reason, c.Reason);
    }

    /// <summary>What stays a read: a FROM inside parentheses or after the statement's ;, a common table expression
    /// with a plain name, an @table variable (an alias or a common table expression can't start with @), and a
    /// computed column with a plain name.</summary>
    [Theory]
    [InlineData("SELECT 1; UPDATE #t SET a = (SELECT max(id) FROM dbo.t); SELECT a FROM #t")]
    [InlineData("SELECT 1; DELETE FROM #t WHERE id IN (SELECT id FROM dbo.t); SELECT * FROM #t")]
    [InlineData("SELECT 1; UPDATE #t SET a = 1; SELECT * FROM #t")]
    [InlineData("WITH x AS (SELECT 1 AS a) INSERT INTO #t SELECT a FROM x")]
    [InlineData("WITH x (a) AS (SELECT 1), y AS (SELECT 2 AS b) SELECT * INTO #t FROM x, y")]
    [InlineData("DECLARE @t TABLE (i int); UPDATE @t SET i = 1 FROM @t AS t JOIN dbo.x ON x.i = t.i; DELETE @t FROM @t AS t JOIN dbo.x ON x.i = t.i")]
    [InlineData("SET NOCOUNT ON; CREATE TABLE #t (a int, b AS (a * 2)); INSERT #t (a) VALUES (1); SELECT * FROM #t")]
    public void TSql_session_table_writes_that_stay_reads(string sql)
    {
        Classification c = StatementClassifier.Classify(sql, SqlDialect.TSql);

        Assert.True(c.IsRead, c.Reason);
    }

    [Fact]
    public void TSql_a_quoted_name_before_AS_paren_counts_as_a_possible_common_table_expression()
    {
        Classification c = StatementClassifier.Classify(
            "SET NOCOUNT ON; CREATE TABLE #t (a int, [b] AS (a * 2)); INSERT #t (a) VALUES (1)", SqlDialect.TSql);

        Assert.False(c.IsRead);
        Assert.StartsWith("holds INSERT #t, which may name", c.Reason);
    }
}

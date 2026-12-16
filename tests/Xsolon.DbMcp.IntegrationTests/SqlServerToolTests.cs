using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using ModelContextProtocol;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>Every tool against a real SQL Server (the docker-compose container), and the rules that need one to prove.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerToolTests
{
    private readonly SqlServerFixture _db;

    public SqlServerToolTests(SqlServerFixture db)
    {
        _db = db;
    }

    private static CancellationToken None => CancellationToken.None;

    private Task<string> Run(string connection, string query, string? database = null, int? timeoutSeconds = null) =>
        _db.Runner.ExecuteQueryAsync(connection, query, database, null, null, timeoutSeconds, None);

    private async Task<int> ItemCountAsync() => Convert.ToInt32(await _db.ScalarAsync("SELECT count(*) FROM app.items"));

    /// <summary>
    /// Issue 25: a call that waits its turn can run out of budget while its statement runs. SqlClient reports the
    /// cancelled command as a SqlException, which came back as "Operation cancelled by user" instead of the timeout.
    /// The first call takes about 3.5 s of the second one's 6 s budget, and the second one's statement would run 10 s,
    /// so the budget ends before its 5 s command timeout can.
    /// </summary>
    [SqlServerFact]
    public async Task A_budget_that_runs_out_while_the_statement_runs_says_so()
    {
        string main = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString) { InitialCatalog = _db.Database, ApplicationName = _db.ApplicationName }.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object> { ["ss-budget"] = new { Engine = "sqlserver", ConnectionString = main } },
            ["Limits"] = new { CommandTimeoutSeconds = 5, ToolCallTimeoutSeconds = 6 },
        });
        var runner = new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new SqlServerEngine()]), new ConnectionGate());

        Task<string> first = runner.ExecuteQueryAsync("ss-budget", "WAITFOR DELAY '00:00:03.500'; SELECT 1 AS first_call", null, null, null, null, None);
        await Task.Delay(300);
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("ss-budget", "WAITFOR DELAY '00:00:10'; SELECT 2 AS second_call", null, null, null, null, None));

        Assert.Contains("first_call", await first);
        Assert.Equal(
            "the call ran past its 6 s budget and was cancelled; a transaction it held was rolled back. " +
            "Pass timeoutSeconds, up to 600, for a longer statement.",
            ex.Message);
    }

    /// <summary>
    /// Issue 31: notes share a reserve, and twenty PRINT messages in a reply already full could push out the note that
    /// the batch left a transaction open. That note always stays, and the messages that don't fit are counted.
    /// </summary>
    [SqlServerFact]
    public async Task A_full_reply_of_messages_still_says_the_open_transaction_was_rolled_back()
    {
        string main = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString) { InitialCatalog = _db.Database, ApplicationName = _db.ApplicationName }.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object> { ["ss-small"] = new { Engine = "sqlserver", ConnectionString = main } },
            ["Limits"] = new { MaxOutputChars = 1200 },
        });
        var runner = new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new SqlServerEngine()]), new ConnectionGate());
        string prints = string.Concat(Enumerable.Range(1, 20).Select(i => $"PRINT 'message {i:00} {new string('m', 80)}'; "));

        string text = await runner.ExecuteQueryAsync(
            "ss-small", "BEGIN TRAN; " + prints + "SELECT TOP (40) REPLICATE('y', 60) AS y FROM sys.all_objects;", null, null, null, null, None);

        Assert.True(text.Length <= 1200, $"{text.Length} characters");
        Assert.Contains("Output stopped at 1,200 characters", text);
        Assert.Contains("- message 01 ", text);
        Assert.Contains("\nThis batch left a transaction open; it was rolled back.\n", text);
        Assert.EndsWith(" more notes didn't fit.)", text);
    }

    [SqlServerFact]
    public void List_connections_shows_the_four()
    {
        string text = _db.Runner.ListConnections();

        Assert.Contains($"| ss | sqlserver |", text);
        Assert.Contains($"| {_db.Database} | any | no | test database | ok |", text);
        Assert.Contains($"| {_db.Database} | any | yes | test database, read-only | ok |", text);
        Assert.Contains("| (none: pass database) | any | no | the test server, no database | ok |", text);
        Assert.DoesNotContain("Password", text, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerFact]
    public async Task A_server_level_connection_lists_the_test_database_and_the_system_ones()
    {
        string text = await _db.Runner.ListDatabasesAsync("ss-server", None);

        Assert.Contains("- " + _db.Database, text);
        Assert.Contains("- master", text);
        Assert.True(text.IndexOf("- " + _db.Database, StringComparison.Ordinal) < text.IndexOf("- master", StringComparison.Ordinal), "user databases come first");
    }

    [SqlServerFact]
    public async Task A_server_level_connection_needs_a_database_and_names_them()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() => Run("ss-server", "SELECT 1"));
        string named = await Run("ss-server", "SELECT DB_NAME() AS db", _db.Database);
        string upper = await Run("ss-server", "SELECT DB_NAME() AS db", _db.Database.ToUpperInvariant());

        Assert.Contains("names no database of its own: pass database, one of:", ex.Message);
        Assert.Contains(_db.Database, ex.Message);
        Assert.Contains("| " + _db.Database + " |", named);
        Assert.Contains("| " + _db.Database + " |", upper);
    }

    [SqlServerFact]
    public async Task Execute_query_returns_a_table()
    {
        string text = await Run("ss", "SELECT id, name FROM app.items ORDER BY id");

        Assert.Contains("Result set 1: 3 rows", text);
        Assert.Contains("| id | name |", text);
        Assert.Contains("| 1 | one |", text);
    }

    [SqlServerFact]
    public async Task A_batch_gives_its_result_sets_and_its_messages()
    {
        string text = await Run("ss", "SELECT 1 AS a; SELECT 2 AS b; PRINT 'printed here'");

        Assert.Contains("Result set 1: 1 row", text);
        Assert.Contains("Result set 2: 1 row", text);
        Assert.Contains("Messages:", text);
        Assert.Contains("- printed here", text);
    }

    [SqlServerFact]
    public async Task A_database_error_reads_as_SQL_Server_shows_it()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() => Run("ss", "SELECT * FROM app.nope"));

        Assert.StartsWith("Msg 208, Level 16, State 1, Line 1: Invalid object name 'app.nope'.", ex.Message);
    }

    [SqlServerFact]
    public async Task A_CLR_type_is_shown_as_unreadable_and_the_rest_of_the_row_comes_back()
    {
        string text = await Run("ss", "SELECT CAST('/1/' AS hierarchyid) AS h, CAST('/1/' AS hierarchyid).ToString() AS h_text, 7 AS n");

        Assert.Contains("hierarchyid: unreadable here; cast it to text>", text);
        Assert.Contains("| /1/ | 7 |", text);
    }

    [SqlServerFact]
    public async Task A_vector_column_shows_its_values_as_the_array_CAST_reads_back()
    {
        string text = await Run("ss", """
            CREATE TABLE #embeddings (id int NOT NULL, v vector(3) NULL);
            INSERT #embeddings (id, v) VALUES (1, '[1,2,3]'), (2, '[0.5,-1.25,1e-7]'), (3, NULL);
            SELECT id, v FROM #embeddings ORDER BY id;
            """);
        string again = await Run("ss", "SELECT CAST('[0.5,-1.25,1E-07]' AS vector(3)) AS v");
        string cut = await _db.Runner.ExecuteQueryAsync("ss", "SELECT CAST('[0.5,-1.25,1e-7]' AS vector(3)) AS v", null, null, 8, null, None);

        Assert.Contains("| 1 | [1,2,3] |", text);
        Assert.Contains("| 2 | [0.5,-1.25,1E-07] |", text);
        Assert.Contains("| 3 | NULL |", text);
        Assert.Contains("| [0.5,-1.25,1E-07] |", again);
        Assert.Contains("| [0.5,-1.… |", cut);
        Assert.Contains("Values longer than 8 characters were cut", cut);
    }

    [SqlServerFact]
    public async Task List_schemas_and_objects()
    {
        string schemas = await _db.Runner.ListSchemasAsync("ss", null, None);
        string all = await _db.Runner.ListObjectsAsync("ss", null, "app", null, null, None);
        string views = await _db.Runner.ListObjectsAsync("ss", null, null, "view", null, None);
        string named = await _db.Runner.ListObjectsAsync("ss", null, null, null, "ITEM_N%", None);

        Assert.Contains("| app |", schemas);
        Assert.Contains("| dbo |", schemas);
        Assert.DoesNotContain("| sys |", schemas);
        Assert.DoesNotContain("db_datareader", schemas);
        Assert.Contains("| app | items | table |", all);
        Assert.Contains("| app | item_names | view |", all);
        Assert.Contains("| app | item_count | function |", all);
        Assert.Contains("| app | rename_item | procedure |", all);
        Assert.Contains("| app | item_seq | sequence |", all);
        Assert.Contains("1 object in", views);
        Assert.Contains("| app | item_names | view |", named);
        Assert.Contains("| app | item_notes | table |", named);
    }

    [SqlServerFact]
    public async Task Describe_a_table()
    {
        string text = await _db.Runner.DescribeObjectAsync("ss", "app.items", null, None);

        Assert.Contains("## app.items (table)", text);
        Assert.Contains("Comment: items for the dbmcp tests", text);
        Assert.Contains("| name | nvarchar(50) | not null |", text);
        Assert.Contains("| update_date | date | null | (CONVERT([date],getdate())) |", text);
        Assert.Contains("| Delete | bit | null |", text);
        Assert.Contains("| pk_items | primary key | PRIMARY KEY CLUSTERED (id) |", text);
        Assert.Contains("NONCLUSTERED INDEX items_name (name)", text);
        Assert.Contains("| fk_notes_item | app.item_notes | FOREIGN KEY (item_id) REFERENCES app.items (id) |", text);
    }

    [SqlServerFact]
    public async Task Describe_a_view_a_function_a_procedure_and_a_sequence()
    {
        string view = await _db.Runner.DescribeObjectAsync("ss", "item_names", null, None);
        string function = await _db.Runner.DescribeObjectAsync("ss", "app.item_count", null, None);
        string procedure = await _db.Runner.DescribeObjectAsync("ss", "[app].[rename_item]", null, None);
        string sequence = await _db.Runner.DescribeObjectAsync("ss", "app.item_seq", null, None);

        Assert.Contains("CREATE VIEW app.item_names AS SELECT id, name FROM app.items", view);
        Assert.Contains("Returns: int", function);
        Assert.Contains("Language: SQL", function);
        Assert.Contains("Parameters: @id int, @name nvarchar(50)", procedure);
        Assert.Contains("### Sequence", sequence);
        Assert.Contains("| int | 1 | 1 |", sequence);
    }

    [SqlServerFact]
    public async Task Without_VIEW_DEFINITION_a_definition_is_said_to_be_hidden_not_empty()
    {
        string text = await _db.Runner.DescribeObjectAsync("ss-reader", "app.item_names", null, None);

        Assert.Contains("## app.item_names (view)", text);
        Assert.Contains(SqlServerEngine.NoDefinition, text);
    }

    [SqlServerFact]
    public async Task Describe_something_that_isnt_there()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() => _db.Runner.DescribeObjectAsync("ss", "app.nothing", null, None));

        Assert.Contains("no table, view, sequence, procedure or function named app.nothing", ex.Message);
    }

    [SqlServerFact]
    public async Task Showplan_plans_a_delete_and_runs_nothing()
    {
        string text = await _db.Runner.ExplainQueryAsync("ss", "DELETE FROM app.items WHERE id = 1", null, null, None);

        Assert.Contains("Plan from SET SHOWPLAN_ALL: the statement did not run.", text);
        Assert.Contains("| StmtText | EstimateRows | EstimateIO | EstimateCPU | TotalSubtreeCost |", text);
        Assert.Contains("Clustered Index Delete", text);
        Assert.Equal(3, await ItemCountAsync());
    }

    [SqlServerFact]
    public async Task Explain_analyze_of_a_delete_runs_it_and_rolls_it_back()
    {
        string text = await _db.Runner.ExplainQueryAsync("ss", "DELETE FROM app.items WHERE id = 2", null, true, None);

        Assert.Contains("Plan from SET STATISTICS PROFILE: the statement ran inside a transaction that was rolled back.", text);
        Assert.Contains("| Rows | Executes | StmtText |", text);
        Assert.Equal(3, await ItemCountAsync());
    }

    /// <summary>
    /// Issue 26: on a connection that isn't read-only, explain_query with analyze ran EXEC('COMMIT; DELETE …'). The
    /// COMMIT ended its rolled-back transaction, the DELETE stayed, and the reply was a bare Msg 266. Each text is now
    /// refused before anything is sent, and every row stays.
    /// </summary>
    [SqlServerFact]
    public async Task Explain_analyze_refuses_dynamic_sql_and_every_row_stays()
    {
        string[] texts =
        [
            "EXEC('COMMIT; DELETE FROM app.items WHERE id = 3')",
            "sp_executesql N'COMMIT; DELETE FROM app.items WHERE id = 3'",
            "INSERT app.items (id, name) EXEC('COMMIT; SELECT 9, N''nine''')",
        ];
        object? names = await _db.ScalarAsync("SELECT STRING_AGG(name, N',') WITHIN GROUP (ORDER BY id) FROM app.items");

        foreach (string text in texts)
        {
            McpException ex = await Assert.ThrowsAsync<McpException>(() => _db.Runner.ExplainQueryAsync("ss", text, null, true, None));

            Assert.StartsWith("Refused on connection 'ss': explain_query with analyze runs the statement", ex.Message);
            Assert.Contains("Nothing was sent", ex.Message);
            Assert.Equal(3, await ItemCountAsync());
            Assert.Equal(names, await _db.ScalarAsync("SELECT STRING_AGG(name, N',') WITHIN GROUP (ORDER BY id) FROM app.items"));
        }
    }

    /// <summary>
    /// The guard behind that refusal, and what the bug did. The issue's text, sent straight to the engine as if the
    /// check had missed it, deletes the row for good; the reply now says what ran may have been committed.
    /// </summary>
    [SqlServerFact]
    public async Task Dynamic_sql_that_commits_under_analyze_is_said_to_have_maybe_committed()
    {
        await using (SqlConnection admin = await _db.OpenAdminAsync())
        {
            await SqlServerFixture.ExecuteAsync(admin, "CREATE TABLE app.dynamic_probe (i int); INSERT app.dynamic_probe VALUES (1), (2);");
        }

        try
        {
            var engine = new SqlServerEngine();
            var limits = new LimitSettings();
            string connection = engine.BuildConnectionString(SqlServerFixture.ConnectionString!, _db.Database, readOnly: false, limits);

            McpException ex;
            await using (DbConnection open = engine.CreateConnection(connection))
            {
                await open.OpenAsync();
                ex = await Assert.ThrowsAsync<McpException>(() => engine.ExplainAsync(
                    open, "EXEC('COMMIT; DELETE FROM app.dynamic_probe WHERE i = 1')", analyze: true, readOnly: false,
                    new ExecuteOptions(10, 100, 30), new ResultFormatter(limits), None));
            }

            Assert.StartsWith("Msg 266,", ex.Message);
            Assert.EndsWith(SqlServerEngine.TransactionEndedOnError, ex.Message);
            Assert.Equal(1, Convert.ToInt32(await _db.ScalarAsync("SELECT count(*) FROM app.dynamic_probe")));
        }
        finally
        {
            await using SqlConnection admin = await _db.OpenAdminAsync();
            await SqlServerFixture.ExecuteAsync(admin, "DROP TABLE IF EXISTS app.dynamic_probe");
        }
    }

    /// <summary>
    /// What no check of the text can see: a trigger that commits. Under analyze the DELETE fires it, the COMMIT keeps the
    /// DELETE, and SQL Server fails the batch with Msg 3609. The reply says what ran may have been committed, and it
    /// was. The same on a read-only connection's engine path, should its check ever let a write through.
    /// </summary>
    [SqlServerFact]
    public async Task A_triggers_COMMIT_is_said_to_have_maybe_committed()
    {
        await using (SqlConnection admin = await _db.OpenAdminAsync())
        {
            await SqlServerFixture.ExecuteAsync(admin, "CREATE TABLE app.trigger_probe (i int); INSERT app.trigger_probe VALUES (1), (2), (3);");
            await SqlServerFixture.ExecuteAsync(admin, "CREATE TRIGGER app.trigger_probe_commits ON app.trigger_probe AFTER DELETE AS COMMIT");
        }

        try
        {
            McpException analyze = await Assert.ThrowsAsync<McpException>(() =>
                _db.Runner.ExplainQueryAsync("ss", "DELETE FROM app.trigger_probe WHERE i = 1", null, true, None));

            var engine = new SqlServerEngine();
            var limits = new LimitSettings();
            string connection = engine.BuildConnectionString(SqlServerFixture.ConnectionString!, _db.Database, readOnly: true, limits);
            McpException execute;
            await using (DbConnection open = engine.CreateConnection(connection))
            {
                await open.OpenAsync();
                execute = await Assert.ThrowsAsync<McpException>(() => engine.ExecuteAsync(
                    open, "DELETE FROM app.trigger_probe WHERE i = 2", readOnly: true, new ExecuteOptions(10, 100, 30), new ResultFormatter(limits), None));
            }

            Assert.Contains("Msg 3609,", analyze.Message);
            Assert.EndsWith(SqlServerEngine.TransactionEndedOnError, analyze.Message);
            Assert.Contains("Msg 3609,", execute.Message);
            Assert.EndsWith(SqlServerEngine.TransactionEndedOnError, execute.Message);
            Assert.Equal(1, Convert.ToInt32(await _db.ScalarAsync("SELECT count(*) FROM app.trigger_probe")));
        }
        finally
        {
            await using SqlConnection admin = await _db.OpenAdminAsync();
            await SqlServerFixture.ExecuteAsync(admin, "DROP TABLE IF EXISTS app.trigger_probe");
        }
    }

    /// <summary>An ordinary error leaves the call's transaction open, so the reply is the error alone, and the rollback
    /// undoes what ran before it.</summary>
    [SqlServerFact]
    public async Task An_ordinary_error_in_the_rolled_back_transaction_says_nothing_more()
    {
        McpException analyze = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExplainQueryAsync("ss", "INSERT app.items (id, name) VALUES (4, N'four'), (1, N'again')", null, true, None));
        McpException readOnly = await Assert.ThrowsAsync<McpException>(() => Run("ss-ro", "SELECT 1; SELECT * FROM app.nothing"));

        Assert.StartsWith("Msg 2627,", analyze.Message);
        Assert.DoesNotContain("may have been committed", analyze.Message);
        Assert.StartsWith("Msg 208,", readOnly.Message);
        Assert.DoesNotContain("may have been committed", readOnly.Message);
        Assert.Equal(3, await ItemCountAsync());
    }

    [SqlServerFact]
    public async Task Explain_refuses_two_statements_and_runs_neither()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExplainQueryAsync("ss", "SELECT 1; DELETE FROM app.items", null, true, None));

        Assert.Contains("takes one statement", ex.Message);
        Assert.Equal(3, await ItemCountAsync());
    }

    [SqlServerFact]
    public async Task A_login_without_SHOWPLAN_is_told_so()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExplainQueryAsync("ss-reader", "SELECT * FROM app.items", null, null, None));

        Assert.Contains("no SHOWPLAN permission in this database (Msg 262)", ex.Message);
    }

    [SqlServerFact]
    public async Task A_transaction_a_batch_leaves_open_is_rolled_back_and_said_so()
    {
        string text = await Run("ss", "BEGIN TRAN; UPDATE app.items SET name = N'held' WHERE id = 1");

        Assert.Contains("Rows affected: 1.", text);
        Assert.Contains("This batch left a transaction open; it was rolled back.", text);
        Assert.Equal("one", await _db.ScalarAsync("SELECT name FROM app.items WHERE id = 1"));
        Assert.Equal(0, Convert.ToInt32(await _db.ScalarAsync(
            $"SELECT count(*) FROM sys.dm_tran_session_transactions t JOIN sys.dm_exec_sessions s ON s.session_id = t.session_id WHERE s.program_name = N'{_db.ApplicationName}'")));
    }

    [SqlServerFact]
    public async Task A_batch_that_leaves_NOEXEC_or_SHOWPLAN_on_is_said_to_be_unreadable()
    {
        string noexec = await Run("ss", "SET NOEXEC ON; SELECT 1");
        string showplan = await Run("ss", "SET SHOWPLAN_ALL ON");

        Assert.Contains("couldn't be read after the batch (it may have left SET NOEXEC, FMTONLY or SHOWPLAN on)", noexec);
        Assert.Contains("couldn't be read after the batch", showplan);
    }

    /// <summary>
    /// A batch that has created a table in real use. The tool refuses it and nothing is created. The same batch sent
    /// straight through SqlClient does create the table: that is why the refusal exists. If that half ever fails,
    /// record what the server does before changing the rule.
    /// </summary>
    [SqlServerFact]
    public async Task SET_PARSEONLY_is_refused_because_it_runs_what_sits_between_on_and_off()
    {
        const string batch = "SET PARSEONLY ON; CREATE TABLE app.parsed_only (i int); SET PARSEONLY OFF;";

        McpException refused = await Assert.ThrowsAsync<McpException>(() => Run("ss", batch));
        object? afterTool = await _db.ScalarAsync("SELECT OBJECT_ID(N'app.parsed_only')");

        await using (SqlConnection direct = await _db.OpenAdminAsync())
        {
            await SqlServerFixture.ExecuteAsync(direct, batch);
        }

        object? afterDirect = await _db.ScalarAsync("SELECT OBJECT_ID(N'app.parsed_only')");

        Assert.Contains("SET PARSEONLY is refused on every connection", refused.Message);
        Assert.Null(afterTool);
        Assert.NotNull(afterDirect);
    }

    [SqlServerFact]
    public async Task A_read_only_connection_runs_a_read_batch_with_a_temp_table()
    {
        string text = await Run("ss-ro", "DECLARE @min int = 2; SELECT * INTO #t FROM app.items WHERE id >= @min; SELECT count(*) AS n FROM #t");

        Assert.Contains("| n |", text);
        Assert.Contains("| 2 |", text);
    }

    [SqlServerFact]
    public async Task A_read_only_connection_refuses_a_write_before_sending_it()
    {
        McpException update = await Assert.ThrowsAsync<McpException>(() => Run("ss-ro", "UPDATE app.items SET name = N'x'"));
        McpException commit = await Assert.ThrowsAsync<McpException>(() => Run("ss-ro", "COMMIT; INSERT INTO app.items (id, name) VALUES (9, N'nine')"));
        McpException procedure = await Assert.ThrowsAsync<McpException>(() => Run("ss-ro", "app.rename_item 1, N'x'"));

        Assert.StartsWith("Refused, and nothing was sent", update.Message);
        Assert.StartsWith("Refused, and nothing was sent", commit.Message);
        Assert.Contains("(a procedure call)", procedure.Message);
        Assert.Equal(3, await ItemCountAsync());
        Assert.Equal("one", await _db.ScalarAsync("SELECT name FROM app.items WHERE id = 1"));
    }

    [SqlServerFact]
    public async Task Elsewhere_the_login_decides_what_can_be_written()
    {
        string updated = await Run("ss", "UPDATE app.items SET name = N'three' WHERE id = 3");
        McpException denied = await Assert.ThrowsAsync<McpException>(() => Run("ss-reader", "UPDATE app.items SET name = N'x' WHERE id = 3"));
        string read = await Run("ss-reader", "SELECT name FROM app.items WHERE id = 3");

        Assert.Contains("Rows affected: 1.", updated);
        Assert.StartsWith("Msg 229, Level 14", denied.Message);
        Assert.Contains("| three |", read);
    }

    [SqlServerFact]
    public async Task A_statement_past_its_timeout_is_cancelled_and_said_so()
    {
        var clock = Stopwatch.StartNew();
        McpException ex = await Assert.ThrowsAsync<McpException>(() => Run("ss", "WAITFOR DELAY '00:00:10'", timeoutSeconds: 1));

        Assert.Contains("ran past its 1 s timeout", ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), clock.Elapsed.ToString());
    }

    [SqlServerFact]
    public async Task A_database_the_connection_doesnt_reach_is_rejected()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() => Run("ss", "SELECT 1", "no_such_database_here"));

        Assert.Contains("reaches no database named 'no_such_database_here'", ex.Message);
    }

    /// <summary>
    /// Connections whose settings list databases, on the test login: <c>ss-two</c> lists the run's database, the
    /// second one in capitals, and one the server lacks; <c>ss-one</c> lists the run's database only;
    /// <c>ss-server-two</c> names no database in its string and lists both; <c>ss-one-wrong</c> is the reader login
    /// with a password the server refuses, so a call that connects fails its login. The reader login has CHECK_POLICY
    /// OFF, so the failed logins lock nothing out.
    /// </summary>
    private ToolRunner RunnerWithLists()
    {
        string main = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString) { InitialCatalog = _db.Database, ApplicationName = _db.ApplicationName }.ConnectionString;
        string server = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString) { ApplicationName = _db.ApplicationName }.ConnectionString;
        string wrong = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString)
        {
            UserID = _db.Reader,
            Password = "Wrong-password-1",
            InitialCatalog = _db.Database,
            ApplicationName = _db.ApplicationName,
        }.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object>
            {
                ["ss-two"] = new { Engine = "sqlserver", ConnectionString = main, Databases = new[] { _db.Database, _db.Other.ToUpperInvariant(), _db.Database + "_absent" } },
                ["ss-one"] = new { Engine = "sqlserver", ConnectionString = main, Databases = new[] { _db.Database } },
                ["ss-server-two"] = new { Engine = "sqlserver", ConnectionString = server, Databases = new[] { _db.Other, _db.Database } },
                ["ss-one-wrong"] = new { Engine = "sqlserver", ConnectionString = wrong, Databases = new[] { _db.Database } },
            },
        });
        return new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new SqlServerEngine()]), new ConnectionGate());
    }

    [SqlServerFact]
    public async Task A_listed_second_database_is_reachable_and_list_databases_shows_only_listed_ones()
    {
        ToolRunner runner = RunnerWithLists();

        string other = await runner.ExecuteQueryAsync("ss-two", "SELECT DB_NAME() AS db", _db.Other, null, null, null, None);
        string two = await runner.ListDatabasesAsync("ss-two", None);
        string one = await runner.ListDatabasesAsync("ss-one", None);
        string serverTwo = await runner.ListDatabasesAsync("ss-server-two", None);
        McpException noDatabase = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("ss-server-two", "SELECT 1", null, null, null, null, None));

        // The list names the second database in capitals: SQL Server compares database names without case.
        Assert.Contains("| " + _db.Other + " |", other);
        Assert.Equal(
            $"Connection 'ss-two' reaches 2 databases of the 3 its settings list. Its own database is {_db.Database}. " +
            $"It can't reach {_db.Database}_absent.\n- {_db.Database}\n- {_db.Other}",
            two);
        Assert.Equal($"Connection 'ss-one' reaches 1 database of the 1 its settings list. Its own database is {_db.Database}.\n- {_db.Database}", one);
        Assert.Equal($"Connection 'ss-server-two' reaches 2 databases of the 2 its settings list.\n- {_db.Database}\n- {_db.Other}", serverTwo);
        Assert.Equal($"connection 'ss-server-two' names no database of its own: pass database, one of: {_db.Other}, {_db.Database}.", noDatabase.Message);
    }

    [SqlServerFact]
    public async Task An_unlisted_database_is_refused_before_connecting()
    {
        ToolRunner runner = RunnerWithLists();

        McpException other = await Assert.ThrowsAsync<McpException>(() => RunOn(runner, "ss-one", "DROP TABLE IF EXISTS dbo.anything", _db.Other));
        McpException master = await Assert.ThrowsAsync<McpException>(() => runner.ListSchemasAsync("ss-one", "master", None));
        McpException refused = await Assert.ThrowsAsync<McpException>(() => RunOn(runner, "ss-one-wrong", "SELECT 1", _db.Other));
        McpException login = await Assert.ThrowsAsync<McpException>(() => RunOn(runner, "ss-one-wrong", "SELECT 1", null));

        Assert.Equal(
            $"Refused, and nothing was sent. Connection 'ss-one' may reach only the databases its settings list, and '{_db.Other}' " +
            $"isn't one of them. It may reach {_db.Database}.",
            other.Message);
        Assert.StartsWith("Refused, and nothing was sent. Connection 'ss-one' may reach only the databases its settings list, and 'master' isn't one of them.", master.Message);

        // A call that connected would have failed its login, as the call to the listed database does.
        Assert.StartsWith("Refused, and nothing was sent. Connection 'ss-one-wrong' may reach only", refused.Message);
        Assert.Contains($"Msg {SqlServerEngine.LoginFailed},", login.Message);
    }

    private static Task<string> RunOn(ToolRunner runner, string connection, string query, string? database) =>
        runner.ExecuteQueryAsync(connection, query, database, null, null, null, None);

    /// <summary>A refused password with another part after it is what an unquoted ';' in the password looks like, and
    /// the error says so. A quoted password, or one that is last, gets no hint. No error holds the password. The reader
    /// login has CHECK_POLICY OFF, so the failed logins lock nothing out.</summary>
    [SqlServerFact]
    public async Task A_refused_password_followed_by_another_part_gets_the_quoting_hint()
    {
        const string wrong = "Vq8Jt3Lx";
        var builder = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString) { UserID = _db.Reader };
        builder.Remove("Password");
        builder.Remove("Initial Catalog");
        string start = builder.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object>
            {
                ["split"] = new { Engine = "sqlserver", ConnectionString = $"{start};Password={wrong};Database={_db.Database}", Description = "a part after the password" },
                ["quoted"] = new { Engine = "sqlserver", ConnectionString = $"{start};Password='{wrong}';Database={_db.Database}", Description = "a quoted password" },
                ["last"] = new { Engine = "sqlserver", ConnectionString = $"{start};Database={_db.Database};Password={wrong}", Description = "the password last" },
            },
        });
        var runner = new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new SqlServerEngine()]), new ConnectionGate());

        McpException split = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("split", "SELECT 1", null, null, null, null, None));
        McpException quoted = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("quoted", "SELECT 1", null, null, null, null, None));
        McpException last = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("last", "SELECT 1", null, null, null, null, None));

        Assert.Contains($"Msg {SqlServerEngine.LoginFailed},", split.Message);
        Assert.EndsWith("\nThe part after the password sets Initial Catalog. If the password holds a ';', quote it, as in Password='a;b'.", split.Message);
        foreach (McpException ex in new[] { quoted, last })
        {
            Assert.Contains($"Msg {SqlServerEngine.LoginFailed},", ex.Message);
            Assert.DoesNotContain("The part after the password", ex.Message);
        }

        foreach (McpException ex in new[] { split, quoted, last })
        {
            Assert.DoesNotContain(wrong, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("8jt3", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The reviewer's texts, on this run's table. Before 1.3.4 a read-only connection ran each of them. The first
    /// committed its DELETE. The others wrote app.items through a #name that is an alias or a common table
    /// expression, which the rollback undid after the table's triggers had fired.
    /// </summary>
    [SqlServerFact]
    public async Task The_review_texts_are_refused_on_a_read_only_connection_and_every_row_stays()
    {
        string[] texts =
        [
            "SELECT 1 --\r COMMIT DELETE FROM app.items WHERE id = 1",
            "SELECT 1; UPDATE #a SET name = N'x' FROM app.items AS #a WHERE #a.id = 3; SELECT name FROM app.items",
            "SELECT 1; DELETE #a FROM app.items AS #a WHERE #a.id = 3; SELECT id FROM app.items",
            "SELECT 1; DELETE FROM #a FROM app.items #a WHERE #a.id = 2",
            "WITH #c AS (SELECT * FROM app.items) DELETE FROM #c WHERE id = 1",
            "WITH [#c] AS (SELECT * FROM app.items) UPDATE #c SET name = N'x' WHERE id = 2",
            "WITH #C AS (SELECT * FROM app.items) INSERT INTO #c (id, name) VALUES (9, N'nine')",
        ];
        object? names = await _db.ScalarAsync("SELECT STRING_AGG(name, N',') WITHIN GROUP (ORDER BY id) FROM app.items");

        foreach (string text in texts)
        {
            McpException ex = await Assert.ThrowsAsync<McpException>(() => Run("ss-ro", text));
            McpException analyze = await Assert.ThrowsAsync<McpException>(() => _db.Runner.ExplainQueryAsync("ss-ro", text, null, true, None));

            Assert.StartsWith("Refused, and nothing was sent", ex.Message);
            Assert.Contains("Nothing was sent", analyze.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(3, await ItemCountAsync());
            Assert.Equal(names, await _db.ScalarAsync("SELECT STRING_AGG(name, N',') WITHIN GROUP (ORDER BY id) FROM app.items"));
        }
    }

    [SqlServerFact]
    public async Task SET_PARSEONLY_after_a_lone_CR_is_refused_and_creates_nothing()
    {
        const string batch = "SELECT 1 --\r SET PARSEONLY ON; CREATE TABLE app.parsed_cr (i int); SET PARSEONLY OFF;";

        McpException writable = await Assert.ThrowsAsync<McpException>(() => Run("ss", batch));
        McpException readOnly = await Assert.ThrowsAsync<McpException>(() => Run("ss-ro", batch));

        Assert.Contains("SET PARSEONLY is refused on every connection", writable.Message);
        Assert.Contains("SET PARSEONLY is refused on every connection", readOnly.Message);
        Assert.Null(await _db.ScalarAsync("SELECT OBJECT_ID(N'app.parsed_cr')"));
    }

    /// <summary>
    /// The guard behind the read check. A batch that commits, sent straight to the engine as if the check had missed
    /// its COMMIT, fails with a reply that says what the batch did may have been committed. It was: the row it
    /// inserted is there afterwards. The reply before 1.3.4 said nothing the batch did stayed.
    /// </summary>
    [SqlServerFact]
    public async Task A_batch_that_ends_dbmcps_transaction_is_said_to_have_maybe_committed()
    {
        await using (SqlConnection admin = await _db.OpenAdminAsync())
        {
            await SqlServerFixture.ExecuteAsync(admin, "CREATE TABLE app.commit_probe (i int)");
        }

        try
        {
            var engine = new SqlServerEngine();
            var limits = new LimitSettings();
            var formatter = new ResultFormatter(limits);
            var options = new ExecuteOptions(10, 100, 30);
            string connection = engine.BuildConnectionString(SqlServerFixture.ConnectionString!, _db.Database, readOnly: true, limits);

            McpException execute;
            await using (DbConnection open = engine.CreateConnection(connection))
            {
                await open.OpenAsync();
                execute = await Assert.ThrowsAsync<McpException>(() =>
                    engine.ExecuteAsync(open, "INSERT app.commit_probe VALUES (1); COMMIT", readOnly: true, options, formatter, None));
            }

            McpException profile;
            await using (DbConnection open = engine.CreateConnection(connection))
            {
                await open.OpenAsync();
                profile = await Assert.ThrowsAsync<McpException>(() =>
                    engine.ExplainAsync(open, "INSERT app.commit_probe VALUES (2) COMMIT", analyze: true, readOnly: false, options, formatter, None));
            }

            Assert.Equal(SqlServerEngine.TransactionEnded, execute.Message);
            Assert.Equal(SqlServerEngine.TransactionEnded, profile.Message);
            Assert.Equal(2, Convert.ToInt32(await _db.ScalarAsync("SELECT count(*) FROM app.commit_probe")));
        }
        finally
        {
            await using SqlConnection admin = await _db.OpenAdminAsync();
            await SqlServerFixture.ExecuteAsync(admin, "DROP TABLE IF EXISTS app.commit_probe");
        }
    }

    [SqlServerFact]
    public async Task A_read_only_batch_still_writes_its_own_temp_tables()
    {
        string text = await Run("ss-ro", """
            SET NOCOUNT ON;
            CREATE TABLE #t (id int, name nvarchar(50));
            INSERT #t SELECT id, name FROM app.items;
            UPDATE #t SET name = UPPER(name) WHERE id IN (SELECT id FROM app.items WHERE id > 1);
            DELETE FROM #t WHERE id = 1;
            WITH x AS (SELECT id FROM #t) SELECT count(*) AS n FROM x;
            """);

        Assert.Contains("| 2 |", text);
    }

    [SqlServerFact]
    public async Task No_session_is_left_behind()
    {
        await Run("ss", "SELECT 1");
        await _db.Runner.ListSchemasAsync("ss-ro", null, None);
        await _db.Runner.ListDatabasesAsync("ss-server", None);

        int sessions = -1;
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(5); await Task.Delay(100))
        {
            sessions = await _db.OpenSessionsAsync();
            if (sessions == 0)
            {
                break;
            }
        }

        Assert.Equal(0, sessions);
    }
}

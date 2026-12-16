using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Npgsql;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>Every tool against a real Postgres (the docker-compose container), and the rules that need one to prove.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresToolTests
{
    private readonly PostgresFixture _db;

    public PostgresToolTests(PostgresFixture db)
    {
        _db = db;
    }

    private string S => _db.Schema;

    private static CancellationToken None => CancellationToken.None;

    /// <summary>
    /// Issue 25's sequence on Postgres: a call that waits its turn runs out of budget while its statement runs. The
    /// first call takes about 3.5 s of the second one's 6 s budget, and the second one's statement would run 10 s, so
    /// the budget ends before its 5 s command timeout can.
    /// </summary>
    [PostgresFact]
    public async Task A_budget_that_runs_out_while_the_statement_runs_says_so()
    {
        string main = new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString) { ApplicationName = _db.ApplicationName }.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object> { ["pg-budget"] = new { Engine = "postgres", ConnectionString = main } },
            ["Limits"] = new { CommandTimeoutSeconds = 5, ToolCallTimeoutSeconds = 6 },
        });
        var runner = new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new PostgresEngine()]), new ConnectionGate());

        Task<string> first = runner.ExecuteQueryAsync("pg-budget", "SELECT 1 AS first_call FROM pg_sleep(3.5)", null, null, null, null, None);
        await Task.Delay(300);
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("pg-budget", "SELECT 2 AS second_call FROM pg_sleep(10)", null, null, null, null, None));

        Assert.Contains("first_call", await first);
        Assert.Equal(
            "the call ran past its 6 s budget and was cancelled; a transaction it held was rolled back. " +
            "Pass timeoutSeconds, up to 600, for a longer statement.",
            ex.Message);
    }

    /// <summary>
    /// Issue 31's repro: MaxOutputChars 2,000, a 3,000-character value and a maxCellLength of 40,000. No row showed,
    /// and the advice was a maxCellLength "up to 2000", which can never fit. maxCellLength now stops where a value
    /// fits, so that row shows; a row of three such values gets a maxCellLength that fits.
    /// </summary>
    [PostgresFact]
    public async Task A_row_wider_than_the_reply_gets_a_maxCellLength_that_fits()
    {
        string main = new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString) { ApplicationName = _db.ApplicationName }.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object> { ["pg-small"] = new { Engine = "postgres", ConnectionString = main } },
            ["Limits"] = new { MaxOutputChars = 2000 },
        });
        var runner = new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new PostgresEngine()]), new ConnectionGate());

        const string Three = "SELECT repeat('a', 3000) AS a, repeat('b', 3000) AS b, repeat('c', 3000) AS c";
        string one = await runner.ExecuteQueryAsync("pg-small", "SELECT repeat('y', 3000) AS y", null, null, 40000, null, None);
        string wide = await runner.ExecuteQueryAsync("pg-small", Three, null, null, 40000, null, None);
        string advice = wide.Split('\n').Single(l => l.StartsWith("Output stopped", StringComparison.Ordinal));
        int fit = int.Parse(advice.Split("Pass maxCellLength ")[1].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        string fits = await runner.ExecuteQueryAsync("pg-small", Three, null, null, fit, null, None);

        Assert.DoesNotContain("up to 2000", one + wide);
        Assert.Contains("| " + new string('y', 1300) + "… |", one);
        Assert.Contains("the longest a value can be in a reply of 2,000 characters", one);
        Assert.Contains("its first row is wider than the room left in the reply", advice);
        Assert.Contains($"| {new string('a', fit)}… | {new string('b', fit)}… | {new string('c', fit)}… |", fits);
        Assert.True(one.Length <= 2000 && wide.Length <= 2000 && fits.Length <= 2000);
    }

    [PostgresFact]
    public void List_connections_shows_the_three()
    {
        string text = _db.Runner.ListConnections();

        Assert.Contains("| pg | postgres |", text);
        Assert.Contains("| pg-ro | postgres |", text);
        Assert.Contains("| yes | test database, read-only | ok |", text);
        Assert.DoesNotContain("Password", text, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task List_databases_includes_the_test_database()
    {
        string text = await _db.Runner.ListDatabasesAsync("pg", None);

        Assert.Contains("- " + _db.Database, text);
    }

    [PostgresFact]
    public async Task Execute_query_returns_a_table()
    {
        string text = await _db.Runner.ExecuteQueryAsync("pg", $"SELECT id, name FROM {S}.items ORDER BY id", null, null, null, null, None);

        Assert.Contains("Result set 1: 3 rows", text);
        Assert.Contains("| id | name |", text);
        Assert.Contains("| 1 | one |", text);
    }

    [PostgresFact]
    public async Task Several_statements_give_several_result_sets()
    {
        string text = await _db.Runner.ExecuteQueryAsync("pg", "SELECT 1 AS a; SELECT 2 AS b", null, null, null, null, None);

        Assert.Contains("Result set 1: 1 row", text);
        Assert.Contains("Result set 2: 1 row", text);
        Assert.Contains("| b |", text);
    }

    [PostgresFact]
    public async Task A_database_error_keeps_its_sqlstate()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExecuteQueryAsync("pg", $"SELECT * FROM {S}.nothing_here", null, null, null, null, None));

        Assert.Contains("(SQLSTATE 42P01)", ex.Message);
    }

    [PostgresFact]
    public async Task Notices_are_shown()
    {
        string text = await _db.Runner.ExecuteQueryAsync("pg", "DO $$BEGIN RAISE NOTICE 'hello from dbmcp'; END$$", null, null, null, null, None);

        Assert.Contains("NOTICE: hello from dbmcp", text);
    }

    [PostgresFact]
    public async Task List_schemas_and_objects()
    {
        string schemas = await _db.Runner.ListSchemasAsync("pg", null, None);
        string objects = await _db.Runner.ListObjectsAsync("pg", null, S, null, null, None);
        string views = await _db.Runner.ListObjectsAsync("pg", null, S, "view", null, None);
        string like = await _db.Runner.ListObjectsAsync("pg", null, null, null, "ITEM\\_C%", None);

        Assert.Contains("| " + S + " |", schemas);
        Assert.DoesNotContain("| pg_catalog |", schemas);
        Assert.Contains($"| {S} | items | table |", objects);
        Assert.Contains($"| {S} | item_names | view |", objects);
        Assert.Contains($"| {S} | item_count | function |", objects);
        Assert.Contains($"| {S} | item_seq | sequence |", objects);
        Assert.Contains("1 object in", views);
        Assert.Contains($"| {S} | item_count | function |", like);
        Assert.DoesNotContain("| items |", like);
    }

    [PostgresFact]
    public async Task Describe_a_table()
    {
        string text = await _db.Runner.DescribeObjectAsync("pg", $"{S}.items", null, None);

        Assert.Contains($"## {S}.items (table)", text);
        Assert.Contains("Comment: items for the dbmcp tests", text);
        Assert.Contains("| id | integer | not null |", text);
        Assert.Contains("| update_date | date | null | CURRENT_DATE |", text);
        Assert.Contains("PRIMARY KEY (id)", text);
        Assert.Contains("CREATE INDEX items_name ON", text);
    }

    [PostgresFact]
    public async Task Describe_a_view_a_function_and_a_sequence()
    {
        string view = await _db.Runner.DescribeObjectAsync("pg", $"{S}.item_names", null, None);
        string function = await _db.Runner.DescribeObjectAsync("pg", $"{S}.ITEM_COUNT", null, None);
        string sequence = await _db.Runner.DescribeObjectAsync("pg", $"{S}.item_seq", null, None);

        Assert.Contains("### Definition", view);
        Assert.Contains("SELECT id,", view);
        Assert.Contains("Returns: bigint", function);
        Assert.Contains("Language: sql", function);
        Assert.Contains("count(*)", function);
        Assert.Contains("| bigint | 1 | 1 |", sequence);
    }

    [PostgresFact]
    public async Task Describe_something_that_isnt_there()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.DescribeObjectAsync("pg", $"{S}.x'; DROP TABLE y; --", null, None));

        Assert.Contains("no table, view, sequence, procedure or function named", ex.Message);
    }

    [PostgresFact]
    public async Task Explain_plans_without_running()
    {
        string text = await _db.Runner.ExplainQueryAsync("pg", $"SELECT * FROM {S}.items WHERE id = 1", null, null, None);

        Assert.Contains("Plan from EXPLAIN: the statement did not run.", text);
        Assert.Contains("Scan", text);
    }

    [PostgresFact]
    public async Task Explain_refuses_two_statements_and_runs_neither()
    {
        await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExplainQueryAsync("pg", $"SELECT 1; DELETE FROM {S}.items", null, null, None));

        Assert.Equal(3L, await _db.ScalarAsync($"SELECT count(*) FROM {S}.items"));
    }

    [PostgresFact]
    public async Task Explain_analyze_of_an_insert_leaves_no_row()
    {
        string text = await _db.Runner.ExplainQueryAsync("pg", $"INSERT INTO {S}.items (id, name) VALUES (99, 'ghost')", null, true, None);

        Assert.Contains("rolled back", text);
        Assert.Contains("Insert on items", text);
        Assert.Equal(0L, await _db.ScalarAsync($"SELECT count(*) FROM {S}.items WHERE id = 99"));
    }

    [PostgresFact]
    public async Task A_read_only_connection_refuses_create_table_before_sending_it()
    {
        McpException create = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExecuteQueryAsync("pg-ro", $"CREATE TABLE {S}.nope (i int)", null, null, null, null, None));
        McpException commit = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExecuteQueryAsync("pg-ro", $"COMMIT; CREATE TABLE {S}.nope2 (i int)", null, null, null, null, None));

        Assert.StartsWith("Refused, and nothing was sent", create.Message);
        Assert.StartsWith("Refused, and nothing was sent", commit.Message);
        Assert.Equal(0L, await _db.ScalarAsync($"SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{S}' AND c.relname IN ('nope', 'nope2')"));
    }

    [PostgresFact]
    public async Task A_read_only_connection_runs_reads_in_a_read_only_transaction()
    {
        string read = await _db.Runner.ExecuteQueryAsync("pg-ro", $"SELECT count(*) AS n FROM {S}.items", null, null, null, null, None);

        // nextval passes the read check (it is a SELECT) but writes: the read-only transaction stops it.
        McpException write = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExecuteQueryAsync("pg-ro", $"SELECT nextval('{S}.item_seq')", null, null, null, null, None));

        Assert.Contains("| 3 |", read);
        Assert.Contains("read-only transaction", write.Message);
        Assert.Contains("25006", write.Message);
    }

    [PostgresFact]
    public async Task Elsewhere_the_login_decides_what_can_be_written()
    {
        string updated = await _db.Runner.ExecuteQueryAsync("pg", $"UPDATE {S}.items SET name = 'three' WHERE id = 3", null, null, null, null, None);
        McpException denied = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExecuteQueryAsync("pg-reader", $"UPDATE {S}.items SET name = 'x' WHERE id = 3", null, null, null, null, None));
        string read = await _db.Runner.ExecuteQueryAsync("pg-reader", $"SELECT name FROM {S}.items WHERE id = 3", null, null, null, null, None);

        Assert.Contains("Rows affected: 1.", updated);
        Assert.Contains("42501", denied.Message);
        Assert.Contains("| three |", read);
    }

    [PostgresFact]
    public async Task A_transaction_a_call_leaves_open_is_rolled_back()
    {
        await _db.Runner.ExecuteQueryAsync("pg", $"BEGIN; UPDATE {S}.items SET name = 'held' WHERE id = 2", null, null, null, null, None);

        Assert.Equal("two", await _db.ScalarAsync($"SELECT name FROM {S}.items WHERE id = 2"));
    }

    [PostgresFact]
    public async Task A_statement_past_its_timeout_is_cancelled_and_said_so()
    {
        var clock = Stopwatch.StartNew();
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExecuteQueryAsync("pg", "SELECT pg_sleep(10)", null, null, null, 1, None));

        Assert.Contains("ran past its 1 s timeout", ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), clock.Elapsed.ToString());
    }

    [PostgresFact]
    public async Task A_database_the_connection_doesnt_reach_is_rejected()
    {
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            _db.Runner.ExecuteQueryAsync("pg", "SELECT 1", "no_such_database_here", null, null, null, None));
        string own = await _db.Runner.ExecuteQueryAsync("pg", "SELECT current_database() AS db", _db.Database, null, null, null, None);

        Assert.Contains("reaches no database named 'no_such_database_here'", ex.Message);
        Assert.Contains("| " + _db.Database + " |", own);
    }

    /// <summary>
    /// Connections whose settings list databases, on the test role. The role may also connect to <c>postgres</c>, the
    /// server's own database, which stands in for another environment on the same server and login. <c>pg-two</c>
    /// lists the test database, postgres and one the server lacks; <c>pg-one</c> lists the test database only;
    /// <c>pg-one-wrong</c> is the reader role with a password the server refuses, so a call that connects fails its
    /// login. It lists <c>Postgres</c>, which on Postgres is another name than postgres.
    /// </summary>
    private ToolRunner RunnerWithLists()
    {
        string main = new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString) { ApplicationName = _db.ApplicationName }.ConnectionString;
        string wrong = new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString)
        {
            Username = _db.Reader,
            Password = "Wrong-password-1",
            ApplicationName = _db.ApplicationName,
        }.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object>
            {
                ["pg-two"] = new { Engine = "postgres", ConnectionString = main, Databases = new[] { _db.Database, "postgres", S + "_absent" } },
                ["pg-one"] = new { Engine = "postgres", ConnectionString = main, Databases = new[] { _db.Database } },
                ["pg-one-wrong"] = new { Engine = "postgres", ConnectionString = wrong, Databases = new[] { _db.Database, "Postgres" } },
            },
        });
        return new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new PostgresEngine()]), new ConnectionGate());
    }

    [PostgresFact]
    public async Task A_listed_second_database_is_reachable_and_list_databases_shows_only_listed_ones()
    {
        ToolRunner runner = RunnerWithLists();

        string other = await runner.ExecuteQueryAsync("pg-two", "SELECT current_database() AS db", "postgres", null, null, null, None);
        string two = await runner.ListDatabasesAsync("pg-two", None);
        string one = await runner.ListDatabasesAsync("pg-one", None);

        Assert.Contains("| postgres |", other);
        Assert.Equal(
            $"Connection 'pg-two' reaches 2 databases of the 3 its settings list. Its own database is {_db.Database}. " +
            $"It can't reach {S}_absent.\n- {_db.Database}\n- postgres",
            two);
        Assert.Equal($"Connection 'pg-one' reaches 1 database of the 1 its settings list. Its own database is {_db.Database}.\n- {_db.Database}", one);
    }

    [PostgresFact]
    public async Task An_unlisted_database_is_refused_before_connecting()
    {
        ToolRunner runner = RunnerWithLists();

        McpException write = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("pg-one", $"CREATE TABLE {S}_nope (i int)", "postgres", null, null, null, None));
        McpException schemas = await Assert.ThrowsAsync<McpException>(() => runner.ListSchemasAsync("pg-one", "postgres", None));
        McpException refused = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("pg-one-wrong", "SELECT 1", "postgres", null, null, null, None));
        McpException login = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("pg-one-wrong", "SELECT 1", null, null, null, null, None));

        Assert.Equal(
            "Refused, and nothing was sent. Connection 'pg-one' may reach only the databases its settings list, and 'postgres' " +
            $"isn't one of them. It may reach {_db.Database}.",
            write.Message);
        Assert.Equal(write.Message, schemas.Message);

        // A call that connected would have failed its login, as the call to the listed database does. Postgres compares
        // database names exactly, so the listed Postgres isn't postgres.
        Assert.Equal(
            "Refused, and nothing was sent. Connection 'pg-one-wrong' may reach only the databases its settings list, and " +
            $"'postgres' isn't one of them. It may reach {_db.Database} and Postgres.",
            refused.Message);
        Assert.Contains("28P01", login.Message);
    }

    /// <summary>A refused password with another part after it is what an unquoted ';' in the password looks like, and
    /// the error says so. A quoted password, or one that is last, gets no hint. No error holds the password.</summary>
    [PostgresFact]
    public async Task A_refused_password_followed_by_another_part_gets_the_quoting_hint()
    {
        const string wrong = "Vq8Jt3Lx";
        var builder = new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString) { Username = _db.Reader };
        builder.Remove("Password");
        builder.Remove("Database");
        string start = builder.ConnectionString;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object>
            {
                ["split"] = new { Engine = "postgres", ConnectionString = $"{start};Password={wrong};Database={_db.Database}", Description = "a part after the password" },
                ["quoted"] = new { Engine = "postgres", ConnectionString = $"{start};Password='{wrong}';Database={_db.Database}", Description = "a quoted password" },
                ["last"] = new { Engine = "postgres", ConnectionString = $"{start};Database={_db.Database};Password={wrong}", Description = "the password last" },
            },
        });
        var runner = new ToolRunner(new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new PostgresEngine()]), new ConnectionGate());

        McpException split = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("split", "SELECT 1", null, null, null, null, None));
        McpException quoted = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("quoted", "SELECT 1", null, null, null, null, None));
        McpException last = await Assert.ThrowsAsync<McpException>(() => runner.ExecuteQueryAsync("last", "SELECT 1", null, null, null, null, None));

        Assert.EndsWith("(SQLSTATE 28P01)\nThe part after the password sets Database. If the password holds a ';', quote it, as in Password='a;b'.", split.Message);
        Assert.EndsWith("(SQLSTATE 28P01)", quoted.Message);
        Assert.EndsWith("(SQLSTATE 28P01)", last.Message);
        foreach (McpException ex in new[] { split, quoted, last })
        {
            Assert.DoesNotContain(wrong, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("8jt3", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The reviewer's texts, on this run's table. Before 1.3.4 a read-only connection ran each to the end, and
    /// the DELETE after the COMMIT stayed.</summary>
    private string[] ReviewTexts() =>
    [
        // A lone CR ends a -- comment.
        $"SELECT 1 --\r; COMMIT; BEGIN READ WRITE; DELETE FROM {S}.items WHERE id = 1; COMMIT",
        // E'…' continued on the next line keeps its backslash escapes.
        $"SELECT E'a'\n'\\''; COMMIT; BEGIN READ WRITE; DELETE FROM {S}.items WHERE id = 2; COMMIT; --'",
        // @ is an operator character, so $$ and E' start a quote after <@.
        $"SELECT '{{a}}'::text[] <@$${{'}}$$ ; COMMIT; BEGIN READ WRITE; DELETE FROM {S}.items WHERE id = 3; COMMIT; --'",
        $"SELECT '{{a}}'::text[] <@E'{{\\'}}'; COMMIT; BEGIN READ WRITE; DELETE FROM {S}.items WHERE id = 3; COMMIT; --'",
    ];

    [PostgresFact]
    public async Task The_review_texts_are_refused_on_a_read_only_connection_and_every_row_stays()
    {
        foreach (string text in ReviewTexts())
        {
            McpException execute = await Assert.ThrowsAsync<McpException>(() =>
                _db.Runner.ExecuteQueryAsync("pg-ro", text, null, null, null, null, None));
            McpException explain = await Assert.ThrowsAsync<McpException>(() =>
                _db.Runner.ExplainQueryAsync("pg-ro", text, null, null, None));

            Assert.StartsWith("Refused, and nothing was sent", execute.Message);
            Assert.Contains("holds more than one statement", execute.Message);
            Assert.Contains("takes one statement", explain.Message);
            Assert.Equal(3L, await _db.ScalarAsync($"SELECT count(*) FROM {S}.items"));
        }
    }

    /// <summary>
    /// The guard behind the read check: text sent as one statement goes in one Parse message, and the server refuses
    /// one that holds more. These texts skip the check and go straight to the engine, the reviewer's among them, as if
    /// dbmcp's lexer had read them wrong. explain_query with analyze, on a connection that may write, is the hardest
    /// case: the old code ran every statement there, and the COMMIT kept the DELETE.
    /// </summary>
    [PostgresFact]
    public async Task Text_the_server_reads_as_two_statements_is_refused_by_the_server()
    {
        var engine = new PostgresEngine();
        var limits = new LimitSettings();
        var formatter = new ResultFormatter(limits);
        var options = new ExecuteOptions(10, 100, 30);
        string[] texts =
        [
            $"SELECT 1; DELETE FROM {S}.items WHERE id = 1",
            $"SELECT 1 -- note\r; COMMIT; DELETE FROM {S}.items WHERE id = 1; COMMIT",
            .. ReviewTexts(),
        ];

        foreach (string text in texts)
        {
            await using (DbConnection readOnly = engine.CreateConnection(engine.BuildConnectionString(PostgresFixture.ConnectionString!, null, readOnly: true, limits)))
            {
                await readOnly.OpenAsync();
                McpException execute = await Assert.ThrowsAsync<McpException>(() => engine.ExecuteAsync(readOnly, text, readOnly: true, options, formatter, None));
                Assert.Equal(PostgresEngine.MoreThanOneStatement, execute.Message);
            }

            await using (DbConnection writable = engine.CreateConnection(engine.BuildConnectionString(PostgresFixture.ConnectionString!, null, readOnly: false, limits)))
            {
                await writable.OpenAsync();
                McpException explain = await Assert.ThrowsAsync<McpException>(() => engine.ExplainAsync(writable, text, analyze: true, readOnly: false, options, formatter, None));
                Assert.Equal(PostgresEngine.MoreThanOneStatement, explain.Message);
            }

            Assert.Equal(3L, await _db.ScalarAsync($"SELECT count(*) FROM {S}.items"));
        }
    }

    /// <summary>What the read check calls one read reaches the server as that one statement and nothing more:
    /// current_query() returns the text of the statement the server is running.</summary>
    [PostgresFact]
    public async Task A_read_reaches_the_server_as_the_one_statement_the_check_read()
    {
        string text = await _db.Runner.ExecuteQueryAsync("pg-ro", "SELECT current_query() AS q; -- a note after it\n", null, null, null, null, None);
        string single = await _db.Runner.ExecuteQueryAsync("pg-ro", "SELECT current_query() AS q -- its own note", null, null, null, null, None);

        Assert.Contains("| SELECT current_query() AS q |", text);
        Assert.DoesNotContain("a note after it", text);
        Assert.Contains("| SELECT current_query() AS q -- its own note |", single);
    }

    [PostgresFact]
    public async Task A_read_only_connection_still_runs_reads_that_use_the_lexing_edges()
    {
        string text = await _db.Runner.ExecuteQueryAsync(
            "pg-ro",
            "SELECT E'a'\n'\\'b' AS e, $·$x;y$·$ AS d, '{a}'::text[] <@ $${a}$$ AS c, 1 AS n -- note\r",
            null, null, null, null, None);

        Assert.True(text.Contains("| a'b | x;y | true | 1 |", StringComparison.OrdinalIgnoreCase), text);
    }

    [PostgresFact]
    public async Task No_session_is_left_behind()
    {
        await _db.Runner.ExecuteQueryAsync("pg", "SELECT 1", null, null, null, null, None);
        await _db.Runner.ListSchemasAsync("pg-ro", null, None);

        // The backend exits a moment after the client closes.
        long sessions = -1;
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(5); await Task.Delay(100))
        {
            sessions = (long)(await _db.ScalarAsync($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{_db.ApplicationName}'"))!;
            if (sessions == 0)
            {
                break;
            }
        }

        Assert.Equal(0L, sessions);
    }
}

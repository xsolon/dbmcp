using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Npgsql;
using NpgsqlTypes;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Sql;

namespace Xsolon.DbMcp.Connections;

/// <summary>PostgreSQL through Npgsql.</summary>
internal sealed class PostgresEngine : IDbEngine
{
    /// <summary>too_many_connections, raised for a role at its CONNECTION LIMIT. Usually another call is in flight.</summary>
    internal const string TooManyConnections = "53300";

    /// <summary>cannot_connect_now: the server is starting, or the database is being restored.</summary>
    internal const string CannotConnectNow = "57P03";

    /// <summary>invalid_password: the server refused the login's password.</summary>
    internal const string InvalidPassword = "28P01";

    /// <summary>Added to a read-only connection's startup options: a second guard after the read-only transaction.</summary>
    internal const string ReadOnlyStartupOption = "-c default_transaction_read_only=on";

    private const string NotSystemSchema =
        @"{0} NOT IN ('information_schema', 'pg_catalog', 'pg_toast') AND {0} NOT LIKE 'pg\_temp\_%' AND {0} NOT LIKE 'pg\_toast\_temp\_%'";

    /// <summary>Npgsql 11 removed multiplexing, and refuses either of its keywords whatever the value.</summary>
    internal static readonly IReadOnlyList<RemovedKeyword> RemovedKeywords =
    [
        new("Multiplexing", "Npgsql 11"),
        new("Write Coalescing Buffer Threshold Bytes", "Npgsql 11"),
    ];

    internal static readonly ConnectionStringDiagnosis Diagnosis = new(
        "Postgres",
        "Host=...;Port=5432;Database=...;Username=...;Password=...",
        () => new NpgsqlConnectionStringBuilder(),
        Keywords(),
        RemovedKeywords);

    /// <summary>
    /// What the login can do, for dbmcp check: one row of fixed catalog reads, in the session's database. A role it can
    /// SET ROLE to counts with its attributes. Table rights count through the roles it inherits; the table scan stops
    /// at the first table it can write.
    /// </summary>
    internal static readonly SqlQuery CheckLoginQuery = new(
        "SELECT split_part(current_setting('server_version'), ' ', 1) AS version, current_user::text AS login, " +
        "current_database()::text AS database, " +
        "(SELECT s.ssl FROM pg_stat_ssl s WHERE s.pid = pg_backend_pid()) AS tls, " +
        "r.rolsuper, r.rolcreaterole, r.rolcreatedb, r.rolbypassrls, " +
        "ARRAY(SELECT g.rolname::text FROM pg_roles g WHERE g.oid <> r.oid " +
        "      AND (g.rolsuper OR g.rolcreaterole OR g.rolcreatedb OR g.rolbypassrls) " +
        "      AND pg_has_role(r.oid, g.oid, 'MEMBER') ORDER BY 1) AS can_become, " +
        "EXISTS (SELECT 1 FROM pg_roles w WHERE w.rolname = 'pg_write_all_data' AND pg_has_role(r.oid, w.oid, 'MEMBER')) AS writes_all_data, " +
        "pg_has_role(r.oid, d.datdba, 'MEMBER') AS owns_database, " +
        "has_database_privilege(d.oid, 'CREATE') AS creates_schemas, " +
        "ARRAY(SELECT n.nspname::text FROM pg_namespace n WHERE " + string.Format(System.Globalization.CultureInfo.InvariantCulture, NotSystemSchema, "n.nspname") + " " +
        "      AND has_schema_privilege(n.oid, 'CREATE') ORDER BY 1) AS creates_in, " +
        "(SELECT quote_ident(n.nspname) || '.' || quote_ident(c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
        "  WHERE c.relkind IN ('r', 'p', 'v', 'f') AND " + string.Format(System.Globalization.CultureInfo.InvariantCulture, NotSystemSchema, "n.nspname") + " " +
        "    AND (has_table_privilege(c.oid, 'DELETE, TRUNCATE') OR has_any_column_privilege(c.oid, 'INSERT, UPDATE')) " +
        "  LIMIT 1) AS writes_table " +
        "FROM pg_roles r, pg_database d WHERE r.rolname = current_user AND d.datname = current_database()",
        []);

    internal static readonly SqlQuery ListDatabasesQuery = new(
        "SELECT datname FROM pg_database " +
        "WHERE datallowconn AND NOT datistemplate AND has_database_privilege(datname, 'CONNECT') " +
        "ORDER BY 1",
        []);

    public string Engine => "postgres";

    public SqlDialect Dialect => SqlDialect.Postgres;

    public StringComparer DatabaseNameComparer => StringComparer.Ordinal;

    public ConnectionTarget Describe(string configured)
    {
        var builder = new NpgsqlConnectionStringBuilder(configured);
        string hosts = string.IsNullOrWhiteSpace(builder.Host) ? "localhost" : builder.Host.Trim();
        string server = hosts.Contains(',') || hosts.Contains(':') ? hosts : $"{hosts}:{builder.Port}";
        return new ConnectionTarget(
            server,
            string.IsNullOrWhiteSpace(builder.Username) ? null : builder.Username,
            string.IsNullOrWhiteSpace(builder.Database) ? null : builder.Database);
    }

    public string ExplainParseFailure(string configured) => Diagnosis.Explain(configured);

    public string? ExplainRepeatedKeyword(string configured) => Diagnosis.Repeat(configured);

    public string? ExplainRefusal(string configured, bool readOnly, LimitSettings limits) =>
        Diagnosis.Refusal(configured, () => CreateConnection(BuildConnectionString(configured, null, readOnly, limits)));

    public string? ExplainLoginFailure(Exception exception, string configured) =>
        exception is PostgresException { SqlState: InvalidPassword } ? Diagnosis.LoginHint(configured) : null;

    /// <summary>The keywords Npgsql takes, as it spells them: the display name of each connection-string property
    /// that isn't obsolete.</summary>
    private static List<string> Keywords()
    {
        var builder = new NpgsqlConnectionStringBuilder();
        return typeof(NpgsqlConnectionStringBuilder).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<ObsoleteAttribute>() is null)
            .Select(p => p.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName)
            .OfType<string>()
            .Where(builder.ContainsKey)
            .ToList();
    }

    public string BuildConnectionString(string configured, string? database, bool readOnly, LimitSettings limits)
    {
        var builder = new NpgsqlConnectionStringBuilder(configured);
        if (!string.IsNullOrWhiteSpace(database))
        {
            builder.Database = database;
        }

        // The server's policy wins over whatever the string says.
        builder.Pooling = false;
        builder.Timeout = limits.ConnectTimeoutSeconds;
        builder.CommandTimeout = limits.CommandTimeoutSeconds;
        builder.IncludeErrorDetail = true;
        if (string.IsNullOrWhiteSpace(builder.ApplicationName))
        {
            builder.ApplicationName = "dbmcp";
        }

        if (readOnly)
        {
            builder.Options = string.IsNullOrWhiteSpace(builder.Options)
                ? ReadOnlyStartupOption
                : builder.Options + " " + ReadOnlyStartupOption;
        }

        return builder.ConnectionString;
    }

    public string LimitConnectTimeout(string connectionString, int seconds)
    {
        // Timeout=0 waits forever.
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.Timeout == 0 || builder.Timeout > seconds)
        {
            builder.Timeout = seconds;
        }

        return builder.ConnectionString;
    }

    /// <summary>A string that names no database still needs one to read pg_database through.</summary>
    public string? DatabaseForListing(string configured) => Describe(configured).Database ?? "postgres";

    /// <summary>
    /// The login on a server: its hosts and user name, not the connection and database. A role's CONNECTION LIMIT
    /// counts every database together, so a per-database gate would let one session hold a dev and a test
    /// connection at once.
    /// </summary>
    public string GateKey(string connection, string configured, string? database)
    {
        var builder = new NpgsqlConnectionStringBuilder(configured);
        string hosts = (builder.Host ?? "").Trim().ToLowerInvariant();
        string user = string.IsNullOrWhiteSpace(builder.Username) ? Environment.UserName : builder.Username;
        return $"postgres|{hosts}|{builder.Port}|{user}";
    }

    public bool IsTransientConnectFailure(Exception exception) => exception switch
    {
        PostgresException postgres => postgres.SqlState is TooManyConnections or CannotConnectNow,
        NpgsqlException { InnerException: SocketException or IOException } => true,
        SocketException or IOException => true,
        _ => false,
    };

    /// <summary>Npgsql cancels a statement that runs past CommandTimeout and throws with a TimeoutException inside.</summary>
    public bool IsCommandTimeout(Exception exception) => exception is NpgsqlException { InnerException: TimeoutException };

    public string DescribeFailure(Exception exception)
    {
        switch (exception)
        {
            case PostgresException postgres:
                var text = new StringBuilder();
                text.Append(postgres.Severity).Append(": ").Append(postgres.MessageText)
                    .Append(" (SQLSTATE ").Append(postgres.SqlState).Append(')');
                if (!string.IsNullOrWhiteSpace(postgres.Detail))
                {
                    text.Append("\nDetail: ").Append(postgres.Detail);
                }

                if (!string.IsNullOrWhiteSpace(postgres.Hint))
                {
                    text.Append("\nHint: ").Append(postgres.Hint);
                }

                if (postgres.Position > 0)
                {
                    text.Append("\nPosition: ").Append(postgres.Position);
                }

                if (!string.IsNullOrWhiteSpace(postgres.Where))
                {
                    text.Append("\nWhere: ").Append(postgres.Where);
                }

                return text.ToString();
            case NpgsqlException { InnerException: { } inner } npgsql:
                return $"{npgsql.Message} ({inner.Message})";
            default:
                return exception.Message;
        }
    }

    public string? ExplainConnectFailure(Exception exception, int attempts, TimeSpan waited) =>
        exception is PostgresException { SqlState: TooManyConnections }
            ? $"The role's connection limit is reached (dbmcp tried {attempts} times over {(int)waited.TotalSeconds} s). " +
              "Other sessions or other clients that log in as this role hold its connections: close the ones you " +
              "don't need, raise the role's CONNECTION LIMIT, or wait and try again."
            : null;

    public DbConnection CreateConnection(string connectionString) => new NpgsqlConnection(connectionString);

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using DbCommand command = CreateCommand(connection, ListDatabasesQuery, timeoutSeconds);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var names = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public SqlQuery ListSchemas() => new(
        "SELECT n.nspname AS schema, pg_get_userbyid(n.nspowner) AS owner, " +
        "obj_description(n.oid, 'pg_namespace') AS comment " +
        "FROM pg_namespace n " +
        "WHERE " + string.Format(System.Globalization.CultureInfo.InvariantCulture, NotSystemSchema, "n.nspname") + " " +
        "ORDER BY 1",
        []);

    public SqlQuery ListObjects(string? schema, string? kind, string? nameLike, int limit) => new(
        "SELECT DISTINCT o.schema, o.name, o.kind FROM (" +
        "  SELECT n.nspname AS schema, c.relname AS name," +
        "         CASE WHEN c.relkind IN ('r', 'p', 'f') THEN 'table'" +
        "              WHEN c.relkind IN ('v', 'm') THEN 'view'" +
        "              ELSE 'sequence' END AS kind" +
        "  FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace" +
        "  WHERE c.relkind IN ('r', 'p', 'f', 'v', 'm', 'S')" +
        "  UNION ALL" +
        "  SELECT n.nspname, p.proname, CASE p.prokind WHEN 'p' THEN 'procedure' ELSE 'function' END" +
        "  FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace" +
        "  WHERE p.prokind IN ('f', 'p')" +
        ") o " +
        "WHERE ((CAST(@schema AS text) IS NULL AND " + string.Format(System.Globalization.CultureInfo.InvariantCulture, NotSystemSchema, "o.schema") + ")" +
        "       OR o.schema = @schema)" +
        "  AND (CAST(@kind AS text) IS NULL OR o.kind = @kind)" +
        "  AND (CAST(@name_like AS text) IS NULL OR o.name ILIKE @name_like) " +
        "ORDER BY 1, 2, 3 " +
        "LIMIT @limit",
        [new SqlArgument("schema", schema), new SqlArgument("kind", kind), new SqlArgument("name_like", nameLike), new SqlArgument("limit", limit)]);

    /// <summary>Every table, view, sequence, procedure and function whose name matches, ignoring case. The caller
    /// prefers exact matches.</summary>
    internal static SqlQuery ResolveObject(ObjectName name) => new(
        "SELECT c.oid AS oid, n.nspname AS schema, c.relname AS name," +
        "       CASE c.relkind WHEN 'r' THEN 'table' WHEN 'p' THEN 'partitioned table' WHEN 'f' THEN 'foreign table'" +
        "                      WHEN 'v' THEN 'view' WHEN 'm' THEN 'materialized view' ELSE 'sequence' END AS kind " +
        "FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
        "WHERE c.relkind IN ('r', 'p', 'f', 'v', 'm', 'S')" +
        "  AND lower(c.relname) = lower(@name)" +
        "  AND ((CAST(@schema AS text) IS NULL AND " + string.Format(System.Globalization.CultureInfo.InvariantCulture, NotSystemSchema, "n.nspname") + ")" +
        "       OR lower(n.nspname) = lower(@schema)) " +
        "UNION ALL " +
        "SELECT p.oid, n.nspname, p.proname, CASE p.prokind WHEN 'p' THEN 'procedure' ELSE 'function' END " +
        "FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace " +
        "WHERE p.prokind IN ('f', 'p')" +
        "  AND lower(p.proname) = lower(@name)" +
        "  AND ((CAST(@schema AS text) IS NULL AND " + string.Format(System.Globalization.CultureInfo.InvariantCulture, NotSystemSchema, "n.nspname") + ")" +
        "       OR lower(n.nspname) = lower(@schema)) " +
        "ORDER BY 2, 3, 4, 1",
        [new SqlArgument("schema", name.Schema), new SqlArgument("name", name.Name)]);

    public DbCommand CreateCommand(DbConnection connection, SqlQuery query, int timeoutSeconds)
    {
        var command = new NpgsqlCommand(query.Text, (NpgsqlConnection)connection) { CommandTimeout = timeoutSeconds };
        foreach (SqlArgument argument in query.Arguments)
        {
            // Typed, so `CAST(@x AS text) IS NULL` works with a null, and a value is only ever a value.
            command.Parameters.Add(argument.Value switch
            {
                null => new NpgsqlParameter(argument.Name, NpgsqlDbType.Text) { Value = DBNull.Value },
                string text => new NpgsqlParameter(argument.Name, NpgsqlDbType.Text) { Value = text },
                int number => new NpgsqlParameter(argument.Name, NpgsqlDbType.Integer) { Value = number },
                long number => new NpgsqlParameter(argument.Name, NpgsqlDbType.Bigint) { Value = number },
                uint oid => new NpgsqlParameter(argument.Name, NpgsqlDbType.Oid) { Value = oid },
                _ => new NpgsqlParameter(argument.Name, argument.Value),
            });
        }

        return command;
    }

    public async Task<string> ExecuteAsync(DbConnection connection, string query, bool readOnly, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        var npgsql = (NpgsqlConnection)connection;
        var notices = new List<string>();
        npgsql.Notice += (_, e) =>
        {
            lock (notices)
            {
                if (notices.Count < 20)
                {
                    notices.Add($"{e.Notice.Severity}: {e.Notice.MessageText}");
                }
            }
        };

        NpgsqlTransaction? transaction = null;
        try
        {
            if (readOnly)
            {
                transaction = await BeginReadOnlyAsync(npgsql, cancellationToken).ConfigureAwait(false);
            }

            OutputBuilder output = formatter.NewOutput();
            int sets;
            int affected;

            // A read-only connection's text is the one statement the read check found, and goes as one statement.
            // Elsewhere Npgsql splits the text at each ';' it reads and runs every statement.
            await using (NpgsqlBatch? one = readOnly ? OneStatement(npgsql, transaction!, query, options.TimeoutSeconds) : null)
            await using (NpgsqlCommand? all = readOnly ? null : new NpgsqlCommand(query, npgsql) { CommandTimeout = options.TimeoutSeconds })
            await using (NpgsqlDataReader reader = one is not null
                ? await ExecuteOneAsync(one, cancellationToken).ConfigureAwait(false)
                : await all!.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                sets = await formatter.WriteResultSetsAsync(reader, options, output, cancellationToken).ConfigureAwait(false);
                await reader.CloseAsync().ConfigureAwait(false);
                affected = reader.RecordsAffected;
            }

            if (transaction is not null)
            {
                await RollBackAsync(transaction, cancellationToken).ConfigureAwait(false);
            }

            if (affected >= 0)
            {
                AppendLineOrNote(output, $"Rows affected: {affected}.");
            }
            else if (sets == 0)
            {
                AppendLineOrNote(output, "The statement ran. It returned no rows.");
            }

            List<string> heard;
            lock (notices)
            {
                heard = [.. notices];
            }

            if (heard.Count > 0)
            {
                AppendLineOrNote(output, "Notices:", NoteWeight.Detail);
                foreach (string notice in heard)
                {
                    AppendLineOrNote(output, "- " + notice, NoteWeight.Detail);
                }
            }

            return output.ToString();
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<string> ExplainAsync(DbConnection connection, string statement, bool analyze, bool readOnly, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        var npgsql = (NpgsqlConnection)connection;
        string text = (analyze ? "EXPLAIN (ANALYZE, BUFFERS, FORMAT TEXT) " : "EXPLAIN (FORMAT TEXT) ") + statement;

        // Always in a transaction that is rolled back: with analyze the statement runs, and nothing it does stays.
        // The statement goes as one statement of the protocol, so a server that reads a second one in it refuses it.
        await using NpgsqlTransaction transaction = readOnly
            ? await BeginReadOnlyAsync(npgsql, cancellationToken).ConfigureAwait(false)
            : await npgsql.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var lines = new List<string>();
        await using (NpgsqlBatch one = OneStatement(npgsql, transaction, text, options.TimeoutSeconds))
        await using (NpgsqlDataReader reader = await ExecuteOneAsync(one, cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                lines.Add(reader.IsDBNull(0) ? "" : reader.GetString(0));
            }
        }

        await RollBackAsync(transaction, cancellationToken).ConfigureAwait(false);

        OutputBuilder output = formatter.NewOutput();
        output.TryAppendLine(analyze
            ? "Plan from EXPLAIN (ANALYZE, BUFFERS): the statement ran inside a transaction that was rolled back."
            : "Plan from EXPLAIN: the statement did not run.");
        output.TryAppendLine("```");
        foreach (string line in lines)
        {
            if (!output.TryAppendLine(line))
            {
                output.AppendNote($"The plan was cut at {formatter.Limits.MaxOutputCharsText} characters.");
                break;
            }
        }

        if (!output.IsFull)
        {
            output.TryAppendLine("```");
        }

        return output.ToString();
    }

    public async Task<LoginReport> CheckLoginAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using DbCommand command = CreateCommand(connection, CheckLoginQuery, timeoutSeconds);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("the login check read no row for the session's role and database");
        }

        var login = new List<string>();
        var database = new List<string>();
        if (reader.GetBoolean(reader.GetOrdinal("rolsuper")))
        {
            // A superuser can do anything: the rest says nothing more.
            login.Add("superuser");
        }
        else
        {
            AddIf(login, reader, "rolcreaterole", "CREATEROLE");
            AddIf(login, reader, "rolcreatedb", "CREATEDB");
            AddIf(login, reader, "rolbypassrls", "BYPASSRLS");
            string[] canBecome = reader.GetFieldValue<string[]>(reader.GetOrdinal("can_become"));
            if (canBecome.Length > 0)
            {
                login.Add("can SET ROLE to " + LoginCheck.Names(canBecome) + ", with superuser, CREATEROLE, CREATEDB or BYPASSRLS");
            }

            AddIf(login, reader, "writes_all_data", "member of pg_write_all_data");
            bool owns = reader.GetBoolean(reader.GetOrdinal("owns_database"));
            if (owns)
            {
                database.Add("owns the database");
            }
            else
            {
                AddIf(database, reader, "creates_schemas", "CREATE on the database");
            }

            string[] createsIn = reader.GetFieldValue<string[]>(reader.GetOrdinal("creates_in"));
            if (createsIn.Length > 0)
            {
                database.Add((createsIn.Length == 1 ? "CREATE on schema " : "CREATE on schemas ") + LoginCheck.Names(createsIn));
            }

            int table = reader.GetOrdinal("writes_table");
            if (!reader.IsDBNull(table))
            {
                database.Add("INSERT, UPDATE, DELETE or TRUNCATE on tables, such as " + reader.GetString(table));
            }
        }

        int tls = reader.GetOrdinal("tls");
        return new LoginReport(
            "PostgreSQL " + reader.GetString(reader.GetOrdinal("version")),
            reader.GetString(reader.GetOrdinal("login")),
            reader.GetString(reader.GetOrdinal("database")),
            reader.IsDBNull(tls) ? null : reader.GetBoolean(tls),
            login,
            database);
    }

    private static void AddIf(List<string> reasons, DbDataReader reader, string column, string reason)
    {
        if (reader.GetBoolean(reader.GetOrdinal(column)))
        {
            reasons.Add(reason);
        }
    }

    public async Task<string> DescribeObjectAsync(DbConnection connection, ObjectName name, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        List<object?[]> matches = await ReadRowsAsync(connection, ResolveObject(name), options, cancellationToken).ConfigureAwait(false);

        // Exact matches win over ones that differ only in case.
        List<object?[]> exact = matches
            .Where(m => (name.Schema is null || (string)m[1]! == name.Schema) && (string)m[2]! == name.Name)
            .ToList();
        List<object?[]> chosen = exact.Count > 0 ? exact : matches;
        if (chosen.Count == 0)
        {
            throw new McpException(
                $"no table, view, sequence, procedure or function named {name} " +
                $"{(name.Schema is null ? "outside the system schemas" : "")}. list_objects with nameLike finds one by part of its name.");
        }

        List<string> schemas = chosen.Select(m => (string)m[1]!).Distinct(StringComparer.Ordinal).ToList();
        if (schemas.Count > 1)
        {
            throw new McpException(
                $"{name.Name} is in more than one schema: {string.Join(", ", chosen.Select(m => $"{m[1]}.{m[2]} ({m[3]})"))}. Pass schema.name.");
        }

        OutputBuilder output = formatter.NewOutput();
        foreach (object?[] match in chosen)
        {
            uint oid = (uint)match[0]!;
            string title = $"{match[1]}.{match[2]} ({match[3]})";
            if (match[3] is "procedure" or "function")
            {
                await DescribeRoutineAsync(connection, oid, title, options, output, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DescribeRelationAsync(connection, oid, title, (string)match[3]!, options, output, cancellationToken).ConfigureAwait(false);
            }

            if (output.IsFull)
            {
                output.AppendNote($"The description was cut at {formatter.Limits.MaxOutputCharsText} characters.");
                break;
            }
        }

        return output.ToString();
    }

    private async Task DescribeRelationAsync(DbConnection connection, uint oid, string title, string kind, ExecuteOptions options, OutputBuilder output, CancellationToken cancellationToken)
    {
        output.TryAppendLine("## " + title);
        string? comment = await ScalarAsync(connection, new SqlQuery("SELECT obj_description(@oid, 'pg_class')", [new SqlArgument("oid", oid)]), options, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(comment))
        {
            output.TryAppendLine("Comment: " + ResultFormatter.EscapeCell(comment));
        }

        if (kind == "sequence")
        {
            await WriteSectionAsync(connection, "Sequence", new SqlQuery(
                "SELECT format_type(s.seqtypid, NULL) AS type, s.seqstart AS start, s.seqincrement AS increment," +
                "       s.seqmin AS min, s.seqmax AS max, s.seqcache AS cache, s.seqcycle AS cycle " +
                "FROM pg_sequence s WHERE s.seqrelid = @oid",
                [new SqlArgument("oid", oid)]), options, output, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteSectionAsync(connection, "Columns", new SqlQuery(
            "SELECT a.attname AS column, format_type(a.atttypid, a.atttypmod) AS type," +
            "       CASE WHEN a.attnotnull THEN 'not null' ELSE 'null' END AS nullable," +
            "       CASE WHEN a.attgenerated = 's' THEN 'generated: ' || pg_get_expr(d.adbin, d.adrelid)" +
            "            WHEN a.attidentity = 'a' THEN 'identity (always)'" +
            "            WHEN a.attidentity = 'd' THEN 'identity (by default)'" +
            "            ELSE pg_get_expr(d.adbin, d.adrelid) END AS \"default\"," +
            "       col_description(a.attrelid, a.attnum) AS comment " +
            "FROM pg_attribute a " +
            "LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum " +
            "WHERE a.attrelid = @oid AND a.attnum > 0 AND NOT a.attisdropped " +
            "ORDER BY a.attnum",
            [new SqlArgument("oid", oid)]), options, output, cancellationToken).ConfigureAwait(false);

        if (kind is "view" or "materialized view")
        {
            string? definition = await ScalarAsync(connection, new SqlQuery("SELECT pg_get_viewdef(@oid, true)", [new SqlArgument("oid", oid)]), options, cancellationToken).ConfigureAwait(false);
            WriteDefinition(output, "Definition", definition);
            if (kind == "view")
            {
                return;
            }
        }

        // NOT NULL constraints (contype 'n', Postgres 18+) are already in the columns.
        await WriteSectionAsync(connection, "Keys and constraints", new SqlQuery(
            "SELECT con.conname AS name," +
            "       CASE con.contype WHEN 'p' THEN 'primary key' WHEN 'u' THEN 'unique' WHEN 'f' THEN 'foreign key'" +
            "                        WHEN 'c' THEN 'check' WHEN 'x' THEN 'exclusion' ELSE con.contype::text END AS kind," +
            "       pg_get_constraintdef(con.oid, true) AS definition " +
            "FROM pg_constraint con " +
            "WHERE con.conrelid = @oid AND con.contype <> 'n' " +
            "ORDER BY CASE con.contype WHEN 'p' THEN 0 WHEN 'u' THEN 1 WHEN 'f' THEN 2 ELSE 3 END, con.conname",
            [new SqlArgument("oid", oid)]), options, output, cancellationToken).ConfigureAwait(false);

        await WriteSectionAsync(connection, "Indexes", new SqlQuery(
            "SELECT ic.relname AS index, pg_get_indexdef(i.indexrelid) AS definition " +
            "FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid " +
            "WHERE i.indrelid = @oid " +
            "ORDER BY i.indisprimary DESC, ic.relname",
            [new SqlArgument("oid", oid)]), options, output, cancellationToken).ConfigureAwait(false);

        await WriteSectionAsync(connection, "Referenced by", new SqlQuery(
            "SELECT con.conname AS name, cn.nspname || '.' || c.relname AS \"table\", pg_get_constraintdef(con.oid, true) AS definition " +
            "FROM pg_constraint con " +
            "JOIN pg_class c ON c.oid = con.conrelid JOIN pg_namespace cn ON cn.oid = c.relnamespace " +
            "WHERE con.confrelid = @oid AND con.contype = 'f' " +
            "ORDER BY 2, 1",
            [new SqlArgument("oid", oid)]), options, output, cancellationToken).ConfigureAwait(false);
    }

    private async Task DescribeRoutineAsync(DbConnection connection, uint oid, string title, ExecuteOptions options, OutputBuilder output, CancellationToken cancellationToken)
    {
        List<object?[]> rows = await ReadRowsAsync(connection, new SqlQuery(
            "SELECT pg_get_function_arguments(p.oid) AS arguments, pg_get_function_result(p.oid) AS returns," +
            "       l.lanname AS language, obj_description(p.oid, 'pg_proc') AS comment, pg_get_functiondef(p.oid) AS definition " +
            "FROM pg_proc p JOIN pg_language l ON l.oid = p.prolang " +
            "WHERE p.oid = @oid",
            [new SqlArgument("oid", oid)]), options, cancellationToken).ConfigureAwait(false);
        output.TryAppendLine("## " + title);
        if (rows.Count == 0)
        {
            output.TryAppendLine("It went away while it was being described.");
            return;
        }

        object?[] row = rows[0];
        output.TryAppendLine("Parameters: " + ResultFormatter.EscapeCell(row[0] as string is { Length: > 0 } args ? args : "(none)"));
        if (row[1] is string returns && returns.Length > 0)
        {
            output.TryAppendLine("Returns: " + ResultFormatter.EscapeCell(returns));
        }

        output.TryAppendLine("Language: " + row[2]);
        if (row[3] is string comment && comment.Length > 0)
        {
            output.TryAppendLine("Comment: " + ResultFormatter.EscapeCell(comment));
        }

        WriteDefinition(output, "Definition", row[4] as string);
    }

    private Task WriteSectionAsync(DbConnection connection, string heading, SqlQuery query, ExecuteOptions options, OutputBuilder output, CancellationToken cancellationToken) =>
        CatalogReader.WriteSectionAsync(this, connection, heading, query, options, output, cancellationToken);

    private static void WriteDefinition(OutputBuilder output, string heading, string? definition) =>
        CatalogReader.WriteDefinition(output, heading, definition);

    private Task<List<object?[]>> ReadRowsAsync(DbConnection connection, SqlQuery query, ExecuteOptions options, CancellationToken cancellationToken) =>
        CatalogReader.ReadRowsAsync(this, connection, query, options, cancellationToken);

    private Task<string?> ScalarAsync(DbConnection connection, SqlQuery query, ExecuteOptions options, CancellationToken cancellationToken) =>
        CatalogReader.ScalarAsync(this, connection, query, options, cancellationToken);

    /// <summary>The reply when the server reads more than one statement in text sent as one.</summary>
    internal const string MoreThanOneStatement =
        "The server refused the text, and none of it ran. Postgres reads more than one statement in it, where dbmcp's " +
        "read check reads one. Send one statement per call.";

    /// <summary>The reply when a statement ended dbmcp's own transaction, which its rollback then can't reach.</summary>
    internal const string TransactionEnded =
        "The statement ended dbmcp's transaction before dbmcp could roll it back. What it did may have been committed.";

    /// <summary>
    /// One statement as one statement of the extended protocol: a batch of one command, whose text goes in a single
    /// Parse message as it is. Npgsql 11 splits an NpgsqlCommand's text at each <c>;</c> its own parser reads, and
    /// sends each piece, so a <c>;</c> that dbmcp reads inside a comment or string could still separate statements. A
    /// batch command with no parameters it sends whole, and the server refuses a Parse that holds more than one
    /// statement (SQLSTATE 42601), before any of it runs.
    /// </summary>
    internal static NpgsqlBatch OneStatement(NpgsqlConnection connection, NpgsqlTransaction transaction, string statement, int timeoutSeconds)
    {
        var batch = new NpgsqlBatch(connection, transaction) { Timeout = timeoutSeconds };
        batch.BatchCommands.Add(new NpgsqlBatchCommand(statement));
        return batch;
    }

    private static async Task<NpgsqlDataReader> ExecuteOneAsync(NpgsqlBatch batch, CancellationToken cancellationToken)
    {
        try
        {
            return await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsMoreThanOneStatement(ex))
        {
            throw new McpException(MoreThanOneStatement);
        }
    }

    /// <summary>"cannot insert multiple commands into a prepared statement": a syntax error that exec_parse_message
    /// raises for a Parse whose text holds more than one statement. The routine names it whatever the server's
    /// language.</summary>
    internal static bool IsMoreThanOneStatement(PostgresException exception) =>
        exception.SqlState == "42601" &&
        (exception.Routine == "exec_parse_message" || exception.MessageText.Contains("multiple commands", StringComparison.Ordinal));

    /// <summary>Rolls back dbmcp's own transaction. One the statement already ended is said so, not failed on.</summary>
    private static async Task RollBackAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            throw new McpException(TransactionEnded);
        }
    }

    private static async Task<NpgsqlTransaction> BeginReadOnlyAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return transaction;
    }

    private static void AppendLineOrNote(OutputBuilder output, string line, NoteWeight weight = NoteWeight.Normal) =>
        CatalogReader.AppendLineOrNote(output, line, weight);
}

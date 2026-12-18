using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using ModelContextProtocol;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Sql;

namespace Xsolon.DbMcp.Connections;

/// <summary>SQL Server through Microsoft.Data.SqlClient.</summary>
/// <remarks>
/// The catalog SQL uses <c>FOR XML PATH</c> rather than <c>STRING_AGG</c>, so it runs on servers older than 2017 too.
/// Catalog strings joined into one value carry <c>COLLATE DATABASE_DEFAULT</c>: the <c>*_desc</c> columns use the
/// catalog's own collation, and joined to a database-collation value they fail with Msg 451.
/// A read-only connection gets no <c>ApplicationIntent=ReadOnly</c>: on an availability group that routes or refuses
/// connections, and the read-only rule here is the read check plus a transaction that is rolled back.
/// </remarks>
internal sealed class SqlServerEngine : IDbEngine
{
    /// <summary>Error numbers raised while opening that are worth a retry: the server or the network didn't answer.</summary>
    internal static readonly int[] TransientConnectNumbers = [53, 233, 10053, 10054, 10060];

    /// <summary>SqlClient's number for a command (or connect) that ran past its timeout.</summary>
    internal const int TimeoutNumber = -2;

    /// <summary>"SHOWPLAN permission denied in database".</summary>
    internal const int ShowPlanDenied = 262;

    /// <summary>"Login failed for user": a wrong password, among other causes the server doesn't name.</summary>
    internal const int LoginFailed = 18456;

    private static readonly string DefaultApplicationName = new SqlConnectionStringBuilder().ApplicationName;

    /// <summary>A builder's Keys are every keyword SqlClient takes, as it spells them.</summary>
    internal static readonly ConnectionStringDiagnosis Diagnosis = new(
        "SQL Server",
        "Server=...,1433;Database=...;User ID=...;Password=...",
        () => new SqlConnectionStringBuilder(),
        new SqlConnectionStringBuilder().Keys.Cast<string>(),
        []);

    private const string ObjectTypes = "'U', 'V', 'P', 'PC', 'X', 'RF', 'FN', 'IF', 'TF', 'FS', 'FT', 'AF', 'SO'";

    private const string KindOf =
        "CASE WHEN ob.type = 'U' THEN 'table' WHEN ob.type = 'V' THEN 'view'" +
        " WHEN ob.type IN ('P', 'PC', 'X', 'RF') THEN 'procedure'" +
        " WHEN ob.type IN ('FN', 'IF', 'TF', 'FS', 'FT', 'AF') THEN 'function'" +
        " ELSE 'sequence' END";

    private const string NotSystemSchema = "SCHEMA_NAME(ob.schema_id) NOT IN ('sys', 'INFORMATION_SCHEMA')";

    /// <summary>What a view or routine's definition section says when OBJECT_DEFINITION gives NULL.</summary>
    internal const string NoDefinition =
        "(not shown: OBJECT_DEFINITION returned NULL, which it does when your login lacks VIEW DEFINITION on it, or for an encrypted module)";

    /// <summary>The online databases the login may open: its user databases first, then the system ones (master,
    /// msdb, …), which a call may name too, as Postgres lists its <c>postgres</c> database.</summary>
    internal static readonly SqlQuery ListDatabasesQuery = new(
        "SELECT name FROM sys.databases " +
        "WHERE state_desc = 'ONLINE' AND HAS_DBACCESS(name) = 1 " +
        "ORDER BY CASE WHEN database_id <= 4 THEN 1 ELSE 0 END, name",
        []);

    public string Engine => "sqlserver";

    public SqlDialect Dialect => SqlDialect.TSql;

    public StringComparer DatabaseNameComparer => StringComparer.OrdinalIgnoreCase;

    public ConnectionTarget Describe(string configured)
    {
        var builder = new SqlConnectionStringBuilder(configured);
        string server = string.IsNullOrWhiteSpace(builder.DataSource) ? "(local)" : builder.DataSource.Trim();
        string? login = builder.IntegratedSecurity
            ? OperatingSystem.IsWindows()
                ? $"{Environment.UserDomainName}\\{Environment.UserName} (Windows)"
                : $"{Environment.UserName} (Kerberos)"
            : !string.IsNullOrWhiteSpace(builder.UserID)
                ? builder.UserID
                : builder.Authentication != SqlAuthenticationMethod.NotSpecified ? builder.Authentication.ToString() : null;
        return new ConnectionTarget(server, login, string.IsNullOrWhiteSpace(builder.InitialCatalog) ? null : builder.InitialCatalog);
    }

    public string ExplainParseFailure(string configured) => Diagnosis.Explain(configured);

    public string? ExplainRepeatedKeyword(string configured) => Diagnosis.Repeat(configured);

    public string? ExplainRefusal(string configured, bool readOnly, LimitSettings limits) =>
        Diagnosis.Refusal(configured, () => CreateConnection(BuildConnectionString(configured, null, readOnly, limits)));

    public string? ExplainLoginFailure(Exception exception, string configured) =>
        exception is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => e.Number == LoginFailed)
            ? Diagnosis.LoginHint(configured)
            : null;

    public string BuildConnectionString(string configured, string? database, bool readOnly, LimitSettings limits)
    {
        var builder = new SqlConnectionStringBuilder(configured);
        if (!string.IsNullOrWhiteSpace(database))
        {
            builder.InitialCatalog = database;
        }

        // The server's policy wins over whatever the string says: one connection per call, really closed at the end
        // (that ends the session, and SQL Server rolls back what it left open), and no transparent reconnect.
        builder.Pooling = false;
        builder.MultipleActiveResultSets = false;
        builder.ConnectRetryCount = 0;
        builder.ConnectTimeout = limits.ConnectTimeoutSeconds;
        builder.CommandTimeout = limits.CommandTimeoutSeconds;
        if (string.IsNullOrWhiteSpace(builder.ApplicationName) || builder.ApplicationName == DefaultApplicationName)
        {
            builder.ApplicationName = "dbmcp";
        }

        return builder.ConnectionString;
    }

    /// <summary>A string that names no database lists them through master, which every login may open.</summary>
    public string? DatabaseForListing(string configured) => Describe(configured).Database ?? "master";

    public string LimitConnectTimeout(string connectionString, int seconds)
    {
        // SqlClient stops when the call's token is cancelled, but the attempt keeps to the budget all the same.
        // Connect Timeout=0 waits forever.
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (builder.ConnectTimeout == 0 || builder.ConnectTimeout > seconds)
        {
            builder.ConnectTimeout = seconds;
        }

        return builder.ConnectionString;
    }

    /// <summary>The connection and database: SQL Server has no per-login connection limit to protect, so calls to two
    /// databases may run at once, and calls to one database queue.</summary>
    public string GateKey(string connection, string configured, string? database) =>
        $"sqlserver|{connection}|{(database ?? "").ToUpperInvariant()}";

    internal static bool IsTransientNumber(int number) => TransientConnectNumbers.Contains(number);

    public bool IsTransientConnectFailure(Exception exception) =>
        exception is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => IsTransientNumber(e.Number));

    public bool IsCommandTimeout(Exception exception) =>
        exception is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => e.Number == TimeoutNumber);

    public string DescribeFailure(Exception exception) =>
        exception is SqlException sql ? Describe(sql) : exception.Message;

    private static string Describe(SqlException sql)
    {
        List<SqlError> errors = sql.Errors.Cast<SqlError>().ToList();
        List<SqlError> shown = errors.Any(e => e.Class > 10) ? errors.Where(e => e.Class > 10).ToList() : errors;
        if (shown.Count == 0)
        {
            return sql.Message;
        }

        return string.Join("\n", shown.Take(10).Select(e => FormatError(e.Number, e.Class, e.State, e.Procedure, e.LineNumber, e.Message)));
    }

    /// <summary>One error as SQL Server tools show it: "Msg 208, Level 16, State 1, Line 1: Invalid object name 'x'."</summary>
    internal static string FormatError(int number, byte level, byte state, string? procedure, int line, string message) =>
        $"Msg {number}, Level {level}, State {state}{(string.IsNullOrWhiteSpace(procedure) ? "" : $", Procedure {procedure}")}, Line {line}: {message}";

    public string? ExplainConnectFailure(Exception exception, int attempts, TimeSpan waited) => null;

    public DbConnection CreateConnection(string connectionString) => new SqlConnection(connectionString);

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
        "SELECT s.name AS [schema], USER_NAME(s.principal_id) AS owner, CAST(ep.value AS nvarchar(4000)) AS comment " +
        "FROM sys.schemas s " +
        "LEFT JOIN sys.extended_properties ep ON ep.class = 3 AND ep.major_id = s.schema_id AND ep.minor_id = 0 AND ep.name = 'MS_Description' " +
        "WHERE s.schema_id < 16384 AND s.name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest') " +
        "ORDER BY 1",
        []);

    public SqlQuery ListObjects(string? schema, string? kind, string? nameLike, int limit) => new(
        "SELECT TOP (@limit) o.[schema], o.name, o.kind FROM (" +
        "  SELECT SCHEMA_NAME(ob.schema_id) AS [schema], ob.name, " + KindOf + " AS kind" +
        "  FROM sys.all_objects ob" +
        "  WHERE ob.type IN (" + ObjectTypes + ")" +
        "    AND ((@schema IS NULL AND ob.is_ms_shipped = 0 AND " + NotSystemSchema + ") OR SCHEMA_NAME(ob.schema_id) = @schema)" +
        ") o " +
        "WHERE (@kind IS NULL OR o.kind = @kind)" +
        "  AND (@name_like IS NULL OR o.name LIKE @name_like) " +
        "ORDER BY 1, 2, 3",
        [new SqlArgument("schema", schema), new SqlArgument("kind", kind), new SqlArgument("name_like", nameLike), new SqlArgument("limit", limit)]);

    /// <summary>Every table, view, sequence, procedure and function with this name (as the database's collation
    /// compares names). The caller prefers exact matches.</summary>
    internal static SqlQuery ResolveObject(ObjectName name) => new(
        "SELECT ob.object_id, SCHEMA_NAME(ob.schema_id) AS [schema], ob.name, " + KindOf + " AS kind " +
        "FROM sys.all_objects ob " +
        "WHERE ob.type IN (" + ObjectTypes + ")" +
        "  AND ob.name = @name" +
        "  AND ((@schema IS NULL AND " + NotSystemSchema + ") OR SCHEMA_NAME(ob.schema_id) = @schema) " +
        "ORDER BY 2, 3, 4, 1",
        [new SqlArgument("schema", name.Schema), new SqlArgument("name", name.Name)]);

    public DbCommand CreateCommand(DbConnection connection, SqlQuery query, int timeoutSeconds)
    {
        var command = new SqlCommand(query.Text, (SqlConnection)connection) { CommandTimeout = timeoutSeconds };
        foreach (SqlArgument argument in query.Arguments)
        {
            // Typed, so `@x IS NULL` works with a null, and a value is only ever a value.
            string name = "@" + argument.Name;
            command.Parameters.Add(argument.Value switch
            {
                null => new SqlParameter(name, SqlDbType.NVarChar, 4000) { Value = DBNull.Value },
                string text => new SqlParameter(name, SqlDbType.NVarChar, text.Length <= 4000 ? 4000 : -1) { Value = text },
                int number => new SqlParameter(name, SqlDbType.Int) { Value = number },
                long number => new SqlParameter(name, SqlDbType.BigInt) { Value = number },
                _ => new SqlParameter(name, argument.Value),
            });
        }

        return command;
    }

    public async Task<string> ExecuteAsync(DbConnection connection, string query, bool readOnly, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        var sql = (SqlConnection)connection;
        List<string> messages = Listen(sql);
        SqlTransaction? transaction = readOnly
            ? (SqlTransaction)await sql.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            OutputBuilder output = formatter.NewOutput();
            int sets;
            int affected;
            try
            {
                await using var command = new SqlCommand(query, sql, transaction) { CommandTimeout = options.TimeoutSeconds };
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                sets = await formatter.WriteResultSetsAsync(reader, options, output, cancellationToken).ConfigureAwait(false);
                await reader.CloseAsync().ConfigureAwait(false);
                affected = reader.RecordsAffected;
            }
            catch (SqlException ex) when (transaction is not null && !cancellationToken.IsCancellationRequested)
            {
                await ThrowIfEndedAsync(transaction, ex, cancellationToken).ConfigureAwait(false);
                throw;
            }

            string? ending = null;
            if (transaction is not null)
            {
                await RollBackAsync(transaction, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                ending = await CloseOutTransactionAsync(sql, options, cancellationToken).ConfigureAwait(false);
            }

            if (affected >= 0)
            {
                CatalogReader.AppendLineOrNote(output, $"Rows affected: {affected}.");
            }
            else if (sets == 0)
            {
                CatalogReader.AppendLineOrNote(output, "The batch ran. It returned no rows.");
            }

            WriteMessages(output, messages);
            if (ending is not null)
            {
                // Said whatever else is left out: closing the connection rolled back what the batch left open.
                CatalogReader.AppendLineOrNote(output, ending, NoteWeight.Essential);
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
        var sql = (SqlConnection)connection;
        try
        {
            return analyze
                ? await ProfileAsync(sql, statement, options, formatter, cancellationToken).ConfigureAwait(false)
                : await ShowPlanAsync(sql, statement, options, formatter, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Errors.Cast<SqlError>().Any(e => e.Number == ShowPlanDenied))
        {
            throw new McpException(
                $"your login has no SHOWPLAN permission in this database (Msg {ShowPlanDenied}), and SQL Server shows a plan only " +
                $"with it{(analyze ? ". The statement was rolled back" : ". Nothing ran")}.");
        }
    }

    /// <summary>
    /// What the login can do, for dbmcp check: one row of fixed catalog reads, in the session's database. The schemas
    /// left out are the
    /// fixed ones (guest, INFORMATION_SCHEMA, sys, and those named after the fixed roles, which those roles own). The
    /// schema and object scans stop at the first the login can write.
    /// </summary>
    internal static readonly SqlQuery CheckLoginQuery = new("""
        SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS version,
               SUSER_SNAME() AS login,
               DB_NAME() AS [database],
               IS_SRVROLEMEMBER('sysadmin') AS sysadmin,
               HAS_PERMS_BY_NAME(NULL, NULL, 'CONTROL SERVER') AS control_server,
               IS_ROLEMEMBER('db_owner') AS db_owner,
               IS_ROLEMEMBER('db_datawriter') AS db_datawriter,
               IS_ROLEMEMBER('db_ddladmin') AS db_ddladmin,
               IS_ROLEMEMBER('db_securityadmin') AS db_securityadmin,
               HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CONTROL') AS db_control,
               HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER') AS db_alter,
               HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'INSERT') AS db_insert,
               HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'UPDATE') AS db_update,
               HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'DELETE') AS db_delete,
               (SELECT TOP (1) s.name FROM sys.schemas s
                 WHERE s.schema_id NOT IN (2, 3, 4) AND s.schema_id < 16384
                   AND (HAS_PERMS_BY_NAME(QUOTENAME(s.name), 'SCHEMA', 'CONTROL') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name), 'SCHEMA', 'ALTER') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name), 'SCHEMA', 'INSERT') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name), 'SCHEMA', 'UPDATE') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name), 'SCHEMA', 'DELETE') = 1)
                 ORDER BY s.name) AS writes_schema,
               (SELECT TOP (1) s.name + N'.' + o.name FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
                 WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
                   AND (HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'CONTROL') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'ALTER') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'INSERT') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'UPDATE') = 1
                     OR HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'DELETE') = 1)) AS writes_object
        """,
        []);

    /// <summary>Whether the session is encrypted. CONNECTIONPROPERTY doesn't say; sys.dm_exec_connections does, and
    /// needs VIEW SERVER STATE (VIEW SERVER PERFORMANCE STATE from SQL Server 2022), so a login without it can't
    /// tell.</summary>
    internal static readonly SqlQuery SessionEncryptedQuery = new(
        "SELECT encrypt_option FROM sys.dm_exec_connections WHERE session_id = @@SPID AND parent_connection_id IS NULL",
        []);

    public async Task<LoginReport> CheckLoginAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using DbCommand command = CreateCommand(connection, CheckLoginQuery, timeoutSeconds);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("the login check read no row");
        }

        var login = new List<string>();
        var database = new List<string>();
        if (Holds(reader, "sysadmin"))
        {
            // sysadmin and CONTROL SERVER can do anything: the rest says nothing more.
            login.Add("sysadmin");
        }
        else if (Holds(reader, "control_server"))
        {
            login.Add("CONTROL SERVER");
        }
        else if (Holds(reader, "db_owner"))
        {
            database.Add("db_owner");
        }
        else
        {
            foreach (string role in new[] { "db_datawriter", "db_ddladmin", "db_securityadmin" })
            {
                if (Holds(reader, role))
                {
                    database.Add(role);
                }
            }

            string[] granted = new[] { "CONTROL", "ALTER", "INSERT", "UPDATE", "DELETE" }
                .Where(p => Holds(reader, "db_" + p.ToLowerInvariant()))
                .ToArray();
            if (granted.Length > 0)
            {
                database.Add(string.Join(", ", granted) + " on the database");
            }

            if (Text(reader, "writes_schema") is string schema)
            {
                database.Add("CONTROL, ALTER, INSERT, UPDATE or DELETE on schemas, such as " + schema);
            }

            if (Text(reader, "writes_object") is string table)
            {
                database.Add("CONTROL, ALTER, INSERT, UPDATE or DELETE on tables or views, such as " + table);
            }
        }

        string server = "SQL Server " + Text(reader, "version");
        string name = Text(reader, "login") ?? "";
        string current = Text(reader, "database") ?? "";
        await reader.DisposeAsync().ConfigureAwait(false);
        return new LoginReport(server, name, current, await SessionEncryptedAsync(connection, timeoutSeconds, cancellationToken).ConfigureAwait(false), login, database);

        static bool Holds(DbDataReader reader, string column)
        {
            int i = reader.GetOrdinal(column);
            return !reader.IsDBNull(i) && Convert.ToInt32(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) == 1;
        }

        static string? Text(DbDataReader reader, string column)
        {
            int i = reader.GetOrdinal(column);
            return reader.IsDBNull(i) ? null : reader.GetString(i);
        }
    }

    /// <summary>True or false, or null when the login may not read it.</summary>
    private async Task<bool?> SessionEncryptedAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken)
    {
        try
        {
            await using DbCommand command = CreateCommand(connection, SessionEncryptedQuery, timeoutSeconds);
            object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is string text ? string.Equals(text, "TRUE", StringComparison.OrdinalIgnoreCase) : null;
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested)
        {
            // The login may not read the view. The error differs by version (300 denied, 371 on SQL Server 2025, 297),
            // and this one fixed read changes nothing, so any error from it means only that the session can't tell.
            return null;
        }
    }

    public async Task<string> DescribeObjectAsync(DbConnection connection, ObjectName name, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        List<object?[]> matches = await CatalogReader.ReadRowsAsync(this, connection, ResolveObject(name), options, cancellationToken).ConfigureAwait(false);

        // Exact matches win over ones the collation calls equal (a different case, say).
        List<object?[]> exact = matches
            .Where(m => (name.Schema is null || (string)m[1]! == name.Schema) && (string)m[2]! == name.Name)
            .ToList();
        List<object?[]> chosen = exact.Count > 0 ? exact : matches;
        if (chosen.Count == 0)
        {
            throw new McpException(
                $"no table, view, sequence, procedure or function named {name} " +
                $"{(name.Schema is null ? "outside the system schemas " : "")}in this database. list_objects with nameLike finds one by part of its name.");
        }

        List<string> schemas = chosen.Select(m => (string)m[1]!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (schemas.Count > 1)
        {
            throw new McpException(
                $"{name.Name} is in more than one schema: {string.Join(", ", chosen.Select(m => $"{m[1]}.{m[2]} ({m[3]})"))}. Pass schema.name.");
        }

        OutputBuilder output = formatter.NewOutput();
        foreach (object?[] match in chosen)
        {
            int id = Convert.ToInt32(match[0], CultureInfo.InvariantCulture);
            string kind = (string)match[3]!;
            string title = $"{match[1]}.{match[2]} ({kind})";
            if (kind is "procedure" or "function")
            {
                await DescribeRoutineAsync(connection, id, title, options, output, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DescribeRelationAsync(connection, id, title, kind, options, output, cancellationToken).ConfigureAwait(false);
            }

            if (output.IsFull)
            {
                output.AppendNote($"The description was cut at {formatter.Limits.MaxOutputCharsText} characters.");
                break;
            }
        }

        return output.ToString();
    }

    private async Task DescribeRelationAsync(DbConnection connection, int id, string title, string kind, ExecuteOptions options, OutputBuilder output, CancellationToken cancellationToken)
    {
        output.TryAppendLine("## " + title);
        string? comment = await CatalogReader.ScalarAsync(this, connection, Description(id, minor: 0), options, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(comment))
        {
            output.TryAppendLine("Comment: " + ResultFormatter.EscapeCell(comment));
        }

        if (kind == "sequence")
        {
            await CatalogReader.WriteSectionAsync(this, connection, "Sequence", new SqlQuery(
                "SELECT TYPE_NAME(s.user_type_id) AS type, s.start_value AS start, s.increment AS increment," +
                "       s.minimum_value AS min, s.maximum_value AS max," +
                "       CASE WHEN s.is_cached = 0 THEN 'no' ELSE ISNULL(CAST(s.cache_size AS varchar(20)), 'default') END AS cache," +
                "       s.is_cycling AS cycle, s.current_value AS [current] " +
                "FROM sys.sequences s WHERE s.object_id = @id",
                [new SqlArgument("id", id)]), options, output, cancellationToken).ConfigureAwait(false);
            return;
        }

        await CatalogReader.WriteSectionAsync(this, connection, "Columns", new SqlQuery(
            "SELECT c.name AS [column], " + TypeOf("c") + " AS type," +
            "       CASE WHEN c.is_nullable = 1 THEN 'null' ELSE 'not null' END AS nullable," +
            "       CASE WHEN c.is_computed = 1 THEN 'computed: ' + ISNULL(cc.definition COLLATE DATABASE_DEFAULT, '?')" +
            "            WHEN c.is_identity = 1 THEN 'identity(' + CAST(ic.seed_value AS nvarchar(40)) + ', ' + CAST(ic.increment_value AS nvarchar(40)) + ')'" +
            "            ELSE dc.definition COLLATE DATABASE_DEFAULT END AS [default]," +
            "       CAST(ep.value AS nvarchar(4000)) AS comment " +
            "FROM sys.all_columns c " +
            "LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id " +
            "LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id " +
            "LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id " +
            "LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description' " +
            "WHERE c.object_id = @id " +
            "ORDER BY c.column_id",
            [new SqlArgument("id", id)]), options, output, cancellationToken).ConfigureAwait(false);

        if (kind == "view")
        {
            string? definition = await CatalogReader.ScalarAsync(this, connection, new SqlQuery("SELECT OBJECT_DEFINITION(@id)", [new SqlArgument("id", id)]), options, cancellationToken).ConfigureAwait(false);
            CatalogReader.WriteDefinition(output, "Definition", definition, NoDefinition);
            return;
        }

        await CatalogReader.WriteSectionAsync(this, connection, "Keys and constraints", new SqlQuery(
            "SELECT k.name, k.kind, k.definition FROM (" +
            "  SELECT kc.name, CASE kc.type WHEN 'PK' THEN 'primary key' ELSE 'unique' END AS kind," +
            "         CASE kc.type WHEN 'PK' THEN 'PRIMARY KEY ' ELSE 'UNIQUE ' END + i.type_desc COLLATE DATABASE_DEFAULT + ' (' + ISNULL(" + KeyColumns("i") + ", '') + ')' AS definition," +
            "         CASE kc.type WHEN 'PK' THEN 0 ELSE 1 END AS ord" +
            "  FROM sys.key_constraints kc JOIN sys.indexes i ON i.object_id = kc.parent_object_id AND i.index_id = kc.unique_index_id" +
            "  WHERE kc.parent_object_id = @id" +
            "  UNION ALL" +
            "  SELECT fk.name, 'foreign key', " + ForeignKeyDefinition + ", 2" +
            "  FROM sys.foreign_keys fk JOIN sys.objects rt ON rt.object_id = fk.referenced_object_id" +
            "  WHERE fk.parent_object_id = @id" +
            "  UNION ALL" +
            "  SELECT ck.name, 'check', 'CHECK ' + ck.definition COLLATE DATABASE_DEFAULT + CASE WHEN ck.is_disabled = 1 THEN ' (disabled)' ELSE '' END, 3" +
            "  FROM sys.check_constraints ck WHERE ck.parent_object_id = @id" +
            ") k ORDER BY k.ord, k.name",
            [new SqlArgument("id", id)]), options, output, cancellationToken).ConfigureAwait(false);

        await CatalogReader.WriteSectionAsync(this, connection, "Indexes", new SqlQuery(
            "SELECT i.name AS [index]," +
            "       CASE WHEN i.is_unique = 1 THEN 'UNIQUE ' ELSE '' END + i.type_desc COLLATE DATABASE_DEFAULT + ' INDEX ' + i.name" +
            "       + ' (' + ISNULL(" + KeyColumns("i") + ", '') + ')'" +
            "       + ISNULL(' INCLUDE (' + " + IncludedColumns("i") + " + ')', '')" +
            "       + CASE WHEN i.has_filter = 1 THEN ' WHERE ' + i.filter_definition COLLATE DATABASE_DEFAULT ELSE '' END" +
            "       + CASE WHEN i.is_disabled = 1 THEN ' (disabled)' ELSE '' END AS definition " +
            "FROM sys.indexes i " +
            "WHERE i.object_id = @id AND i.type > 0 AND i.is_hypothetical = 0 " +
            "ORDER BY i.is_primary_key DESC, i.name",
            [new SqlArgument("id", id)]), options, output, cancellationToken).ConfigureAwait(false);

        await CatalogReader.WriteSectionAsync(this, connection, "Referenced by", new SqlQuery(
            "SELECT fk.name, SCHEMA_NAME(pt.schema_id) + '.' + pt.name AS [table], " + ForeignKeyDefinition + " AS definition " +
            "FROM sys.foreign_keys fk " +
            "JOIN sys.objects pt ON pt.object_id = fk.parent_object_id " +
            "JOIN sys.objects rt ON rt.object_id = fk.referenced_object_id " +
            "WHERE fk.referenced_object_id = @id " +
            "ORDER BY 2, 1",
            [new SqlArgument("id", id)]), options, output, cancellationToken).ConfigureAwait(false);
    }

    private async Task DescribeRoutineAsync(DbConnection connection, int id, string title, ExecuteOptions options, OutputBuilder output, CancellationToken cancellationToken)
    {
        List<object?[]> rows = await CatalogReader.ReadRowsAsync(this, connection, new SqlQuery(
            "SELECT STUFF((SELECT ', ' + p.name + ' ' + " + TypeOf("p") +
            "              + CASE WHEN p.is_output = 1 THEN ' OUTPUT' ELSE '' END + CASE WHEN p.is_readonly = 1 THEN ' READONLY' ELSE '' END" +
            "              FROM sys.all_parameters p WHERE p.object_id = ob.object_id AND p.parameter_id > 0 ORDER BY p.parameter_id" +
            "              FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '') AS parameters," +
            "       CASE WHEN ob.type IN ('IF', 'TF', 'FT') THEN 'TABLE'" +
            "            ELSE (SELECT " + TypeOf("p") + " FROM sys.all_parameters p WHERE p.object_id = ob.object_id AND p.parameter_id = 0) END AS returns," +
            "       CASE WHEN ob.type IN ('PC', 'FS', 'FT', 'AF') THEN 'CLR' WHEN ob.type = 'X' THEN 'extended' ELSE 'SQL' END AS language," +
            "       (SELECT CAST(ep.value AS nvarchar(4000)) FROM sys.extended_properties ep" +
            "         WHERE ep.class = 1 AND ep.major_id = ob.object_id AND ep.minor_id = 0 AND ep.name = 'MS_Description') AS comment," +
            "       OBJECT_DEFINITION(ob.object_id) AS definition " +
            "FROM sys.all_objects ob WHERE ob.object_id = @id",
            [new SqlArgument("id", id)]), options, cancellationToken).ConfigureAwait(false);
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

        CatalogReader.WriteDefinition(output, "Definition", row[4] as string, NoDefinition);
    }

    /// <summary>The MS_Description of an object (<paramref name="minor"/> 0) or of one of its columns.</summary>
    private static SqlQuery Description(int id, int minor) => new(
        "SELECT CAST(value AS nvarchar(4000)) FROM sys.extended_properties " +
        "WHERE class = 1 AND major_id = @id AND minor_id = @minor AND name = 'MS_Description'",
        [new SqlArgument("id", id), new SqlArgument("minor", minor)]);

    /// <summary>A column's or parameter's type as written: nvarchar(50), decimal(18,2), datetime2(7), varchar(max).</summary>
    private static string TypeOf(string alias) =>
        $"TYPE_NAME({alias}.user_type_id) + CASE" +
        $" WHEN TYPE_NAME({alias}.user_type_id) IN ('varchar', 'char', 'varbinary', 'binary')" +
        $"  THEN '(' + CASE WHEN {alias}.max_length = -1 THEN 'max' ELSE CAST({alias}.max_length AS varchar(10)) END + ')'" +
        $" WHEN TYPE_NAME({alias}.user_type_id) IN ('nvarchar', 'nchar')" +
        $"  THEN '(' + CASE WHEN {alias}.max_length = -1 THEN 'max' ELSE CAST({alias}.max_length / 2 AS varchar(10)) END + ')'" +
        $" WHEN TYPE_NAME({alias}.user_type_id) IN ('decimal', 'numeric')" +
        $"  THEN '(' + CAST({alias}.precision AS varchar(10)) + ',' + CAST({alias}.scale AS varchar(10)) + ')'" +
        $" WHEN TYPE_NAME({alias}.user_type_id) IN ('datetime2', 'time', 'datetimeoffset')" +
        $"  THEN '(' + CAST({alias}.scale AS varchar(10)) + ')'" +
        " ELSE '' END";

    /// <summary>An index's key columns, in order, DESC where they sort down.</summary>
    private static string KeyColumns(string index) =>
        "STUFF((SELECT ', ' + col.name + CASE WHEN xc.is_descending_key = 1 THEN ' DESC' ELSE '' END" +
        " FROM sys.index_columns xc JOIN sys.all_columns col ON col.object_id = xc.object_id AND col.column_id = xc.column_id" +
        $" WHERE xc.object_id = {index}.object_id AND xc.index_id = {index}.index_id AND xc.is_included_column = 0 AND xc.key_ordinal > 0" +
        " ORDER BY xc.key_ordinal FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '')";

    /// <summary>An index's INCLUDE columns, or NULL.</summary>
    private static string IncludedColumns(string index) =>
        "STUFF((SELECT ', ' + col.name" +
        " FROM sys.index_columns xc JOIN sys.all_columns col ON col.object_id = xc.object_id AND col.column_id = xc.column_id" +
        $" WHERE xc.object_id = {index}.object_id AND xc.index_id = {index}.index_id AND xc.is_included_column = 1" +
        " ORDER BY xc.index_column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '')";

    /// <summary>A foreign key (alias fk, referenced table rt) as DDL: FOREIGN KEY (a) REFERENCES s.t (b) ON DELETE CASCADE.</summary>
    private const string ForeignKeyDefinition =
        "'FOREIGN KEY (' + ISNULL(STUFF((SELECT ', ' + col.name FROM sys.foreign_key_columns fkc" +
        "  JOIN sys.all_columns col ON col.object_id = fkc.parent_object_id AND col.column_id = fkc.parent_column_id" +
        "  WHERE fkc.constraint_object_id = fk.object_id ORDER BY fkc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, ''), '')" +
        " + ') REFERENCES ' + SCHEMA_NAME(rt.schema_id) + '.' + rt.name + ' (' + ISNULL(STUFF((SELECT ', ' + col.name FROM sys.foreign_key_columns fkc" +
        "  JOIN sys.all_columns col ON col.object_id = fkc.referenced_object_id AND col.column_id = fkc.referenced_column_id" +
        "  WHERE fkc.constraint_object_id = fk.object_id ORDER BY fkc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, ''), '') + ')'" +
        " + CASE WHEN fk.delete_referential_action <> 0 THEN ' ON DELETE ' + REPLACE(fk.delete_referential_action_desc COLLATE DATABASE_DEFAULT, '_', ' ') ELSE '' END" +
        " + CASE WHEN fk.update_referential_action <> 0 THEN ' ON UPDATE ' + REPLACE(fk.update_referential_action_desc COLLATE DATABASE_DEFAULT, '_', ' ') ELSE '' END" +
        " + CASE WHEN fk.is_disabled = 1 THEN ' (disabled)' ELSE '' END";

    /// <summary>SET SHOWPLAN_ALL: the plan, and nothing runs.</summary>
    private static async Task<string> ShowPlanAsync(SqlConnection sql, string statement, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        // SET SHOWPLAN_ALL must be alone in its batch. While it is on, SQL Server compiles each statement and returns
        // its plan instead of running it.
        await RunAsync(sql, null, "SET SHOWPLAN_ALL ON", options, cancellationToken).ConfigureAwait(false);
        var rows = new List<string[]>();
        bool cut = false;
        await using (var command = new SqlCommand(statement, sql) { CommandTimeout = options.TimeoutSeconds })
        await using (SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            do
            {
                int[]? columns = Ordinals(reader, "StmtText", "EstimateRows", "EstimateIO", "EstimateCPU", "TotalSubtreeCost");
                while (columns is not null && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add(columns.Select(i => Cell(reader, i, options.MaxCellLength, ref cut)).ToArray());
                }
            }
            while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
        }

        await RunAsync(sql, null, "SET SHOWPLAN_ALL OFF", options, cancellationToken).ConfigureAwait(false);

        OutputBuilder output = formatter.NewOutput();
        output.TryAppendLine("Plan from SET SHOWPLAN_ALL: the statement did not run.");
        WritePlan(output, ["StmtText", "EstimateRows", "EstimateIO", "EstimateCPU", "TotalSubtreeCost"], rows, cut, options, formatter);
        return output.ToString();
    }

    /// <summary>SET STATISTICS PROFILE: the statement runs, inside a transaction that is rolled back, and each plan
    /// node comes back with its real row count.</summary>
    private static async Task<string> ProfileAsync(SqlConnection sql, string statement, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await sql.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await RunAsync(sql, transaction, "SET STATISTICS PROFILE ON", options, cancellationToken).ConfigureAwait(false);
        var rows = new List<string[]>();
        bool cut = false;
        try
        {
            await using var command = new SqlCommand(statement, sql, transaction) { CommandTimeout = options.TimeoutSeconds };
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            do
            {
                // The statement's own result sets come first and are skipped; the profile sets have these columns.
                int[]? columns = Ordinals(reader, "Rows", "Executes", "StmtText", "EstimateRows", "TotalSubtreeCost");
                while (columns is not null && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add(columns.Select(i => Cell(reader, i, options.MaxCellLength, ref cut)).ToArray());
                }
            }
            while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            await ThrowIfEndedAsync(transaction, ex, cancellationToken).ConfigureAwait(false);
            throw;
        }

        await RollBackAsync(transaction, cancellationToken).ConfigureAwait(false);

        OutputBuilder output = formatter.NewOutput();
        output.TryAppendLine("Plan from SET STATISTICS PROFILE: the statement ran inside a transaction that was rolled back.");
        WritePlan(output, ["Rows", "Executes", "StmtText", "EstimateRows", "TotalSubtreeCost"], rows, cut, options, formatter);
        return output.ToString();
    }

    private static void WritePlan(OutputBuilder output, string[] headers, List<string[]> rows, bool cut, ExecuteOptions options, ResultFormatter formatter)
    {
        if (rows.Count == 0)
        {
            output.TryAppendLine("(SQL Server returned no plan rows.)");
            return;
        }

        ResultFormatter.WriteTable(output, headers, rows, out int written);
        if (output.IsFull)
        {
            output.AppendNote($"The plan was cut at {formatter.Limits.MaxOutputCharsText} characters, after {written} of {rows.Count} rows.");
        }

        if (cut)
        {
            output.AppendNote($"Values longer than {options.MaxCellLength} characters were cut (…).");
        }
    }

    /// <summary>The ordinals of these columns in the current result set, or null when it lacks one of them.</summary>
    private static int[]? Ordinals(SqlDataReader reader, params string[] names)
    {
        if (reader.FieldCount == 0)
        {
            return null;
        }

        var found = new int[names.Length];
        for (int n = 0; n < names.Length; n++)
        {
            found[n] = -1;
            for (int i = 0; i < reader.FieldCount; i++)
            {
                if (string.Equals(reader.GetName(i), names[n], StringComparison.OrdinalIgnoreCase))
                {
                    found[n] = i;
                    break;
                }
            }

            if (found[n] < 0)
            {
                return null;
            }
        }

        return found;
    }

    private static string Cell(SqlDataReader reader, int ordinal, int maxLength, ref bool cut)
    {
        if (reader.IsDBNull(ordinal))
        {
            return "";
        }

        string text = ResultFormatter.FormatValue(reader.GetValue(ordinal), maxLength, out bool wasCut);
        cut |= wasCut;
        return ResultFormatter.EscapeCell(text);
    }

    private static async Task RunAsync(SqlConnection sql, SqlTransaction? transaction, string text, ExecuteOptions options, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(text, sql, transaction) { CommandTimeout = options.TimeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The reply when a batch ended the transaction dbmcp runs it in. A batch that the server rolls back for an
    /// error fails with that error before this point, so a batch that gets here ended the transaction with a COMMIT or
    /// ROLLBACK of its own, and what it did may stay.</summary>
    internal const string TransactionEnded =
        "The batch ended dbmcp's transaction before dbmcp could roll it back. What the batch did may have been committed.";

    /// <summary>
    /// Rolls back the call's own transaction. If the batch ended it, SqlClient has let go of it (its Connection is
    /// null), or the session holds no transaction, and the call fails with <see cref="TransactionEnded"/>: what the batch
    /// did after that point ran in autocommit, and a COMMIT kept what came before.
    /// </summary>
    private static async Task RollBackAsync(SqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction.Connection is not SqlConnection connection || await TransactionCountAsync(connection, transaction, cancellationToken).ConfigureAwait(false) == 0)
        {
            throw new McpException(TransactionEnded);
        }

        try
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            throw new McpException(TransactionEnded);
        }
    }

    /// <summary>The note after a failure when the call's own transaction had already ended. The two can't be told
    /// apart from here: SQL Server ends a transaction for some errors, rolling it back, and a COMMIT in what ran, a
    /// trigger's say, ends it and keeps what came before.</summary>
    internal const string TransactionEndedOnError =
        "dbmcp's transaction had ended before dbmcp could roll it back. SQL Server ends a transaction for some errors, " +
        "and so does a COMMIT or ROLLBACK in what ran, such as a trigger's. What ran may have been committed.";

    /// <summary>
    /// After a failure inside the call's own transaction: when that transaction has ended, the failure comes back with
    /// <see cref="TransactionEndedOnError"/>, because what ran may have been committed. Returns when the transaction is
    /// still open, or the session can't say; the caller rethrows, and closing the connection rolls back what is open.
    /// </summary>
    private static async Task ThrowIfEndedAsync(SqlTransaction transaction, SqlException failure, CancellationToken cancellationToken)
    {
        bool ended = transaction.Connection is not SqlConnection connection ||
                     await TransactionCountAsync(connection, transaction, cancellationToken).ConfigureAwait(false) == 0;
        if (ended)
        {
            throw new McpException($"{Describe(failure)}\n{TransactionEndedOnError}");
        }
    }

    /// <summary>@@TRANCOUNT in the call's transaction, or null when the session can't say: a batch that left SET NOEXEC,
    /// FMTONLY or SHOWPLAN on returns no count.</summary>
    private static async Task<int?> TransactionCountAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            await using var check = new SqlCommand("SELECT @@TRANCOUNT", connection, transaction);
            return await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int count ? count : null;
        }
        catch (SqlException)
        {
            return null;
        }
    }

    /// <summary>
    /// After a batch on a connection that isn't read-only: says whether it left a transaction open. Closing the
    /// unpooled connection ends the session and SQL Server rolls back whatever is open either way; this only reports
    /// it, and rolls it back first so the reply can say so.
    /// </summary>
    private static async Task<string?> CloseOutTransactionAsync(SqlConnection sql, ExecuteOptions options, CancellationToken cancellationToken)
    {
        object? count;
        try
        {
            await using var check = new SqlCommand("SELECT @@TRANCOUNT", sql) { CommandTimeout = options.TimeoutSeconds };
            count = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return "dbmcp couldn't read the session's state after the batch; closing the connection rolled back anything it left open.";
        }

        if (count is not int open)
        {
            // No row: SET NOEXEC ON (or FMTONLY) left on, so the check compiled but didn't run. Text: SET SHOWPLAN_ALL
            // left on, so it came back as its own plan.
            return "The session's state couldn't be read after the batch (it may have left SET NOEXEC, FMTONLY or SHOWPLAN on); " +
                   "closing the connection rolled back anything it left open.";
        }

        if (open == 0)
        {
            return null;
        }

        try
        {
            await using var rollback = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK", sql) { CommandTimeout = options.TimeoutSeconds };
            await rollback.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return "This batch left a transaction open; it was rolled back.";
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return "This batch left a transaction open; closing the connection rolled it back.";
        }
    }

    /// <summary>Collects PRINT output and informational messages (up to 20) while the batch runs.</summary>
    private static List<string> Listen(SqlConnection sql)
    {
        var messages = new List<string>();
        sql.InfoMessage += (_, e) =>
        {
            lock (messages)
            {
                foreach (SqlError error in e.Errors)
                {
                    if (messages.Count < 20)
                    {
                        messages.Add(error.Class > 0 ? $"Msg {error.Number}, Level {error.Class}: {error.Message}" : error.Message);
                    }
                }
            }
        };
        return messages;
    }

    private static void WriteMessages(OutputBuilder output, List<string> messages)
    {
        List<string> heard;
        lock (messages)
        {
            heard = [.. messages];
        }

        if (heard.Count == 0)
        {
            return;
        }

        CatalogReader.AppendLineOrNote(output, "Messages:", NoteWeight.Detail);
        foreach (string message in heard)
        {
            CatalogReader.AppendLineOrNote(output, "- " + message, NoteWeight.Detail);
        }
    }
}

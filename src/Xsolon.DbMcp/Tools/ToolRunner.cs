using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Sql;

namespace Xsolon.DbMcp.Tools;

/// <summary>
/// What each tool does, apart from the MCP plumbing in <see cref="DatabaseTools"/>. Every call runs the same way:
/// the settings' list of databases and the read check where they apply (before anything is opened), then a turn at
/// the gate, the database check, one new connection for the work, and a close. Errors come back as
/// <see cref="McpException"/>s whose message says what happened and what to do.
/// </summary>
internal sealed class ToolRunner
{
    internal static readonly IReadOnlyList<string> Kinds = ["table", "view", "procedure", "function", "sequence"];

    private readonly ConnectionRegistry _registry;
    private readonly ConnectionGate _gate;
    private readonly ResultFormatter _formatter;
    private readonly ILogger _logger;

    public ToolRunner(ConnectionRegistry registry, ConnectionGate gate, ResultFormatter formatter, ILogger<ToolRunner> logger)
    {
        _registry = registry;
        _gate = gate;
        _formatter = formatter;
        _logger = logger;
    }

    internal ToolRunner(ConnectionRegistry registry, ConnectionGate gate)
        : this(registry, gate, new ResultFormatter(registry.Limits), NullLogger<ToolRunner>.Instance)
    {
    }

    private LimitSettings Limits => _registry.Limits;

    public string ListConnections()
    {
        if (_registry.Connections.Count == 0)
        {
            return "No connections are configured.";
        }

        OutputBuilder output = _formatter.NewOutput();
        List<string[]> rows = _registry.Connections.Select(c => new[]
        {
            c.Name,
            c.EngineName,
            c.Target?.Server ?? "",
            c.Target is null ? "" : c.Target.Login ?? "(default)",
            c.Target is null ? "" : c.DefaultDatabase ?? "(none: pass database)",
            c.Target is null ? "" : c.AllowedDatabases is null ? "any" : string.Join(", ", c.AllowedDatabases),
            c.ReadOnly ? "yes" : "no",
            c.Description,
            c.IsAvailable ? "ok" : "unavailable: " + c.Problem,
        }.Select(ResultFormatter.EscapeCell).ToArray()).ToList();
        ResultFormatter.WriteTable(output, ["connection", "engine", "server", "login", "default database", "databases", "read-only", "description", "status"], rows, out _);
        return output.ToString();
    }

    public async Task<string> ListDatabasesAsync(string connection, CancellationToken cancellationToken)
    {
        RegisteredConnection cx = _registry.Get(connection);
        return await RunAsync(cx, null, Limits.CommandTimeoutSeconds, async (call, token) =>
        {
            IReadOnlyList<string> databases = await call.ReadDatabaseListAsync(fallback: null, token).ConfigureAwait(false);
            if (cx.AllowedDatabases is { } listed)
            {
                List<string> absent = listed.Where(d => !databases.Contains(d, cx.Engine!.DatabaseNameComparer)).ToList();
                if (databases.Count == 0)
                {
                    return $"Connection '{cx.Name}' reaches none of the databases its settings list, which are {ConnectionRegistry.Series(listed, "and")}.";
                }

                string unreached = absent.Count == 0 ? "" : $" It can't reach {ConnectionRegistry.Series(absent, "or")}.";
                return $"Connection '{cx.Name}' reaches {Count(databases.Count, "database", "databases")} of the {listed.Count} its settings list.{Own(cx)}{unreached}\n" +
                       string.Join("\n", databases.Select(d => "- " + d));
            }

            if (databases.Count == 0)
            {
                return $"Connection '{cx.Name}' reaches no database its login may connect to.";
            }

            return $"Connection '{cx.Name}' reaches {Count(databases.Count, "database", "databases")}.{Own(cx)}\n" +
                   string.Join("\n", databases.Select(d => "- " + d));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string Own(RegisteredConnection cx) => cx.DefaultDatabase is null ? "" : $" Its own database is {cx.DefaultDatabase}.";

    public async Task<string> ExecuteQueryAsync(string connection, string query, string? database, int? maxRows, int? maxCellLength, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        RegisteredConnection cx = ConnectionFor(connection, database);
        RequireText(query, "query");
        RefuseOnEveryConnection(cx, query, forExplainAnalyze: false);
        string sent = query;
        if (cx.ReadOnly)
        {
            // Refused before anything is opened, let alone sent.
            Classification classification = StatementClassifier.Classify(query, cx.Engine!.Dialect);
            if (!classification.IsRead)
            {
                throw new McpException(Refusal(cx, database, $"this query {classification.Reason}"));
            }

            // On Postgres a read is one statement, and only that statement goes: what the check read as white space
            // and comments after its ';' never reaches the server. The engine sends it as one statement of the
            // protocol, so a server that reads a second one in it refuses the text.
            if (cx.Engine.Dialect == SqlDialect.Postgres)
            {
                sent = query[..classification.StatementEnd];
            }
        }

        ExecuteOptions options = Options(maxRows, maxCellLength, timeoutSeconds);
        return await RunAsync(cx, database, options.TimeoutSeconds, async (call, token) =>
        {
            string? target = await call.ResolveDatabaseAsync(database, required: true, token).ConfigureAwait(false);
            await using DbConnection open = await call.OpenAsync(target, token).ConfigureAwait(false);
            return await call.Engine.ExecuteAsync(open, sent, cx.ReadOnly, options, _formatter, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ListSchemasAsync(string connection, string? database, CancellationToken cancellationToken)
    {
        RegisteredConnection cx = ConnectionFor(connection, database);
        return await RunListingAsync(cx, database, cx.Engine!.ListSchemas(), "schema", "schemas", cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ListObjectsAsync(string connection, string? database, string? schema, string? kind, string? nameLike, CancellationToken cancellationToken)
    {
        RegisteredConnection cx = ConnectionFor(connection, database);
        string? normalizedKind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
        if (normalizedKind is not null && !Kinds.Contains(normalizedKind))
        {
            throw new McpException($"kind '{kind}' is not one of: {string.Join(", ", Kinds)}");
        }

        SqlQuery query = cx.Engine!.ListObjects(Blank(schema), normalizedKind, Blank(nameLike), Limits.MaxRowsCeiling + 1);
        return await RunListingAsync(cx, database, query, "object", "objects", cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> DescribeObjectAsync(string connection, string objectName, string? database, CancellationToken cancellationToken)
    {
        RegisteredConnection cx = ConnectionFor(connection, database);
        ObjectName name = ObjectName.Parse(objectName);
        ExecuteOptions options = Options(Limits.MaxRowsCeiling, null, null);
        return await RunAsync(cx, database, options.TimeoutSeconds, async (call, token) =>
        {
            string? target = await call.ResolveDatabaseAsync(database, required: true, token).ConfigureAwait(false);
            await using DbConnection open = await call.OpenAsync(target, token).ConfigureAwait(false);
            return await call.Engine.DescribeObjectAsync(open, name, options, _formatter, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ExplainQueryAsync(string connection, string query, string? database, bool? analyze, CancellationToken cancellationToken)
    {
        RegisteredConnection cx = ConnectionFor(connection, database);
        RequireText(query, "query");
        Classification classification = StatementClassifier.Classify(query, cx.Engine!.Dialect);
        if (classification.IsEmpty)
        {
            throw new McpException("query holds no statement");
        }

        if (!classification.IsSingleStatement)
        {
            // A command's text goes as several statements, so EXPLAIN would plan the first and run the rest. Only the
            // statement goes, and on Postgres as one statement of the protocol, so a server that reads a second one in
            // it refuses the text.
            throw new McpException("explain_query takes one statement, and this text holds more than one. Nothing was sent.");
        }

        bool run = analyze == true;
        RefuseOnEveryConnection(cx, query, forExplainAnalyze: run);
        if (run && cx.ReadOnly && !classification.IsRead)
        {
            throw new McpException(Refusal(cx, database, $"with analyze the statement runs, and it {classification.Reason}"));
        }

        string statement = query[..classification.StatementEnd].TrimEnd();
        ExecuteOptions options = Options(null, null, null);
        return await RunAsync(cx, database, options.TimeoutSeconds, async (call, token) =>
        {
            string? target = await call.ResolveDatabaseAsync(database, required: true, token).ConfigureAwait(false);
            await using DbConnection open = await call.OpenAsync(target, token).ConfigureAwait(false);
            return await call.Engine.ExplainAsync(open, statement, run, cx.ReadOnly, options, _formatter, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> RunListingAsync(RegisteredConnection cx, string? database, SqlQuery query, string one, string many, CancellationToken cancellationToken)
    {
        ExecuteOptions options = Options(Limits.MaxRowsCeiling, null, null);
        return await RunAsync(cx, database, options.TimeoutSeconds, async (call, token) =>
        {
            string? target = await call.ResolveDatabaseAsync(database, required: true, token).ConfigureAwait(false);
            await using DbConnection open = await call.OpenAsync(target, token).ConfigureAwait(false);
            await using DbCommand command = call.Engine.CreateCommand(open, query, options.TimeoutSeconds);
            await using DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            (string[] headers, List<string[]> rows) = await ResultFormatter.ReadAllAsync(reader, options.MaxRows + 1, options.MaxCellLength, token, nullAs: "").ConfigureAwait(false);
            string where = target is null ? "" : $" in {target}";
            if (rows.Count == 0)
            {
                return $"No {many}{where}.";
            }

            bool more = rows.Count > options.MaxRows;
            if (more)
            {
                rows.RemoveAt(rows.Count - 1);
            }

            OutputBuilder output = _formatter.NewOutput();
            output.TryAppendLine(more
                ? $"First {Count(rows.Count, one, many)}{where}; narrow with schema, kind or nameLike."
                : $"{Count(rows.Count, one, many)}{where}:");
            ResultFormatter.WriteTable(output, headers, rows, out int written);
            if (output.IsFull)
            {
                output.AppendNote($"Output stopped at {Limits.MaxOutputCharsText} characters after {written} of {rows.Count}; narrow with schema, kind or nameLike.");
            }

            return output.ToString();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A turn at the gate within the call's budget, with every failure said for an agent. The budget covers the wait
    /// for the gate, connecting and the statement, and a timeout says which of them it was.
    /// </summary>
    private async Task<string> RunAsync(RegisteredConnection cx, string? database, int commandTimeoutSeconds, Func<Call, CancellationToken, Task<string>> body, CancellationToken requestToken)
    {
        IDbEngine engine = cx.Engine!;
        int budgetSeconds = Limits.CallBudgetSeconds(commandTimeoutSeconds);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        budget.CancelAfter(TimeSpan.FromSeconds(budgetSeconds));
        var state = new CallState();
        var call = new Call(this, cx, state);
        string key = engine.GateKey(cx.Name, cx.ConnectionString!, Blank(database) ?? cx.DefaultDatabase);
        try
        {
            return await _gate.RunAsync(key, state, token => body(call, token), budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (requestToken.IsCancellationRequested)
        {
            // The client cancelled the call. SqlClient reports a cancelled command as a SqlException, which goes to
            // the SDK as the cancellation it is, not as an error.
            throw new OperationCanceledException("the client cancelled the call", ex, requestToken);
        }
        catch (McpException)
        {
            // Said already, even when the budget ran out as it was said: such a message can say that what ran may
            // have been committed, which the timeout would contradict.
            throw;
        }
        catch (Exception) when (budget.IsCancellationRequested)
        {
            // The budget ran out. Npgsql reports the cancelled command as an OperationCanceledException, and SqlClient
            // as a SqlException ("Operation cancelled by user"): either way it is this timeout.
            throw new McpException(TimeoutMessage(cx, database, state.Phase, budgetSeconds));
        }
        catch (ConnectFailedException ex)
        {
            string? hint = LoginHint(engine, ex.InnerException, cx.ConnectionString!);
            throw new McpException(hint is null ? ex.Message : $"{ex.Message}\n{hint}");
        }
        catch (Exception ex) when (engine.IsCommandTimeout(ex))
        {
            throw new McpException(
                $"the statement ran past its {commandTimeoutSeconds} s timeout and was cancelled; a transaction it held was rolled back. " +
                $"Pass timeoutSeconds, up to {Limits.CommandTimeoutCeilingSeconds}, for a longer statement.");
        }
        catch (DbException ex)
        {
            throw new McpException(engine.DescribeFailure(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "dbmcp: unexpected failure on connection {Connection}", cx.Name);
            throw new McpException($"dbmcp failed unexpectedly ({ex.GetType().Name}): {ex.Message}");
        }
    }

    /// <summary>
    /// For a login refused for its password: what the configured string's password may have lost to an unquoted ';'.
    /// The string the call opened with was rebuilt by the provider, so only the configured one shows whether the
    /// password was quoted. Null when there is nothing to add, or should explaining fail.
    /// </summary>
    private static string? LoginHint(IDbEngine engine, Exception? failure, string configured)
    {
        if (failure is null)
        {
            return null;
        }

        try
        {
            return engine.ExplainLoginFailure(failure, configured);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private string TimeoutMessage(RegisteredConnection cx, string? database, CallPhase phase, int seconds) => phase switch
    {
        CallPhase.Waiting when cx.Engine!.Dialect == SqlDialect.Postgres =>
            $"timed out after {seconds} s waiting for this session's other call on the same login ({cx.Display}) to finish. " +
            "Calls on one Postgres login run one at a time, whatever their database. Nothing was sent.",
        CallPhase.Waiting =>
            $"timed out after {seconds} s waiting for this session's other call on the same connection and database " +
            $"({cx.Display}{((Blank(database) ?? cx.DefaultDatabase) is string db ? $", database {db}" : "")}) to finish. Nothing was sent.",
        CallPhase.Connecting =>
            $"timed out after {seconds} s connecting to {cx.Display}. Nothing was sent.",
        _ =>
            $"the call ran past its {seconds} s budget and was cancelled; a transaction it held was rolled back. " +
            $"Pass timeoutSeconds, up to {Limits.CommandTimeoutCeilingSeconds}, for a longer statement.",
    };

    private ExecuteOptions Options(int? maxRows, int? maxCellLength, int? timeoutSeconds) => new(
        Math.Clamp(maxRows ?? Limits.MaxRows, 1, Limits.MaxRowsCeiling),
        Math.Clamp(maxCellLength ?? Limits.MaxCellLength, 1, Limits.CellLengthCeiling),
        Math.Clamp(timeoutSeconds ?? Limits.CommandTimeoutSeconds, 1, Limits.CommandTimeoutCeilingSeconds));

    /// <summary>
    /// The connection, once its settings let it reach the database the call names. A connection whose settings list
    /// databases refuses any other, and refuses a call without one when its string names none, before anything is
    /// opened.
    /// </summary>
    private RegisteredConnection ConnectionFor(string connection, string? database)
    {
        RegisteredConnection cx = _registry.Get(connection);
        RefuseUnlistedDatabase(cx, database);
        return cx;
    }

    /// <summary>Throws when the settings don't let the connection reach this database, or, given none, when the
    /// connection has no database of its own and the provider would choose one.</summary>
    private static void RefuseUnlistedDatabase(RegisteredConnection cx, string? database)
    {
        if (cx.AllowedDatabases is not { } listed)
        {
            return;
        }

        string? wanted = Blank(database);
        if (wanted is null)
        {
            if (cx.DefaultDatabase is null)
            {
                throw new McpException(NoOwnDatabase(cx, listed));
            }

            return;
        }

        if (!cx.Allows(wanted))
        {
            throw new McpException(
                $"Refused, and nothing was sent. Connection '{cx.Name}' may reach only the databases its settings list, " +
                $"and '{wanted}' isn't one of them. It may reach {ConnectionRegistry.Series(listed, "and")}.");
        }
    }

    private static string NoOwnDatabase(RegisteredConnection cx, IReadOnlyList<string> databases) =>
        $"connection '{cx.Name}' names no database of its own: pass database, one of: {(databases.Count == 0 ? "(none)" : string.Join(", ", databases))}.";

    internal static string Refusal(RegisteredConnection cx, string? database, string why) =>
        $"Refused, and nothing was sent: connection '{cx.Name}'{(string.IsNullOrWhiteSpace(database) ? "" : $" (database {database.Trim()})")} " +
        $"is read-only by its settings, and {why}. {StatementClassifier.ReadRule(cx.Engine!.Dialect)} " +
        "describe_object reads a definition, and explain_query without analyze shows a plan.";

    /// <summary>What no connection runs, whatever its policy (T-SQL's SET PARSEONLY): refused before anything is
    /// opened.</summary>
    private static void RefuseOnEveryConnection(RegisteredConnection cx, string query, bool forExplainAnalyze)
    {
        string? refusal = StatementClassifier.Refusal(query, cx.Engine!.Dialect, forExplainAnalyze);
        if (refusal is not null)
        {
            throw new McpException($"Refused on connection '{cx.Name}': {refusal}.");
        }
    }

    private static void RequireText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpException($"{name} is empty");
        }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

    /// <summary>One tool call's connection work, inside its turn at the gate.</summary>
    private sealed class Call
    {
        private readonly ToolRunner _runner;
        private readonly CallState _state;

        public Call(ToolRunner runner, RegisteredConnection connection, CallState state)
        {
            _runner = runner;
            Connection = connection;
            _state = state;
        }

        public RegisteredConnection Connection { get; }

        public IDbEngine Engine => Connection.Engine!;

        private LimitSettings Limits => _runner.Limits;

        public async Task<DbConnection> OpenAsync(string? database, CancellationToken cancellationToken)
        {
            // The last guard, whatever chose the database. A connection whose settings list databases never opens one
            // off the list, nor lets the provider choose (the login's default database on SQL Server, the one named
            // after the user on Postgres).
            RefuseUnlistedDatabase(Connection, Blank(database) ?? Connection.DefaultDatabase);
            string target = database is null ? Connection.Display : $"{Connection.Display}, database {database}";
            string connectionString;
            try
            {
                connectionString = Engine.BuildConnectionString(Connection.ConnectionString!, database, Connection.ReadOnly, Limits);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw ConnectionGate.Refused(target, ex);
            }

            return await _runner._gate.OpenAsync(Engine, connectionString, target, _state, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads the list of databases afresh and caches it. It is read through the connection's own database; when
        /// that can't be opened (a restore, say) and the call names another, through that one instead. A connection
        /// whose settings list databases keeps only the listed ones, and reads the list through a listed database.
        /// </summary>
        public async Task<IReadOnlyList<string>> ReadDatabaseListAsync(string? fallback, CancellationToken cancellationToken)
        {
            string? via = Connection.AllowedDatabases is { } listed
                ? Connection.DefaultDatabase ?? listed[0]
                : Engine.DatabaseForListing(Connection.ConnectionString!);
            IReadOnlyList<string> list;
            try
            {
                list = await ReadThroughAsync(via, cancellationToken).ConfigureAwait(false);
            }
            catch (ConnectFailedException) when (fallback is not null && !Engine.DatabaseNameComparer.Equals(fallback, via ?? ""))
            {
                list = await ReadThroughAsync(fallback, cancellationToken).ConfigureAwait(false);
            }

            if (Connection.AllowedDatabases is not null)
            {
                list = list.Where(Connection.Allows).ToList();
            }

            Connection.Databases.Store(list);
            return list;
        }

        /// <summary>
        /// The database a call works in. The connection's own needs no check. Any other must be one the connection
        /// reaches: the cached list first, then one refresh, then a refusal that names the list. So a typo never
        /// opens a connection to a database that isn't there.
        /// </summary>
        public async Task<string?> ResolveDatabaseAsync(string? requested, bool required, CancellationToken cancellationToken)
        {
            string? own = Connection.DefaultDatabase;
            string? wanted = Blank(requested);
            if (wanted is null)
            {
                if (own is not null || !required)
                {
                    return own;
                }

                IReadOnlyList<string> all = await ReadDatabaseListAsync(null, cancellationToken).ConfigureAwait(false);
                throw new McpException(NoOwnDatabase(Connection, all));
            }

            if (own is not null && Engine.DatabaseNameComparer.Equals(wanted, own))
            {
                return own;
            }

            if (Connection.Databases.TryGetFresh(out IReadOnlyList<string> cached) && Find(cached, wanted) is string hit)
            {
                return hit;
            }

            IReadOnlyList<string> fresh = await ReadDatabaseListAsync(wanted, cancellationToken).ConfigureAwait(false);
            return Find(fresh, wanted)
                ?? throw new McpException($"connection '{Connection.Name}' reaches no database named '{wanted}'. Its databases: {Join(fresh)}.");
        }

        private async Task<IReadOnlyList<string>> ReadThroughAsync(string? database, CancellationToken cancellationToken)
        {
            await using DbConnection open = await OpenAsync(database, cancellationToken).ConfigureAwait(false);
            return await Engine.ListDatabasesAsync(open, Limits.CommandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        }

        private string? Find(IReadOnlyList<string> list, string name) =>
            list.FirstOrDefault(d => Engine.DatabaseNameComparer.Equals(d, name));

        private static string Join(IReadOnlyList<string> list) => list.Count == 0 ? "(none)" : string.Join(", ", list);
    }
}

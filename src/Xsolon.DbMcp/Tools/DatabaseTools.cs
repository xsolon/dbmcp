using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Xsolon.DbMcp.Tools;

/// <summary>
/// The 7 tools. Registered per class in Program (never by assembly scan), and pinned by name and annotation in
/// ToolRegistrationTests. All four annotations are set on every tool: the SDK defaults Destructive and OpenWorld to
/// true.
/// </summary>
/// <remarks>
/// A tool returns its text, or an error result whose text says what happened and what to do. Expected errors (a
/// refusal, an unknown database, a database error) are results, not exceptions: thrown, the SDK would prefix them and
/// write each one to stderr with a stack trace, and Claude Code's log would fill with routine refusals. Arguments that
/// wouldn't bind to these methods never reach them: <see cref="ArgumentCheck"/> answers them first.
/// </remarks>
[McpServerToolType]
internal sealed class DatabaseTools
{
    private const string ConnectionParameter = "A connection name, from list_connections.";
    private const string DatabaseParameter = "A database from list_databases. Defaults to the connection's own database.";

    private readonly ToolRunner _runner;

    public DatabaseTools(ToolRunner runner)
    {
        _runner = runner;
    }

    [McpServerTool(Name = "list_connections", Title = "List database connections", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Lists this server's database connections: name, engine, server, login, default database, the databases its " +
        "settings let it reach (any, or a list), whether its settings mark it read-only, its description, and why it is " +
        "unavailable if it is. Opens no connection.")]
    public Task<CallToolResult> ListConnections() =>
        Run(() => Task.FromResult(_runner.ListConnections()));

    [McpServerTool(Name = "list_databases", Title = "List databases", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Lists every database the connection's login can reach. When the connection's settings list databases, it " +
        "lists only those, and only the ones that exist. Pass one of them as database to the other tools.")]
    public Task<CallToolResult> ListDatabases(
        [Description(ConnectionParameter)] string connection,
        CancellationToken cancellationToken = default) =>
        Run(() => _runner.ListDatabasesAsync(connection, cancellationToken));

    [McpServerTool(Name = "execute_query", Title = "Run SQL", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Runs SQL on a connection and returns every result set as a Markdown table, with the rows affected. Each call opens " +
        "its own database connection and closes it, so session state (temp tables, SET, an open transaction) does not " +
        "carry over between calls, and a transaction the SQL leaves open is rolled back. On a read-only connection only " +
        "a read runs (one statement on Postgres, a batch of reads on SQL Server), inside a transaction that is rolled " +
        "back; anything else is refused before it is sent. On any other connection the SQL runs with the login's own " +
        "rights: what it may change is what the login may change, production included. Rows past maxRows are read and " +
        "dropped, so add LIMIT or TOP to a big query.")]
    public Task<CallToolResult> ExecuteQuery(
        [Description(ConnectionParameter)] string connection,
        [Description("The SQL to run. Several statements may run in one call, except on a read-only Postgres connection.")] string query,
        [Description(DatabaseParameter)] string? database = null,
        [Description("Rows shown per result set (the server's default, normally 200; at most its ceiling, normally 5000).")] int? maxRows = null,
        [Description("Characters shown per value before it is cut with … (normally 500).")] int? maxCellLength = null,
        [Description("Seconds the statement may run (normally 90; at most the ceiling, normally 600). A call past 120 s moves to the background in Claude Code.")] int? timeoutSeconds = null,
        CancellationToken cancellationToken = default) =>
        Run(() => _runner.ExecuteQueryAsync(connection, query, database, maxRows, maxCellLength, timeoutSeconds, cancellationToken));

    [McpServerTool(Name = "list_schemas", Title = "List schemas", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Lists the schemas in a database, without the system schemas.")]
    public Task<CallToolResult> ListSchemas(
        [Description(ConnectionParameter)] string connection,
        [Description(DatabaseParameter)] string? database = null,
        CancellationToken cancellationToken = default) =>
        Run(() => _runner.ListSchemasAsync(connection, database, cancellationToken));

    [McpServerTool(Name = "list_objects", Title = "List tables, views and routines", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Lists tables, views, procedures, functions and sequences with their schema and kind, outside the system " +
        "schemas unless schema names one.")]
    public Task<CallToolResult> ListObjects(
        [Description(ConnectionParameter)] string connection,
        [Description(DatabaseParameter)] string? database = null,
        [Description("Only this schema.")] string? schema = null,
        [Description("Only this kind: table, view, procedure, function or sequence.")] string? kind = null,
        [Description("Only names like this: a LIKE pattern, % for any text and _ for one character, ignoring case on Postgres.")] string? nameLike = null,
        CancellationToken cancellationToken = default) =>
        Run(() => _runner.ListObjectsAsync(connection, database, schema, kind, nameLike, cancellationToken));

    [McpServerTool(Name = "describe_object", Title = "Describe a table, view or routine", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Describes a table or view (columns with type, nullability and default; keys, constraints, indexes, foreign keys " +
        "and what references it; a view's definition), a procedure or function (parameters, result, definition), or a " +
        "sequence.")]
    public Task<CallToolResult> DescribeObject(
        [Description(ConnectionParameter)] string connection,
        [Description("schema.name, for example public.orders. A bare name works when only one schema has it.")] string objectName,
        [Description(DatabaseParameter)] string? database = null,
        CancellationToken cancellationToken = default) =>
        Run(() => _runner.DescribeObjectAsync(connection, objectName, database, cancellationToken));

    [McpServerTool(Name = "explain_query", Title = "Show a query plan", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Shows the plan for one statement. Without analyze nothing runs. With analyze the statement runs inside a " +
        "transaction that is rolled back, and the plan shows real row counts and timings; on a read-only connection it " +
        "must then be a read, and on SQL Server a SELECT, INSERT, UPDATE, DELETE or MERGE without EXEC. The rollback " +
        "can't undo what runs outside that transaction, such as a sequence's next value. Text with more than one " +
        "statement is refused.")]
    public Task<CallToolResult> ExplainQuery(
        [Description(ConnectionParameter)] string connection,
        [Description("One statement.")] string query,
        [Description(DatabaseParameter)] string? database = null,
        [Description("Run the statement (rolled back) for real row counts and timings.")] bool? analyze = null,
        CancellationToken cancellationToken = default) =>
        Run(() => _runner.ExplainQueryAsync(connection, query, database, analyze, cancellationToken));

    /// <summary>The tool's text, or an error result with the <see cref="McpException"/>'s message. Anything else (a
    /// bug, a cancellation) goes to the SDK as it is.</summary>
    internal static async Task<CallToolResult> Run(Func<Task<string>> work)
    {
        try
        {
            return Result(await work().ConfigureAwait(false), isError: false);
        }
        catch (McpException ex) when (ex is not McpProtocolException)
        {
            return Result(ex.Message, isError: true);
        }
    }

    /// <summary>An error result with this text.</summary>
    internal static CallToolResult Error(string text) => Result(text, isError: true);

    private static CallToolResult Result(string text, bool isError) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        IsError = isError ? true : null,
    };
}

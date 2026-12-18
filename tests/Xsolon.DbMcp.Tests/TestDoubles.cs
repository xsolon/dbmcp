using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Sql;
using Xsolon.DbMcp.Tools;

namespace Xsolon.DbMcp.Tests;

/// <summary>A failure to open that the fake engine calls transient (Postgres' 53300, say).</summary>
internal sealed class FakeTransientException : Exception
{
    public FakeTransientException() : base("too many connections for role \"dev_test\"") { }
}

/// <summary>A provider's error, as SqlClient reports a command or an open that its token cancelled.</summary>
internal sealed class FakeDbException : System.Data.Common.DbException
{
    public FakeDbException() : base("A severe error occurred on the current command. Operation cancelled by user.") { }

    public FakeDbException(string message) : base(message) { }
}

/// <summary>
/// An engine with no database behind it. Connection strings look like <c>server=s;user=u;database=d</c>; the gate key
/// is the user, as Postgres' is the login. Every connection opened and every statement run is recorded.
/// </summary>
internal sealed class FakeEngine : IDbEngine
{
    /// <param name="engine">The engine name it stands in for, as settings name it.</param>
    /// <param name="dialect">The dialect the read check applies to its connections.</param>
    public FakeEngine(string engine = "postgres", SqlDialect dialect = SqlDialect.Postgres)
    {
        Engine = engine;
        Dialect = dialect;
    }

    public string Engine { get; }

    public SqlDialect Dialect { get; }

    /// <summary>Exact, as on Postgres, unless a test gives SQL Server's.</summary>
    public StringComparer DatabaseNameComparer { get; init; } = StringComparer.Ordinal;

    /// <summary>What opening a connection to a database does. Default: succeeds.</summary>
    public Func<string?, CancellationToken, Task> OnOpen { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>The databases the login reaches, given the database the list is read through.</summary>
    public Func<string?, IReadOnlyList<string>> Databases { get; set; } = _ => ["app", "app_test"];

    /// <summary>What running a statement does. Default: returns at once.</summary>
    public Func<string, CancellationToken, Task> OnExecute { get; set; } = (_, _) => Task.CompletedTask;

    public ConcurrentQueue<string?> OpenAttempts { get; } = new();

    public ConcurrentQueue<string> Executed { get; } = new();

    public ConcurrentQueue<bool> ExecutedReadOnly { get; } = new();

    public int ListCalls;

    public int CreateConnectionCalls;

    public int Disposed;

    public ConnectionTarget Describe(string configured)
    {
        Dictionary<string, string> parts = Parse(configured);
        return new ConnectionTarget(parts.GetValueOrDefault("server", "fake"), parts.GetValueOrDefault("user"), parts.GetValueOrDefault("database"));
    }

    public string ExplainParseFailure(string configured) => "the fake engine takes server=...;user=...;database=...";

    /// <summary>What a failed login adds, given the failure and the configured string. Default: nothing.</summary>
    public Func<Exception, string, string?> LoginFailure { get; set; } = (_, _) => null;

    public string? ExplainRepeatedKeyword(string configured) => null;

    /// <summary>The registry's check of the string at startup. Default: the provider takes it.</summary>
    public Func<string, string?> Refusal { get; set; } = _ => null;

    /// <summary>What creating a connection throws, given the string a call built. Default: nothing.</summary>
    public Func<string, Exception?> CreateFailure { get; set; } = _ => null;

    public string? ExplainRefusal(string configured, bool readOnly, LimitSettings limits) => Refusal(configured);

    public string? ExplainLoginFailure(Exception exception, string configured) => LoginFailure(exception, configured);

    public string BuildConnectionString(string configured, string? database, bool readOnly, LimitSettings limits)
    {
        Dictionary<string, string> parts = Parse(configured);
        if (database is not null)
        {
            parts["database"] = database;
        }

        return string.Join(";", parts.Select(p => $"{p.Key}={p.Value}"));
    }

    public string? DatabaseForListing(string configured) => Describe(configured).Database ?? "postgres";

    public string GateKey(string connection, string configured, string? database) => "fake|" + Describe(configured).Login;

    public bool IsTransientConnectFailure(Exception exception) => exception is FakeTransientException;

    public bool IsCommandTimeout(Exception exception) => exception is TimeoutException;

    public string DescribeFailure(Exception exception) => exception.Message;

    public string? ExplainConnectFailure(Exception exception, int attempts, TimeSpan waited) =>
        exception is FakeTransientException ? $"The role's connection limit is reached (tried {attempts} times)." : null;

    /// <summary>The connect timeout each attempt opened with, or null when its string had none.</summary>
    public ConcurrentQueue<int?> ConnectTimeouts { get; } = new();

    public string LimitConnectTimeout(string connectionString, int seconds)
    {
        Dictionary<string, string> parts = Parse(connectionString);
        if (!parts.TryGetValue("timeout", out string? current) || int.Parse(current, System.Globalization.CultureInfo.InvariantCulture) > seconds)
        {
            parts["timeout"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return string.Join(";", parts.Select(p => $"{p.Key}={p.Value}"));
    }

    public DbConnection CreateConnection(string connectionString)
    {
        ConnectTimeouts.Enqueue(Parse(connectionString).TryGetValue("timeout", out string? timeout)
            ? int.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture)
            : null);
        Interlocked.Increment(ref CreateConnectionCalls);
        if (CreateFailure(connectionString) is Exception failure)
        {
            throw failure;
        }

        string? database = Parse(connectionString).GetValueOrDefault("database");
        return new FakeConnection(
            connectionString,
            async token =>
            {
                OpenAttempts.Enqueue(database);
                await OnOpen(database, token).ConfigureAwait(false);
            },
            () => Interlocked.Increment(ref Disposed));
    }

    public Task<IReadOnlyList<string>> ListDatabasesAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref ListCalls);
        return Task.FromResult(Databases(Parse(connection.ConnectionString).GetValueOrDefault("database")));
    }

    public SqlQuery ListSchemas() => new("schemas", []);

    public SqlQuery ListObjects(string? schema, string? kind, string? nameLike, int limit) =>
        new("objects", [new SqlArgument("schema", schema), new SqlArgument("kind", kind), new SqlArgument("name_like", nameLike)]);

    public DbCommand CreateCommand(DbConnection connection, SqlQuery query, int timeoutSeconds) =>
        throw new NotSupportedException("the fake engine runs no catalog queries");

    public async Task<string> ExecuteAsync(DbConnection connection, string query, bool readOnly, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        Executed.Enqueue(query);
        ExecutedReadOnly.Enqueue(readOnly);
        await OnExecute(query, cancellationToken).ConfigureAwait(false);
        return "ran: " + query;
    }

    public Task<string> ExplainAsync(DbConnection connection, string statement, bool analyze, bool readOnly, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken)
    {
        Executed.Enqueue((analyze ? "EXPLAIN ANALYZE " : "EXPLAIN ") + statement);
        ExecutedReadOnly.Enqueue(readOnly);
        return Task.FromResult("plan for: " + statement);
    }

    public Task<string> DescribeObjectAsync(DbConnection connection, ObjectName name, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken) =>
        Task.FromResult("described: " + name);

    /// <summary>What dbmcp check finds, given the database the session is in. Default: a login that can't write.</summary>
    public Func<string?, LoginReport> Login { get; set; } = database => new LoginReport("Fake 1.0", "fake_user", database ?? "fake_default", false, [], []);

    public Task<LoginReport> CheckLoginAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken) =>
        Task.FromResult(Login(Parse(connection.ConnectionString).GetValueOrDefault("database")));

    private static Dictionary<string, string> Parse(string connectionString) =>
        connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0].Trim(), p => p.Length > 1 ? p[1].Trim() : "", StringComparer.OrdinalIgnoreCase);
}

internal sealed class FakeConnection : DbConnection
{
    private readonly Func<CancellationToken, Task> _open;
    private readonly Action _disposed;
    private ConnectionState _state = ConnectionState.Closed;

    public FakeConnection(string connectionString, Func<CancellationToken, Task> open, Action disposed)
    {
        ConnectionString = connectionString;
        _open = open;
        _disposed = disposed;
    }

    public override ValueTask DisposeAsync()
    {
        _disposed();
        return base.DisposeAsync();
    }

    [AllowNull]
    public override string ConnectionString { get; set; }

    public override string Database => "";

    public override string DataSource => "fake";

    public override string ServerVersion => "0";

    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close() => _state = ConnectionState.Closed;

    public override void Open() => OpenAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        await _open(cancellationToken).ConfigureAwait(false);
        _state = ConnectionState.Open;
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}

/// <summary>Builds settings, a registry and a runner around a <see cref="FakeEngine"/>.</summary>
internal static class Fixtures
{
    public static string Settings(params (string Name, string ConnectionString, bool ReadOnly)[] connections) =>
        SettingsFor("postgres", connections);

    public static string SettingsFor(string engine, params (string Name, string ConnectionString, bool ReadOnly)[] connections) =>
        "{ \"Connections\": {" +
        string.Join(",", connections.Select(c =>
            $"\"{c.Name}\": {{ \"Engine\": \"{engine}\", \"ConnectionString\": \"{c.ConnectionString}\", \"ReadOnly\": {(c.ReadOnly ? "true" : "false")}, \"Description\": \"{c.Name} for tests\" }}")) +
        "} }";

    public static DbMcpSettings Parse(string json, IDictionary<string, string>? environment = null) =>
        DbMcpSettings.Parse(json, name => environment is not null && environment.TryGetValue(name, out string? value) ? value : null);

    public static (ToolRunner Runner, FakeEngine Engine, ConnectionRegistry Registry) Runner(
        string json,
        Action<LimitSettings>? limits = null,
        Func<DateTimeOffset>? clock = null,
        FakeEngine? engine = null)
    {
        DbMcpSettings settings = Parse(json);
        limits?.Invoke(settings.Limits);
        engine ??= new FakeEngine();
        var registry = new ConnectionRegistry(settings, [engine], clock ?? (() => DateTimeOffset.UtcNow));
        var gate = new ConnectionGate((_, _) => Task.CompletedTask);
        return (new ToolRunner(registry, gate), engine, registry);
    }
}

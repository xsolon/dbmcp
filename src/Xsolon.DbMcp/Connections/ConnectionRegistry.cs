using System;
using System.Collections.Generic;
using System.Linq;
using ModelContextProtocol;
using Xsolon.DbMcp.Configuration;

namespace Xsolon.DbMcp.Connections;

/// <summary>A connection the server knows: usable, or unavailable with the reason.</summary>
internal sealed class RegisteredConnection
{
    public RegisteredConnection(ConnectionSettings settings, IDbEngine? engine, ConnectionTarget? target, string? problem, Func<DateTimeOffset> clock)
    {
        Name = settings.Name;
        EngineName = settings.Engine;
        Description = settings.Description;
        ReadOnly = settings.ReadOnly;
        ConnectionString = problem is null ? settings.ConnectionString : null;
        Engine = problem is null ? engine : null;
        Target = problem is null ? target : null;
        Problem = problem;
        Databases = new DatabaseListCache(clock);
    }

    public string Name { get; }

    public string EngineName { get; }

    public string Description { get; }

    public bool ReadOnly { get; }

    /// <summary>The configured string: from the settings file, or the environment. Never shown.</summary>
    public string? ConnectionString { get; }

    public IDbEngine? Engine { get; }

    public ConnectionTarget? Target { get; }

    public string? Problem { get; }

    public bool IsAvailable => Problem is null;

    public string? DefaultDatabase => Target?.Database;

    public DatabaseListCache Databases { get; }

    /// <summary>"server as login", for messages.</summary>
    public string Display => Target is null
        ? Name
        : Target.Login is null ? $"{Target.Server} (connection '{Name}')" : $"{Target.Server} as {Target.Login} (connection '{Name}')";
}

/// <summary>The configured connections, by name.</summary>
internal sealed class ConnectionRegistry
{
    private readonly Dictionary<string, RegisteredConnection> _byName;

    public ConnectionRegistry(DbMcpSettings settings, IEnumerable<IDbEngine> engines)
        : this(settings, engines, () => DateTimeOffset.UtcNow)
    {
    }

    internal ConnectionRegistry(DbMcpSettings settings, IEnumerable<IDbEngine> engines, Func<DateTimeOffset> clock)
    {
        Dictionary<string, IDbEngine> engineByName = engines.ToDictionary(e => e.Engine, StringComparer.Ordinal);
        Limits = settings.Limits;
        var all = new List<RegisteredConnection>();
        foreach (ConnectionSettings connection in settings.Connections)
        {
            string? problem = connection.Problem;
            IDbEngine? engine = null;
            ConnectionTarget? target = null;
            if (problem is null && !engineByName.TryGetValue(connection.Engine, out engine))
            {
                problem = $"this build of dbmcp has no {connection.Engine} engine";
            }

            if (problem is null && engine is not null)
            {
                try
                {
                    target = engine.Describe(connection.ConnectionString!);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A bad string costs its connection, never the server. The provider's message is never shown:
                    // its parser quotes everything before a pair's '=' as the keyword, and in a pasted URI, or after a
                    // password with an unquoted ';', that text is the password. The engine says what is wrong without
                    // quoting the string.
                    problem = "its connection string doesn't parse: " + ExplainParseFailure(engine, connection.ConnectionString!);
                }

                if (problem is null && ExplainRepeatedKeyword(engine, connection.ConnectionString!) is string repeated)
                {
                    // Both providers keep a repeated keyword's last value. After a password with an unquoted ';' that
                    // value is the rest of the password, so the connection shows no server, login or database.
                    problem = repeated;
                    target = null;
                }
            }

            all.Add(new RegisteredConnection(connection, engine, target, problem, clock));
        }

        Connections = all;
        _byName = all.GroupBy(c => c.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    public IReadOnlyList<RegisteredConnection> Connections { get; }

    public LimitSettings Limits { get; }

    /// <summary>The engine's reason, or a fixed one should explaining fail. Never an exception's message.</summary>
    private static string ExplainParseFailure(IDbEngine engine, string configured)
    {
        try
        {
            return engine.ExplainParseFailure(configured);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ConnectionStringDiagnosis.NotPairs;
        }
    }

    /// <summary>The engine's reason for a keyword set twice, or null. Should the check itself fail, the connection is
    /// served as the provider parsed it.</summary>
    private static string? ExplainRepeatedKeyword(IDbEngine engine, string configured)
    {
        try
        {
            return engine.ExplainRepeatedKeyword(configured);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The usable connection with this name; otherwise an error that says what to do.</summary>
    public RegisteredConnection Get(string? name)
    {
        string names = Connections.Count == 0 ? "none" : string.Join(", ", Connections.Select(c => c.Name));
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new McpException($"connection is required: one of {names} (list_connections describes them)");
        }

        if (!_byName.TryGetValue(name.Trim(), out RegisteredConnection? connection))
        {
            throw new McpException($"unknown connection '{name}'. The connections are: {names} (list_connections describes them).");
        }

        if (!connection.IsAvailable)
        {
            // A reason may end in its own question mark ("Did you mean 'Username'?").
            string end = connection.Problem!.EndsWith('?') ? "" : ".";
            throw new McpException($"connection '{connection.Name}' is unavailable: {connection.Problem}{end}");
        }

        return connection;
    }

    /// <summary>One stderr line at startup: what the server serves, and what it can't.</summary>
    public string StartupSummary(string version)
    {
        List<RegisteredConnection> available = Connections.Where(c => c.IsAvailable).ToList();
        List<RegisteredConnection> unavailable = Connections.Where(c => !c.IsAvailable).ToList();
        string line = $"dbmcp {version}: {available.Count} connection(s)";
        if (available.Count > 0)
        {
            line += " (" + string.Join(", ", available.Select(c => c.ReadOnly ? c.Name + ", read-only" : c.Name)) + ")";
        }

        if (unavailable.Count > 0)
        {
            line += "; unavailable: " + string.Join("; ", unavailable.Select(c => $"{c.Name}: {c.Problem}"));
        }

        return line;
    }
}

/// <summary>
/// A connection's list of databases, cached for five minutes. A database argument must be one this list holds: a miss
/// refreshes it once, and a miss after that is rejected with the list, so a typo never opens a connection to a
/// database that isn't there.
/// </summary>
internal sealed class DatabaseListCache
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly Func<DateTimeOffset> _clock;
    private readonly object _lock = new();
    private IReadOnlyList<string>? _list;
    private DateTimeOffset _storedAt;

    public DatabaseListCache(Func<DateTimeOffset> clock)
    {
        _clock = clock;
    }

    public bool TryGetFresh(out IReadOnlyList<string> list)
    {
        lock (_lock)
        {
            if (_list is not null && _clock() - _storedAt < Lifetime)
            {
                list = _list;
                return true;
            }
        }

        list = [];
        return false;
    }

    public void Store(IReadOnlyList<string> list)
    {
        lock (_lock)
        {
            _list = list;
            _storedAt = _clock();
        }
    }
}

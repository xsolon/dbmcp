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
        AllowedDatabases = settings.Databases;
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

    /// <summary>The databases the settings file lets this connection reach, or null when it may reach any its login
    /// can. Its own database, when its string names one, is on the list.</summary>
    public IReadOnlyList<string>? AllowedDatabases { get; }

    /// <summary>The configured string: from the settings file, or the environment. Never shown.</summary>
    public string? ConnectionString { get; }

    public IDbEngine? Engine { get; }

    public ConnectionTarget? Target { get; }

    public string? Problem { get; }

    public bool IsAvailable => Problem is null;

    public string? DefaultDatabase => Target?.Database;

    public DatabaseListCache Databases { get; }

    /// <summary>Whether the settings let this connection reach the database, compared as the engine compares database
    /// names. Any database, when the settings list none.</summary>
    public bool Allows(string database) =>
        AllowedDatabases is null || AllowedDatabases.Contains(database, Engine?.DatabaseNameComparer ?? StringComparer.Ordinal);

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

            if (problem is null && engine is not null && connection.Databases is { } listed)
            {
                problem = ExplainRepeatedDatabase(engine, listed);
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

                if (problem is null && target?.Database is string own && connection.Databases is { } allowed &&
                    !allowed.Contains(own, engine.DatabaseNameComparer))
                {
                    // A call without a database works in the string's own, so a list without it would mean nothing.
                    // The reason doesn't name that database. After a password with an unquoted ';', it can be the rest
                    // of the password.
                    problem = $"the database its connection string names isn't in Databases, which lists {Series(allowed, "and")}. " +
                              "Add that database to Databases, or name a listed one in the string";
                    target = null;
                }

                if (problem is null && ExplainRefusal(engine, connection, Limits) is string refused)
                {
                    // A string can parse and still be refused as the provider creates a connection, for settings that
                    // don't go together. Every call would fail on it, so the connection is unavailable from the start.
                    // Nothing is opened.
                    problem = refused;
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

    /// <summary>The engine's reason the provider refuses the string as a call would build it, or null. Should the check
    /// itself fail, the connection is served, and the gate turns the provider's refusal into a connect failure.</summary>
    private static string? ExplainRefusal(IDbEngine engine, ConnectionSettings connection, LimitSettings limits)
    {
        try
        {
            return engine.ExplainRefusal(connection.ConnectionString!, connection.ReadOnly, limits);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>A name the Databases list gives twice, as the engine compares database names, or null.</summary>
    private static string? ExplainRepeatedDatabase(IDbEngine engine, IReadOnlyList<string> names)
    {
        for (int later = 1; later < names.Count; later++)
        {
            for (int earlier = 0; earlier < later; earlier++)
            {
                if (engine.DatabaseNameComparer.Equals(names[earlier], names[later]))
                {
                    return string.Equals(names[earlier], names[later], StringComparison.Ordinal)
                        ? $"Databases names '{names[later]}' twice"
                        : $"Databases names one database twice, as '{names[earlier]}' and '{names[later]}'";
                }
            }
        }

        return null;
    }

    /// <summary>Names for a sentence: "a", "a and b", "a, b and c".</summary>
    internal static string Series(IReadOnlyList<string> names, string conjunction) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + $" {conjunction} " + names[^1],
    };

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
/// database that isn't there. For a connection whose settings list databases, it holds only the listed ones.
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

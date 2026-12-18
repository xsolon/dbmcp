using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Sql;

namespace Xsolon.DbMcp.Connections;

/// <summary>
/// One database engine: how its connection strings are rewritten, how its connections are gated and opened, and
/// the SQL behind each tool. Everything engine-specific lives behind this interface; the tools don't know which
/// engine they talk to.
/// </summary>
internal interface IDbEngine
{
    /// <summary>"postgres" or "sqlserver", as the settings file names it.</summary>
    string Engine { get; }

    SqlDialect Dialect { get; }

    /// <summary>How database names compare: exactly on Postgres, without case on SQL Server.</summary>
    StringComparer DatabaseNameComparer { get; }

    /// <summary>The parsed connection string, for list_connections: never the password. Throws on a string the
    /// provider can't parse.</summary>
    ConnectionTarget Describe(string configured);

    /// <summary>Why a string that <see cref="Describe"/> couldn't parse doesn't parse, said without any of its text.
    /// Never the provider's message, which can quote the password.</summary>
    string ExplainParseFailure(string configured);

    /// <summary>Why a string that <see cref="Describe"/> parsed can't be served: it sets a keyword twice, which a
    /// password split at an unquoted ';' can do. Null when it doesn't. Said without any of its text.</summary>
    string? ExplainRepeatedKeyword(string configured);

    /// <summary>Why the provider refuses a string that <see cref="Describe"/> parsed when it creates a connection (two
    /// settings that don't go together), or null. The string is built as a call builds it, and the connection is never
    /// opened. Said without any of the string's text.</summary>
    string? ExplainRefusal(string configured, bool readOnly, LimitSettings limits);

    /// <summary>What to add when opening fails because the password is wrong, and the configured string's password is
    /// unquoted with another part after it; otherwise null. Said without any of the string's text.</summary>
    string? ExplainLoginFailure(Exception exception, string configured);

    /// <summary>
    /// The connection's own string with the database swapped in (when given) and the server's policy forced:
    /// no pooling, its connect and command timeouts, and nothing taken from the string that would loosen them.
    /// </summary>
    string BuildConnectionString(string configured, string? database, bool readOnly, LimitSettings limits);

    /// <summary>The database the list of databases is read through when the call names none.</summary>
    string? DatabaseForListing(string configured);

    /// <summary>The key calls queue on: per login on Postgres, per connection and database on SQL Server.</summary>
    string GateKey(string connection, string configured, string? database);

    /// <summary>A failure to open a connection that is worth trying again shortly.</summary>
    bool IsTransientConnectFailure(Exception exception);

    /// <summary>The statement ran past its command timeout.</summary>
    bool IsCommandTimeout(Exception exception);

    /// <summary>The provider's error, said for an agent: message, SQLSTATE or error number, detail.</summary>
    string DescribeFailure(Exception exception);

    /// <summary>What to add when opening still fails after the retries, or null (Postgres: the role limit).</summary>
    string? ExplainConnectFailure(Exception exception, int attempts, TimeSpan waited);

    /// <summary>A string <see cref="BuildConnectionString"/> built, with its connect timeout lowered to
    /// <paramref name="seconds"/> when it is longer, or has none.</summary>
    string LimitConnectTimeout(string connectionString, int seconds);

    DbConnection CreateConnection(string connectionString);

    /// <summary>The databases the connection's login can reach, read through an open connection.</summary>
    Task<IReadOnlyList<string>> ListDatabasesAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken);

    SqlQuery ListSchemas();

    SqlQuery ListObjects(string? schema, string? kind, string? nameLike, int limit);

    DbCommand CreateCommand(DbConnection connection, SqlQuery query, int timeoutSeconds);

    /// <summary>Runs the text. On a read-only connection the caller has checked it is a read, and the engine runs it
    /// in a read-only transaction that is rolled back.</summary>
    Task<string> ExecuteAsync(DbConnection connection, string query, bool readOnly, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken);

    /// <summary>The plan for one statement. With <paramref name="analyze"/> it runs, inside a transaction that is
    /// rolled back.</summary>
    Task<string> ExplainAsync(DbConnection connection, string statement, bool analyze, bool readOnly, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken);

    Task<string> DescribeObjectAsync(DbConnection connection, ObjectName name, ExecuteOptions options, ResultFormatter formatter, CancellationToken cancellationToken);

    /// <summary>What the session's login can do in its database, from fixed catalog queries that change nothing, for
    /// <c>dbmcp check</c>.</summary>
    Task<LoginReport> CheckLoginAsync(DbConnection connection, int timeoutSeconds, CancellationToken cancellationToken);
}

/// <summary>A connection string's server, login and database, for display.</summary>
internal sealed record ConnectionTarget(string Server, string? Login, string? Database);

/// <summary>Fixed SQL text with its values as parameters. No tool builds SQL text from an argument other than
/// <c>query</c>.</summary>
internal sealed record SqlQuery(string Text, IReadOnlyList<SqlArgument> Arguments);

internal sealed record SqlArgument(string Name, object? Value);

/// <summary>Per-call output and time limits, already capped by the server's ceilings.</summary>
internal sealed record ExecuteOptions(int MaxRows, int MaxCellLength, int TimeoutSeconds);

/// <summary>An object name from describe_object: <c>schema.name</c>, or a bare <c>name</c>. Either part may be
/// double-quoted, or bracketed on SQL Server.</summary>
internal sealed record ObjectName(string? Schema, string Name)
{
    public override string ToString() => Schema is null ? Name : $"{Schema}.{Name}";

    public static ObjectName Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new McpException("objectName is empty: pass schema.name, for example public.orders");
        }

        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        string s = text.Trim();
        int i = 0;
        while (i < s.Length)
        {
            char ch = s[i];
            if (ch is '"' or '[')
            {
                char close = ch == '"' ? '"' : ']';
                i++;
                while (i < s.Length)
                {
                    if (s[i] == close)
                    {
                        if (i + 1 < s.Length && s[i + 1] == close)
                        {
                            current.Append(close);
                            i += 2;
                            continue;
                        }

                        break;
                    }

                    current.Append(s[i]);
                    i++;
                }

                if (i >= s.Length)
                {
                    throw new McpException($"objectName '{text}' has an unclosed quote");
                }

                i++;
            }
            else if (ch == '.')
            {
                parts.Add(current.ToString());
                current.Clear();
                i++;
            }
            else
            {
                current.Append(ch);
                i++;
            }
        }

        parts.Add(current.ToString());
        if (parts.Count > 2 || parts.Exists(string.IsNullOrWhiteSpace))
        {
            throw new McpException($"objectName '{text}' isn't schema.name or name");
        }

        return parts.Count == 2 ? new ObjectName(parts[0].Trim(), parts[1].Trim()) : new ObjectName(null, parts[0].Trim());
    }
}

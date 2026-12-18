using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xsolon.DbMcp.Configuration;

namespace Xsolon.DbMcp.Connections;

/// <summary>What a session's login can do in its database, as the catalog says, for <c>dbmcp check</c>.</summary>
/// <param name="Server">The engine and its version, such as "PostgreSQL 19.1".</param>
/// <param name="Login">The login, as the server names it.</param>
/// <param name="Database">The database the session is in.</param>
/// <param name="Tls">Whether the session is encrypted, or null when the server doesn't say.</param>
/// <param name="LoginWrites">What lets the login write in any database: superuser or sysadmin, a role attribute, a
/// role it can become.</param>
/// <param name="DatabaseWrites">What lets it write in this database: owning it, a role in it, a grant.</param>
internal sealed record LoginReport(
    string Server,
    string Login,
    string Database,
    bool? Tls,
    IReadOnlyList<string> LoginWrites,
    IReadOnlyList<string> DatabaseWrites)
{
    public bool CanWrite => LoginWrites.Count > 0 || DatabaseWrites.Count > 0;
}

/// <summary>
/// <c>dbmcp check</c>: opens each connection's databases once, as a call would, and says what its login can do there,
/// from fixed catalog queries. It says what the login can do through the roles and grants it reads, not what anyone
/// will do with it. A read-only connection whose login can write is a problem: the read-only check reads text and isn't
/// a boundary, the login is.
/// </summary>
internal static class LoginCheck
{
    /// <summary>A read-only connection's login can write.</summary>
    internal const int ExitReadOnlyCanWrite = 2;

    /// <summary>No read-only connection's login was found to write, but a connection or database wasn't checked.</summary>
    internal const int ExitNotChecked = 3;

    /// <summary>How many names a reason lists before it says how many more there are.</summary>
    internal const int NamesShown = 5;

    public static async Task<int> RunAsync(ConnectionRegistry registry, ConnectionGate gate, TextWriter output, CancellationToken cancellationToken)
    {
        var flagged = new List<string>();
        var notChecked = new List<string>();
        foreach (RegisteredConnection connection in registry.Connections)
        {
            string kind = connection.ReadOnly ? $"{connection.EngineName}, read-only" : connection.EngineName;
            if (!connection.IsAvailable)
            {
                await output.WriteLineAsync($"{connection.Name} ({kind}): unavailable: {connection.Problem}").ConfigureAwait(false);
                notChecked.Add(connection.Name);
                continue;
            }

            var lines = new List<string>();
            LoginReport? first = null;
            bool canWrite = false;
            bool failed = false;
            foreach (string? database in DatabasesToCheck(connection))
            {
                (LoginReport? report, string? failure) = await CheckAsync(connection, database, gate, registry.Limits, cancellationToken).ConfigureAwait(false);
                if (report is null)
                {
                    lines.Add($"  database {database ?? "(the login's default)"}: {failure}");
                    failed = true;
                    continue;
                }

                first ??= report;
                canWrite |= report.CanWrite;
                lines.Add($"  database {report.Database}: " + (report.DatabaseWrites.Count > 0
                    ? "can write: " + string.Join("; ", report.DatabaseWrites)
                    : report.LoginWrites.Count > 0 ? "can write, through its login" : "no write rights found"));
            }

            string about = first is null
                ? ""
                : $": {first.Server} as {first.Login}, TLS {first.Tls switch { true => "on", false => "off", null => "unknown" }}";
            await output.WriteLineAsync($"{connection.Name} ({kind}){about}").ConfigureAwait(false);
            if (first is { LoginWrites.Count: > 0 })
            {
                await output.WriteLineAsync("  login: can write in any database: " + string.Join("; ", first.LoginWrites)).ConfigureAwait(false);
            }

            foreach (string line in lines)
            {
                await output.WriteLineAsync(line).ConfigureAwait(false);
            }

            if (connection.ReadOnly && canWrite)
            {
                flagged.Add(connection.Name);
                await output.WriteLineAsync(
                    "  PROBLEM: the connection is read-only, but its login can write. dbmcp's read-only check reads text and " +
                    "isn't a boundary: sign this connection in with a login that can only read.").ConfigureAwait(false);
            }

            if (failed)
            {
                notChecked.Add(connection.Name);
            }
        }

        await output.WriteLineAsync().ConfigureAwait(false);
        if (flagged.Count > 0)
        {
            await output.WriteLineAsync($"Read-only connections whose login can write: {string.Join(", ", flagged)}.").ConfigureAwait(false);
        }
        else
        {
            await output.WriteLineAsync(notChecked.Count == 0
                ? "No read-only connection's login can write, as far as its roles and grants show."
                : "No read-only connection checked has a login that can write, as far as its roles and grants show.").ConfigureAwait(false);
        }

        if (notChecked.Count > 0)
        {
            await output.WriteLineAsync($"Not checked, in whole or in part: {string.Join(", ", notChecked)}.").ConfigureAwait(false);
        }

        return flagged.Count > 0 ? ExitReadOnlyCanWrite : notChecked.Count > 0 ? ExitNotChecked : 0;
    }

    /// <summary>"a, b, c", or "a, b, c, d, e and 3 more" past <see cref="NamesShown"/>.</summary>
    internal static string Names(IReadOnlyList<string> names) =>
        names.Count <= NamesShown
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(NamesShown))} and {names.Count - NamesShown} more";

    /// <summary>
    /// The connection's own database, then the others its settings list. With no list, its own, or the one the provider
    /// chooses when the string names none (the login's default on SQL Server, the one named after it on Postgres).
    /// </summary>
    internal static IReadOnlyList<string?> DatabasesToCheck(RegisteredConnection connection)
    {
        string? own = connection.DefaultDatabase;
        if (connection.AllowedDatabases is not { } listed)
        {
            return [own];
        }

        var databases = new List<string?>();
        if (own is not null)
        {
            databases.Add(own);
        }

        StringComparer comparer = connection.Engine!.DatabaseNameComparer;
        databases.AddRange(listed.Where(d => own is null || !comparer.Equals(d, own)));
        return databases;
    }

    /// <summary>One database's check, inside the connection's call budget. A failure is said, never thrown, so one
    /// database that can't be opened doesn't stop the rest.</summary>
    private static async Task<(LoginReport? Report, string? Failure)> CheckAsync(
        RegisteredConnection connection, string? database, ConnectionGate gate, LimitSettings limits, CancellationToken cancellationToken)
    {
        IDbEngine engine = connection.Engine!;
        string target = database is null ? connection.Display : $"{connection.Display}, database {database}";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(limits.ToolCallTimeoutSeconds));
        try
        {
            string connectionString;
            try
            {
                connectionString = engine.BuildConnectionString(connection.ConnectionString!, database, connection.ReadOnly, limits);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw ConnectionGate.Refused(target, ex);
            }

            CallState state = CallState.WithBudget(limits.ToolCallTimeoutSeconds);
            await using DbConnection open = await gate.OpenAsync(engine, connectionString, target, state, budget.Token).ConfigureAwait(false);
            return (await engine.CheckLoginAsync(open, limits.CommandTimeoutSeconds, budget.Token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (budget.IsCancellationRequested)
        {
            return (null, $"the check ran past ToolCallTimeoutSeconds, {limits.ToolCallTimeoutSeconds} s");
        }
        catch (ConnectFailedException ex)
        {
            string? hint = ConnectionGate.LoginHint(engine, ex.InnerException, connection.ConnectionString!);
            return (null, hint is null ? ex.Message : $"{ex.Message} {hint}");
        }
        catch (DbException ex)
        {
            return (null, "the check failed: " + engine.DescribeFailure(ex));
        }
    }
}

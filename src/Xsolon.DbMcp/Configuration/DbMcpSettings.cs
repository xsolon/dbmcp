using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Xsolon.DbMcp.Configuration;

/// <summary>A settings file the server can't use at all. It is the one fatal startup error.</summary>
internal sealed class SettingsException : Exception
{
    public SettingsException(string message) : base(message) { }
}

/// <summary>One connection, as the settings file and the environment define it.</summary>
/// <param name="Databases">The databases the connection may reach, as the settings file lists them, or null when it
/// may reach any its login can. Only the file sets it. The registry checks the names against the engine.</param>
/// <param name="Problem">Why the connection is unavailable, or null when it is usable.</param>
internal sealed record ConnectionSettings(
    string Name,
    string Engine,
    string? ConnectionString,
    bool ReadOnly,
    string Description,
    IReadOnlyList<string>? Databases,
    string? Problem)
{
    public bool IsAvailable => Problem is null;
}

/// <summary>
/// The server's limits. The defaults keep a call inside Claude Code's 120 s foreground window (90 s for the
/// statement, 110 s for the whole call) and a reply under the 50,000 characters at which Claude Code writes a result
/// to a file instead.
/// </summary>
internal sealed class LimitSettings
{
    /// <summary>Npgsql's largest connect timeout.</summary>
    internal const int ConnectTimeoutMaximum = 1024;

    public int CommandTimeoutSeconds { get; set; } = 90;
    public int CommandTimeoutCeilingSeconds { get; set; } = 600;
    public int ToolCallTimeoutSeconds { get; set; } = 110;
    public int ConnectTimeoutSeconds { get; set; } = 15;
    public int MaxRows { get; set; } = 200;
    public int MaxRowsCeiling { get; set; } = 5000;
    public int MaxCellLength { get; set; } = 500;
    public int MaxOutputChars { get; set; } = 40000;

    /// <summary>MaxOutputChars for a message ("40,000"), the same on every machine.</summary>
    public string MaxOutputCharsText => MaxOutputChars.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The whole call's budget for a statement with this timeout: ToolCallTimeoutSeconds, stretched by however far
    /// the call's own timeout goes past the default one. Waiting for the gate and connecting count toward it.
    /// </summary>
    public int CallBudgetSeconds(int commandTimeoutSeconds) =>
        ToolCallTimeoutSeconds + Math.Max(0, commandTimeoutSeconds - CommandTimeoutSeconds);
}

/// <summary>
/// The server's configuration. It comes from two places only: the settings file named by <c>--settings</c>
/// (connections, their policy, the limits) and, for a connection the file defines without a connection string, the
/// environment variable <c>DBMCP_Connections__&lt;name&gt;__ConnectionString</c>. No appsettings.json, no other
/// environment variable and no command-line setting is read: the settings are policy, and the server's working folder
/// is whatever repo the session happens to be in.
/// </summary>
internal sealed partial class DbMcpSettings
{
    public const string VariablePrefix = "DBMCP_Connections__";
    public const string VariableSuffix = "__ConnectionString";

    /// <summary>The engines a settings file may name. Whether this build has each one is the registry's business.</summary>
    public static readonly IReadOnlyList<string> KnownEngines = ["postgres", "sqlserver"];

    private DbMcpSettings(IReadOnlyList<ConnectionSettings> connections, LimitSettings limits, IReadOnlyList<string> warnings)
    {
        Connections = connections;
        Limits = limits;
        Warnings = warnings;
    }

    public IReadOnlyList<ConnectionSettings> Connections { get; }

    public LimitSettings Limits { get; }

    /// <summary>Things that didn't stop the server but that the person running it should see (stderr).</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>The connection name rule: <c>^[a-z][a-z0-9-]{0,39}$</c>.</summary>
    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex NameRule();

    public static string ConnectionStringVariable(string connectionName) => VariablePrefix + connectionName + VariableSuffix;

    /// <summary>Reads the settings file. Throws <see cref="SettingsException"/> when it can't be read or isn't a
    /// settings file at all; anything less makes a connection unavailable or adds a warning.</summary>
    public static DbMcpSettings Load(string path, Func<string, string?> environment)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new SettingsException($"can't read the settings file '{path}': {ex.Message}");
        }

        return Parse(json, environment);
    }

    public static DbMcpSettings Parse(string json, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException ex)
        {
            // Not the parser's message: it quotes the character it stopped at, which can be one of a connection
            // string's.
            string where = ex.LineNumber is long line && ex.BytePositionInLine is long position
                ? string.Create(CultureInfo.InvariantCulture, $" at line {line + 1}, byte {position + 1} of the line")
                : "";
            throw new SettingsException(
                $"the settings file isn't valid JSON{where}. dbmcp doesn't quote the file, which may hold a connection " +
                "string. In a JSON string, a quote is written \\\" and a backslash \\\\");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new SettingsException("the settings file must hold a JSON object");
            }

            var warnings = new List<string>();
            JsonElement? connections = null;
            var limits = new LimitSettings();

            foreach (JsonProperty property in root.EnumerateObject())
            {
                switch (property.Name.ToLowerInvariant())
                {
                    case "connections":
                        connections = property.Value;
                        break;
                    case "limits":
                        limits = ParseLimits(property.Value, warnings);
                        break;
                    default:
                        warnings.Add($"unknown setting '{property.Name}' ignored");
                        break;
                }
            }

            if (connections is not { ValueKind: JsonValueKind.Object } connectionsObject)
            {
                throw new SettingsException("the settings file has no Connections object");
            }

            return new DbMcpSettings(ParseConnections(connectionsObject, environment), limits, warnings);
        }
    }

    private static List<ConnectionSettings> ParseConnections(JsonElement connections, Func<string, string?> environment)
    {
        var result = new List<ConnectionSettings>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (JsonProperty entry in connections.EnumerateObject())
        {
            string name = entry.Name;
            var problems = new List<string>();
            bool validName = NameRule().IsMatch(name);
            if (!validName)
            {
                problems.Add("its name breaks the rule (a lowercase letter, then up to 39 lowercase letters, digits or hyphens)");
            }

            if (!seen.Add(name))
            {
                problems.Add("its name appears more than once in the settings file");
            }

            string? engine = null;
            string? connectionString = null;
            string description = "";
            bool readOnly = false;
            IReadOnlyList<string>? databases = null;

            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                problems.Add("its settings must be a JSON object");
            }
            else
            {
                foreach (JsonProperty setting in entry.Value.EnumerateObject())
                {
                    switch (setting.Name.ToLowerInvariant())
                    {
                        case "engine":
                            engine = ReadString(setting, problems);
                            break;
                        case "connectionstring":
                            connectionString = ReadString(setting, problems);
                            break;
                        case "description":
                            description = ReadString(setting, problems) ?? "";
                            break;
                        case "readonly":
                            if (setting.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            {
                                readOnly = setting.Value.GetBoolean();
                            }
                            else
                            {
                                // Fail safe: a ReadOnly the server can't read must not quietly mean "writable".
                                problems.Add("ReadOnly must be true or false");
                            }

                            break;
                        case "databases":
                            databases = ReadDatabases(setting.Value, problems);
                            break;
                        default:
                            problems.Add($"unknown setting '{setting.Name}'");
                            break;
                    }
                }
            }

            if (engine is null)
            {
                problems.Add("it names no Engine");
            }
            else if (!KnownEngines.Contains(engine, StringComparer.Ordinal))
            {
                problems.Add($"unknown engine '{engine}' (postgres or sqlserver)");
            }

            // The environment only fills a string the file leaves out. It can't add a connection (only names from the
            // file are looked up) or replace a string the file gives.
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                connectionString = null;
                if (validName)
                {
                    string? fromEnvironment = environment(ConnectionStringVariable(name));
                    if (!string.IsNullOrWhiteSpace(fromEnvironment))
                    {
                        connectionString = fromEnvironment;
                    }
                }

                if (connectionString is null)
                {
                    problems.Add($"no connection string: the settings file gives none and {ConnectionStringVariable(name)} isn't set");
                }
            }

            result.Add(new ConnectionSettings(
                name,
                engine ?? "",
                connectionString,
                readOnly,
                description,
                databases,
                problems.Count == 0 ? null : string.Join("; ", problems)));
        }

        return result;
    }

    /// <summary>
    /// The Databases list, of one name or more, each a non-empty string, trimmed as a call's database argument is. A
    /// list the server can't read makes the connection unavailable, because it must not quietly mean "any database".
    /// Whether two names are one database depends on the engine, so the registry checks for that.
    /// </summary>
    private static List<string>? ReadDatabases(JsonElement value, List<string> problems)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            problems.Add("Databases must be a JSON array of database names");
            return null;
        }

        var names = new List<string>();
        int entry = 0;
        bool bad = false;
        foreach (JsonElement item in value.EnumerateArray())
        {
            entry++;
            string? name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                problems.Add($"Databases entry {entry} must be a non-empty string");
                bad = true;
                continue;
            }

            names.Add(name.Trim());
        }

        if (entry == 0)
        {
            problems.Add("Databases must name at least one database");
            return null;
        }

        return bad ? null : names;
    }

    private static string? ReadString(JsonProperty setting, List<string> problems)
    {
        if (setting.Value.ValueKind == JsonValueKind.String)
        {
            return setting.Value.GetString();
        }

        problems.Add($"{setting.Name} must be a string");
        return null;
    }

    private static LimitSettings ParseLimits(JsonElement element, List<string> warnings)
    {
        var limits = new LimitSettings();
        if (element.ValueKind != JsonValueKind.Object)
        {
            warnings.Add("Limits must be a JSON object; the default limits apply");
            return limits;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int value) || value <= 0)
            {
                warnings.Add($"Limits.{property.Name} must be a whole number above 0; its default applies");
                continue;
            }

            switch (property.Name.ToLowerInvariant())
            {
                case "commandtimeoutseconds": limits.CommandTimeoutSeconds = value; break;
                case "commandtimeoutceilingseconds": limits.CommandTimeoutCeilingSeconds = value; break;
                case "toolcalltimeoutseconds": limits.ToolCallTimeoutSeconds = value; break;
                case "connecttimeoutseconds": limits.ConnectTimeoutSeconds = value; break;
                case "maxrows": limits.MaxRows = value; break;
                case "maxrowsceiling": limits.MaxRowsCeiling = value; break;
                case "maxcelllength": limits.MaxCellLength = value; break;
                case "maxoutputchars": limits.MaxOutputChars = value; break;
                default: warnings.Add($"unknown limit '{property.Name}' ignored"); break;
            }
        }

        if (limits.ConnectTimeoutSeconds > LimitSettings.ConnectTimeoutMaximum)
        {
            warnings.Add($"Limits.ConnectTimeoutSeconds is capped at {LimitSettings.ConnectTimeoutMaximum}");
            limits.ConnectTimeoutSeconds = LimitSettings.ConnectTimeoutMaximum;
        }

        if (limits.CommandTimeoutCeilingSeconds < limits.CommandTimeoutSeconds)
        {
            warnings.Add("Limits.CommandTimeoutCeilingSeconds is below CommandTimeoutSeconds; raised to it");
            limits.CommandTimeoutCeilingSeconds = limits.CommandTimeoutSeconds;
        }

        if (limits.ToolCallTimeoutSeconds <= limits.CommandTimeoutSeconds)
        {
            warnings.Add("Limits.ToolCallTimeoutSeconds must exceed CommandTimeoutSeconds; set to CommandTimeoutSeconds + 20");
            limits.ToolCallTimeoutSeconds = limits.CommandTimeoutSeconds + 20;
        }

        if (limits.MaxRowsCeiling < limits.MaxRows)
        {
            warnings.Add("Limits.MaxRowsCeiling is below MaxRows; raised to it");
            limits.MaxRowsCeiling = limits.MaxRows;
        }

        if (limits.MaxCellLength > limits.MaxOutputChars)
        {
            warnings.Add("Limits.MaxCellLength is above MaxOutputChars; lowered to it");
            limits.MaxCellLength = limits.MaxOutputChars;
        }

        return limits;
    }
}

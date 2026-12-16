using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Xsolon.DbMcp.Tools;

/// <summary>
/// Checks a tool call's arguments against the tool's input schema before the SDK binds them to the method. An
/// argument the SDK can't bind used to come back as its bare "An error occurred invoking 'execute_query'.", with the
/// binding exception and its stack trace on stderr. Now the call returns an error result that names the argument and
/// what it takes, and nothing is logged.
/// </summary>
/// <remarks>
/// It refuses only what wouldn't bind: a missing required argument, and a value of the wrong JSON type. Whatever the
/// binder takes still goes through, such as <c>null</c> for any argument but a whole number or a flag the tool needs,
/// or a whole number written as a string ("10"), and an argument the tool doesn't have is ignored, as before.
/// </remarks>
internal static class ArgumentCheck
{
    private static readonly string IntRange =
        $"{int.MinValue.ToString("N0", CultureInfo.InvariantCulture)} to {int.MaxValue.ToString("N0", CultureInfo.InvariantCulture)}";

    /// <summary>The call-tool filter: an error result for arguments that wouldn't bind, the tool's own result
    /// otherwise.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            if (context.MatchedPrimitive is McpServerTool tool && Problem(tool.ProtocolTool, context.Params?.Arguments) is string problem)
            {
                return DatabaseTools.Error(problem);
            }

            return await next(context, cancellationToken).ConfigureAwait(false);
        };

    /// <summary>What is wrong with the arguments, said for an agent, or null when they bind. The first problem in
    /// the schema's order of parameters is the one said.</summary>
    internal static string? Problem(Tool tool, IDictionary<string, JsonElement>? arguments)
    {
        JsonElement schema = tool.InputSchema;
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out JsonElement properties) ||
            properties.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out JsonElement names) && names.ValueKind == JsonValueKind.Array)
        {
            required.UnionWith(names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!));
        }

        foreach (JsonProperty parameter in properties.EnumerateObject())
        {
            string name = parameter.Name;
            if (arguments is null || !arguments.TryGetValue(name, out JsonElement value) || value.ValueKind == JsonValueKind.Undefined)
            {
                if (required.Contains(name))
                {
                    return $"{name} is missing. {Description(parameter.Value)}".TrimEnd();
                }

                continue;
            }

            if (Mismatch(name, parameter.Value, value) is string mismatch)
            {
                return mismatch;
            }
        }

        return null;
    }

    private static string? Mismatch(string name, JsonElement parameter, JsonElement value)
    {
        IReadOnlyList<string> types = Types(parameter);
        if (value.ValueKind == JsonValueKind.Null)
        {
            // Null binds to a string, which the tool then reads as absent, and to a nullable number or flag.
            return types.Contains("null") || types.Contains("string") || types.Count == 0 ? null : $"{name} can't be null: pass {What(types)}.";
        }

        if (types.Contains("string"))
        {
            return value.ValueKind == JsonValueKind.String ? null : $"{name} must be a string, not {Kind(value)}.";
        }

        if (types.Contains("integer"))
        {
            return WholeNumber(name, value);
        }

        if (types.Contains("boolean"))
        {
            return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : $"{name} must be true or false, not {Kind(value)}.";
        }

        return null;
    }

    /// <summary>What the binder reads as an int: a JSON integer in range, or a string holding one.</summary>
    private static string? WholeNumber(string name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out _))
            {
                return null;
            }

            if (value.TryGetDecimal(out decimal number) && number == decimal.Truncate(number))
            {
                return number is >= int.MinValue and <= int.MaxValue
                    ? $"{name} must be a whole number written without an exponent, such as 100."
                    : $"{name} must be a whole number from {IntRange}.";
            }

            return $"{name} must be a whole number, such as 100, not a number with a fraction.";
        }

        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        return $"{name} must be a whole number, such as 100, not {Kind(value)}.";
    }

    private static string What(IReadOnlyList<string> types) =>
        types.Contains("integer") ? "a whole number, such as 100" :
        types.Contains("boolean") ? "true or false" :
        "a value";

    private static IReadOnlyList<string> Types(JsonElement parameter)
    {
        if (!parameter.TryGetProperty("type", out JsonElement type))
        {
            return [];
        }

        return type.ValueKind switch
        {
            JsonValueKind.String => [type.GetString()!],
            JsonValueKind.Array => type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList(),
            _ => [],
        };
    }

    private static string Description(JsonElement parameter) =>
        parameter.TryGetProperty("description", out JsonElement description) && description.ValueKind == JsonValueKind.String
            ? description.GetString()!
            : "";

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        JsonValueKind.Array => "an array",
        JsonValueKind.Object => "an object",
        _ => "null",
    };
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// Issue 29: arguments the SDK can't bind came back as its bare "An error occurred invoking …", with a stack trace on
/// stderr. The check reads each tool's own input schema, as the SDK generates it, and says what the argument takes.
/// The stdio smoke test runs the filter over the wire, and proves that what it lets through binds.
/// </summary>
public class ArgumentCheckTests
{
    private static readonly Dictionary<string, McpServerTool> Tools = ToolRegistrationTests.RegisteredTools();

    private static string? Problem(string tool, string arguments) =>
        ArgumentCheck.Problem(Tools[tool].ProtocolTool, Parse(arguments));

    private static Dictionary<string, JsonElement> Parse(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    /// <summary>Each tool's required arguments, so a change to a signature shows here first.</summary>
    [Theory]
    [InlineData("list_connections", "")]
    [InlineData("list_databases", "connection")]
    [InlineData("execute_query", "connection query")]
    [InlineData("list_schemas", "connection")]
    [InlineData("list_objects", "connection")]
    [InlineData("describe_object", "connection objectName")]
    [InlineData("explain_query", "connection query")]
    public void A_missing_required_argument_is_named_with_what_it_takes(string tool, string required)
    {
        string[] names = required.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        JsonElement properties = Tools[tool].ProtocolTool.InputSchema.GetProperty("properties");

        foreach (string missing in names)
        {
            string arguments = "{" + string.Join(",", names.Where(n => n != missing).Select(n => $"\"{n}\":\"x\"")) + "}";
            string description = properties.GetProperty(missing).GetProperty("description").GetString()!;

            Assert.Equal($"{missing} is missing. {description}", Problem(tool, arguments));
        }

        string all = "{" + string.Join(",", names.Select(n => $"\"{n}\":\"x\"")) + "}";
        Assert.Null(Problem(tool, all));
    }

    [Fact]
    public void No_arguments_at_all_is_the_first_required_one_missing()
    {
        Assert.Null(ArgumentCheck.Problem(Tools["list_connections"].ProtocolTool, null));
        Assert.Equal(
            "connection is missing. A connection name, from list_connections.",
            ArgumentCheck.Problem(Tools["execute_query"].ProtocolTool, null));
    }

    /// <summary>Every argument of every tool, given a value of the wrong JSON type.</summary>
    public static TheoryData<string, string> EveryArgument()
    {
        var data = new TheoryData<string, string>();
        foreach ((string tool, McpServerTool registered) in Tools.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            foreach (JsonProperty parameter in registered.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject())
            {
                data.Add(tool, parameter.Name);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryArgument))]
    public void An_argument_of_the_wrong_type_says_what_it_takes(string tool, string parameter)
    {
        JsonElement schema = Tools[tool].ProtocolTool.InputSchema;
        string type = string.Join(" ", schema.GetProperty("properties").GetProperty(parameter).GetProperty("type") is { ValueKind: JsonValueKind.Array } types
            ? types.EnumerateArray().Select(t => t.GetString())
            : [schema.GetProperty("properties").GetProperty(parameter).GetProperty("type").GetString()]);
        (string wrong, string said) = type switch
        {
            _ when type.Contains("integer") => ("\"many\"", $"{parameter} must be a whole number, such as 100, not a string."),
            _ when type.Contains("boolean") => ("\"yes\"", $"{parameter} must be true or false, not a string."),
            _ => ("[\"x\"]", $"{parameter} must be a string, not an array."),
        };
        IEnumerable<string> others = schema.TryGetProperty("required", out JsonElement required)
            ? required.EnumerateArray().Select(r => r.GetString()!).Where(r => r != parameter)
            : [];
        string arguments = "{" + string.Join(",", others.Select(n => $"\"{n}\":\"x\"").Append($"\"{parameter}\":{wrong}")) + "}";

        Assert.Equal(said, Problem(tool, arguments));
    }

    [Theory]
    [InlineData("""{"connection":"c","query":"q","maxRows":2.5}""", "maxRows must be a whole number, such as 100, not a number with a fraction.")]
    [InlineData("""{"connection":"c","query":"q","maxRows":1e2}""", "maxRows must be a whole number written without an exponent, such as 100.")]
    [InlineData("""{"connection":"c","query":"q","timeoutSeconds":3000000000}""", "timeoutSeconds must be a whole number from -2,147,483,648 to 2,147,483,647.")]
    [InlineData("""{"connection":"c","query":"q","maxCellLength":"12.5"}""", "maxCellLength must be a whole number, such as 100, not a string.")]
    [InlineData("""{"connection":"c","query":42}""", "query must be a string, not a number.")]
    [InlineData("""{"connection":true,"query":"q"}""", "connection must be a string, not true.")]
    [InlineData("""{"connection":"c","query":"q","database":{}}""", "database must be a string, not an object.")]
    public void Each_wrong_value_is_said_plainly(string arguments, string said)
    {
        Assert.Equal(said, Problem("execute_query", arguments));
    }

    [Fact]
    public void Explain_says_analyze_takes_true_or_false()
    {
        Assert.Equal("analyze must be true or false, not a number.", Problem("explain_query", """{"connection":"c","query":"q","analyze":1}"""));
        Assert.Equal("analyze must be true or false, not a string.", Problem("explain_query", """{"connection":"c","query":"q","analyze":"true"}"""));
    }

    /// <summary>What the SDK binds goes through as before: null for any argument (a string the tool then reads as
    /// absent), a whole number written as a string, a negative one (the tool raises it to 1), and an argument the tool
    /// doesn't have.</summary>
    [Theory]
    [InlineData("execute_query", """{"connection":null,"query":null,"database":null,"maxRows":null,"maxCellLength":null,"timeoutSeconds":null}""")]
    [InlineData("execute_query", """{"connection":"c","query":"q","maxRows":"10","maxCellLength":"-10","timeoutSeconds":-5}""")]
    [InlineData("execute_query", """{"connection":"c","query":"q","maxRows":2147483647,"limit":5}""")]
    [InlineData("explain_query", """{"connection":"c","query":"q","analyze":null}""")]
    [InlineData("explain_query", """{"connection":"c","query":"q","analyze":false}""")]
    [InlineData("list_objects", """{"connection":"c","database":null,"schema":null,"kind":null,"nameLike":null}""")]
    [InlineData("describe_object", """{"connection":"c","objectName":null}""")]
    [InlineData("list_connections", """{"anything":[1,2]}""")]
    public void What_binds_goes_through(string tool, string arguments)
    {
        Assert.Null(Problem(tool, arguments));
    }

    [Fact]
    public void A_whole_number_or_a_flag_the_schema_doesnt_let_be_null_says_so()
    {
        var tool = new Tool
        {
            Name = "t",
            InputSchema = JsonDocument.Parse("""
                { "type": "object", "properties": { "n": { "type": "integer" }, "b": { "type": "boolean" } }, "required": ["n", "b"] }
                """).RootElement,
        };

        Assert.Equal("n can't be null: pass a whole number, such as 100.", ArgumentCheck.Problem(tool, Parse("""{"n":null,"b":true}""")));
        Assert.Equal("b can't be null: pass true or false.", ArgumentCheck.Problem(tool, Parse("""{"n":1,"b":null}""")));
    }
}

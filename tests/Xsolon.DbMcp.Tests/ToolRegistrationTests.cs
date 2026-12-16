using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// Pins the tool list at the DI level, the way Program registers it. Fails if registration silently comes up empty
/// (the WithTools overload trap), if a tool is added, removed or renamed, or if an annotation changes. The stdio smoke
/// test checks the same list over the wire.
/// </summary>
public class ToolRegistrationTests
{
    internal static readonly string[] ToolNames =
    [
        "describe_object", "execute_query", "explain_query", "list_connections", "list_databases", "list_objects", "list_schemas",
    ];

    internal static Dictionary<string, McpServerTool> RegisteredTools()
    {
        var services = new ServiceCollection();
        services.AddMcpServer().WithTools((IEnumerable<Type>)[typeof(DatabaseTools)]);
        using ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name, StringComparer.Ordinal);
    }

    [Fact]
    public void Exactly_the_seven_tools()
    {
        Assert.Equal(ToolNames, RegisteredTools().Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("list_connections", true, false, true)]
    [InlineData("list_databases", true, false, true)]
    [InlineData("list_schemas", true, false, true)]
    [InlineData("list_objects", true, false, true)]
    [InlineData("describe_object", true, false, true)]
    [InlineData("explain_query", false, false, true)]
    [InlineData("execute_query", false, true, false)]
    public void Every_annotation_is_set(string name, bool readOnly, bool destructive, bool idempotent)
    {
        var annotations = RegisteredTools()[name].ProtocolTool.Annotations;

        Assert.NotNull(annotations);
        Assert.Equal(readOnly, annotations.ReadOnlyHint);
        Assert.Equal(destructive, annotations.DestructiveHint);
        Assert.Equal(idempotent, annotations.IdempotentHint);
        Assert.False(annotations.OpenWorldHint);
        Assert.False(string.IsNullOrWhiteSpace(annotations.Title));
    }

    [Fact]
    public void No_tool_asks_for_confirmation_of_its_own()
    {
        // By design, the login decides what can be written; no tool carries
        // anthropic/requiresUserInteraction.
        foreach (McpServerTool tool in RegisteredTools().Values)
        {
            Assert.True(tool.ProtocolTool.Meta is null || !tool.ProtocolTool.Meta.ContainsKey("anthropic/requiresUserInteraction"), tool.ProtocolTool.Name);
        }
    }

    [Fact]
    public void Connection_is_required_and_the_rest_optional()
    {
        var schema = RegisteredTools()["execute_query"].ProtocolTool.InputSchema;
        string[] required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["connection", "query"], required);
        string[] properties = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["connection", "database", "maxCellLength", "maxRows", "query", "timeoutSeconds"], properties);
    }
}

using System;
using System.Linq;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class DatabaseToolsTests
{
    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task A_tools_text_is_its_result()
    {
        CallToolResult result = await DatabaseTools.Run(() => Task.FromResult("| a |"));

        Assert.Null(result.IsError);
        Assert.Equal("| a |", Text(result));
    }

    [Fact]
    public async Task An_error_said_for_an_agent_is_an_error_result_not_an_exception()
    {
        CallToolResult result = await DatabaseTools.Run(() => throw new McpException("Refused, and nothing was sent: …"));

        Assert.True(result.IsError);
        Assert.Equal("Refused, and nothing was sent: …", Text(result));
    }

    [Fact]
    public async Task A_bug_or_a_cancellation_goes_to_the_sdk_as_it_is()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseTools.Run(() => throw new InvalidOperationException("bug")));
        await Assert.ThrowsAsync<OperationCanceledException>(() => DatabaseTools.Run(() => throw new OperationCanceledException()));
        await Assert.ThrowsAsync<McpProtocolException>(() => DatabaseTools.Run(() => throw new McpProtocolException("bad request", McpErrorCode.InvalidParams)));
    }
}

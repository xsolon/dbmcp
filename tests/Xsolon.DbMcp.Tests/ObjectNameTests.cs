using ModelContextProtocol;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class ObjectNameTests
{
    [Theory]
    [InlineData("public.orders", "public", "orders")]
    [InlineData("orders", null, "orders")]
    [InlineData(" dbo . jobrequest ", "dbo", "jobrequest")]
    [InlineData("\"My Schema\".\"My.Table\"", "My Schema", "My.Table")]
    [InlineData("\"a\"\"b\".c", "a\"b", "c")]
    [InlineData("[dbo].[Job Request]", "dbo", "Job Request")]
    [InlineData("[a]]b].c", "a]b", "c")]
    [InlineData("x'; DROP TABLE y; --", null, "x'; DROP TABLE y; --")]
    public void Parses(string text, string? schema, string name)
    {
        ObjectName parsed = ObjectName.Parse(text);

        Assert.Equal(schema, parsed.Schema);
        Assert.Equal(name, parsed.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a.b.c")]
    [InlineData("a.")]
    [InlineData(".b")]
    [InlineData("\"unclosed")]
    public void Refuses(string text)
    {
        Assert.Throws<McpException>(() => ObjectName.Parse(text));
    }
}

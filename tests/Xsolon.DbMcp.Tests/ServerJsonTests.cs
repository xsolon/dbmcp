using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// src/Xsolon.DbMcp/.mcp/server.json (copied beside the tests) goes into the package, and nuget.org builds an MCP
/// client's configuration from it. Its two versions must be the csproj's Version, and its arguments must be the ones
/// Program takes, so a version raise or a new argument can't leave it stale.
/// </summary>
public class ServerJsonTests
{
    private static JsonElement ServerJson()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "mcp", "server.json")));
        return document.RootElement.Clone();
    }

    private static JsonElement NuGetPackage() =>
        ServerJson().GetProperty("packages").EnumerateArray().Single(p => p.GetProperty("registryType").GetString() == "nuget");

    [Fact]
    public void Both_versions_are_the_csproj_version()
    {
        Assert.Equal(Program.Version(), ServerJson().GetProperty("version").GetString());
        Assert.Equal(Program.Version(), NuGetPackage().GetProperty("version").GetString());
    }

    [Fact]
    public void It_names_the_package()
    {
        Assert.Equal("Xsolon.DbMcp", NuGetPackage().GetProperty("identifier").GetString());
        Assert.Equal("stdio", NuGetPackage().GetProperty("transport").GetProperty("type").GetString());
    }

    [Fact]
    public void Its_arguments_are_serve_and_the_settings_file()
    {
        JsonElement[] arguments = [.. NuGetPackage().GetProperty("packageArguments").EnumerateArray()];

        Assert.Equal(2, arguments.Length);
        Assert.Equal("positional", arguments[0].GetProperty("type").GetString());
        Assert.Equal("serve", arguments[0].GetProperty("value").GetString());
        Assert.Equal("named", arguments[1].GetProperty("type").GetString());
        Assert.Equal("--settings", arguments[1].GetProperty("name").GetString());
        Assert.True(arguments[1].GetProperty("isRequired").GetBoolean());
    }

    [Fact]
    public void Its_connection_string_variable_follows_the_pattern_and_is_secret()
    {
        JsonElement variable = Assert.Single(NuGetPackage().GetProperty("environmentVariables").EnumerateArray());

        Assert.Matches("^DBMCP_Connections__[^_].*__ConnectionString$", variable.GetProperty("name").GetString());
        Assert.True(variable.GetProperty("isSecret").GetBoolean());
    }

    [Fact]
    public void The_description_fits_the_registry_limit()
    {
        // The server.json schema caps the description at 100 characters.
        Assert.InRange(ServerJson().GetProperty("description").GetString()!.Length, 1, 100);
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>
/// The built server over stdio, as Claude Code starts it. No database is needed: the server never connects at startup,
/// and a read-only connection refuses a write before it opens anything (its host here doesn't exist).
/// </summary>
public sealed class StdioSmokeTests : IDisposable
{
    private static readonly string[] ToolNames =
    [
        "describe_object", "execute_query", "explain_query", "list_connections", "list_databases", "list_objects", "list_schemas",
    ];

    private readonly string _folder = Directory.CreateTempSubdirectory("dbmcp-smoke-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // The server may still hold its working folder for a moment.
        }
    }

    /// <summary>The server's dll, beside the tests (an exe project reference copies it and its runtimeconfig).</summary>
    private static string ServerDll
    {
        get
        {
            string dll = Path.Combine(AppContext.BaseDirectory, "Xsolon.DbMcp.dll");
            Assert.True(File.Exists(dll) && File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")), "the server isn't built beside the tests: " + dll);
            return dll;
        }
    }

    private string WriteSettings()
    {
        string path = Path.Combine(_folder, "db.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Connections = new Dictionary<string, object>
            {
                ["pg-ro"] = new { Engine = "postgres", ConnectionString = "Host=dbmcp-smoke.invalid;Port=5432;Username=ro_x;Database=prod_app", ReadOnly = true, Description = "pretend production" },
                ["needs-secret"] = new { Engine = "postgres", Description = "its string comes from the environment" },
                ["missing"] = new { Engine = "postgres", Description = "no string anywhere" },
                ["ss-ro"] = new { Engine = "sqlserver", ConnectionString = "Server=dbmcp-smoke.invalid;Database=prod;User ID=ro_x;Password=never-shown", ReadOnly = true, Description = "pretend SQL production" },
            },
        }));

        // In the server's working folder: must be ignored.
        File.WriteAllText(Path.Combine(_folder, "appsettings.json"), JsonSerializer.Serialize(new
        {
            Connections = new Dictionary<string, object> { ["ghost"] = new { Engine = "postgres", ConnectionString = "Host=ghost" } },
        }));
        return path;
    }

    private async Task<McpClient> StartAsync(string settings) =>
        await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "dbmcp-smoke",
            Command = "dotnet",
            Arguments = [ServerDll, "serve", "--settings", settings],
            WorkingDirectory = _folder,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["DBMCP_Connections__needs-secret__ConnectionString"] = "Host=dbmcp-smoke.invalid;Username=dev_x;Database=app",
                ["DBMCP_Connections__pg-ro__ReadOnly"] = "false",
                ["DBMCP_Connections__ghost__ConnectionString"] = "Host=ghost",
                ["Connections__ghost__Engine"] = "postgres",
            },
        }));

    [Fact]
    public async Task Seven_tools_over_stdio()
    {
        await using McpClient client = await StartAsync(WriteSettings());

        IList<McpClientTool> tools = await client.ListToolsAsync();

        Assert.Equal(ToolNames, tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal("dbmcp", client.ServerInfo?.Name);
        Assert.Contains("- pg-ro (postgres, read-only): pretend production", client.ServerInstructions);
    }

    [Fact]
    public async Task Connections_come_from_the_settings_file_and_their_strings_from_the_environment()
    {
        await using McpClient client = await StartAsync(WriteSettings());

        string text = Text(await client.CallToolAsync("list_connections"));

        Assert.Contains("| pg-ro | postgres | dbmcp-smoke.invalid:5432 | ro_x | prod_app | any | yes |", text);
        Assert.Contains("| needs-secret | postgres | dbmcp-smoke.invalid:5432 | dev_x | app | any | no |", text);
        Assert.Contains("| missing | postgres |", text);
        Assert.Contains("unavailable: no connection string", text);
        Assert.Contains("| ss-ro | sqlserver | dbmcp-smoke.invalid | ro_x | prod | any | yes | pretend SQL production | ok |", text);
        Assert.DoesNotContain("never-shown", text);
        Assert.DoesNotContain("ghost", text);
    }

    [Fact]
    public async Task SQL_Server_refuses_SET_PARSEONLY_and_a_read_only_write_without_connecting()
    {
        await using McpClient client = await StartAsync(WriteSettings());
        var clock = Stopwatch.StartNew();

        CallToolResult parseOnly = await client.CallToolAsync("execute_query", new Dictionary<string, object?>
        {
            ["connection"] = "ss-ro",
            ["query"] = "SET PARSEONLY ON; CREATE TABLE dbo.x (i int); SET PARSEONLY OFF;",
        });
        CallToolResult write = await client.CallToolAsync("execute_query", new Dictionary<string, object?>
        {
            ["connection"] = "ss-ro",
            ["query"] = "EXEC dbo.usp_cleanup",
        });

        Assert.True(parseOnly.IsError);
        Assert.Contains("SET PARSEONLY is refused on every connection", Text(parseOnly));
        Assert.True(write.IsError);
        Assert.Contains("Refused, and nothing was sent", Text(write));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task A_read_only_connection_refuses_a_write_without_connecting()
    {
        await using McpClient client = await StartAsync(WriteSettings());
        var clock = Stopwatch.StartNew();

        CallToolResult result = await client.CallToolAsync("execute_query", new Dictionary<string, object?>
        {
            ["connection"] = "pg-ro",
            ["query"] = "UPDATE orders SET paid = true",
        });

        Assert.True(result.IsError);
        Assert.Contains("Refused, and nothing was sent", Text(result));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task An_unavailable_connection_says_why()
    {
        await using McpClient client = await StartAsync(WriteSettings());

        CallToolResult result = await client.CallToolAsync("list_databases", new Dictionary<string, object?> { ["connection"] = "missing" });

        Assert.True(result.IsError);
        Assert.Contains("connection 'missing' is unavailable: no connection string", Text(result));
    }

    [Theory]
    [InlineData(new string[0], 64)]
    [InlineData(new[] { "serve" }, 64)]
    [InlineData(new[] { "run", "--settings", "x.json" }, 64)]
    [InlineData(new[] { "serve", "--settings", "no-such-file.json" }, 1)]
    public async Task Bad_arguments_and_a_missing_file_exit_without_serving(string[] args, int exitCode)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = _folder };
        start.ArgumentList.Add(ServerDll);
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(start)!;
        string stdout = await process.StandardOutput.ReadToEndAsync();
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(exitCode, process.ExitCode);
        Assert.Equal("", stdout);
        Assert.NotEqual("", stderr.Trim());
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}

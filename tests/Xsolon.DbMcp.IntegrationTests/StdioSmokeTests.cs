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

    private async Task<McpClient> StartAsync(string settings, Action<string>? stderr = null) =>
        await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "dbmcp-smoke",
            Command = "dotnet",
            Arguments = [ServerDll, "serve", "--settings", settings],
            WorkingDirectory = _folder,
            StandardErrorLines = stderr,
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

    /// <summary>
    /// Issue 29: arguments the SDK couldn't bind came back as "An error occurred invoking …", and stderr got the
    /// binding exception with its stack trace. Each now says what the argument takes, and stderr stays clean. What
    /// binds reaches the tool as before: here the tool finds the connection unavailable before it opens anything.
    /// </summary>
    [Fact]
    public async Task Arguments_that_dont_bind_say_what_they_take_and_log_nothing()
    {
        var stderr = new System.Collections.Concurrent.ConcurrentQueue<string>();
        (string Tool, string Arguments, string Said)[] refused =
        [
            ("list_databases", "{}", "connection is missing. A connection name, from list_connections."),
            ("execute_query", """{"connection":"missing"}""", "query is missing. The SQL to run. Several statements may run in one call, except on a read-only Postgres connection."),
            ("describe_object", """{"connection":"missing"}""", "objectName is missing. schema.name, for example public.orders. A bare name works when only one schema has it."),
            ("execute_query", """{"connection":"missing","query":"SELECT 1","maxRows":"abc"}""", "maxRows must be a whole number, such as 100, not a string."),
            ("execute_query", """{"connection":"missing","query":"SELECT 1","maxRows":2.5}""", "maxRows must be a whole number, such as 100, not a number with a fraction."),
            ("execute_query", """{"connection":"missing","query":42}""", "query must be a string, not a number."),
            ("explain_query", """{"connection":"missing","query":"SELECT 1","analyze":"true"}""", "analyze must be true or false, not a string."),
            ("list_objects", """{"connection":"missing","kind":["table"]}""", "kind must be a string, not an array."),
        ];
        (string Tool, string Arguments)[] bound =
        [
            ("execute_query", """{"connection":"missing","query":"SELECT 1","maxRows":"10","maxCellLength":"-10","timeoutSeconds":-5,"database":null,"limit":5}"""),
            ("execute_query", """{"connection":"missing","query":"SELECT 1","maxRows":"+10"}"""),
            ("execute_query", """{"connection":"missing","query":null,"maxRows":null}"""),
            ("explain_query", """{"connection":"missing","query":"SELECT 1","analyze":null}"""),
            ("explain_query", """{"connection":"missing","query":"SELECT 1","analyze":true}"""),
            ("list_objects", """{"connection":"missing","database":null,"schema":null,"kind":null,"nameLike":null}"""),
            ("describe_object", """{"connection":"missing","objectName":null}"""),
            ("list_schemas", """{"connection":"missing","database":null}"""),
            ("list_databases", """{"connection":"missing"}"""),
        ];

        await using (McpClient client = await StartAsync(WriteSettings(), stderr.Enqueue))
        {
            foreach ((string tool, string arguments, string said) in refused)
            {
                CallToolResult result = await client.CallToolAsync(tool, Arguments(arguments));

                Assert.True(result.IsError, arguments);
                Assert.Equal(said, Text(result));
            }

            foreach ((string tool, string arguments) in bound)
            {
                CallToolResult result = await client.CallToolAsync(tool, Arguments(arguments));

                Assert.True(result.IsError, arguments);
                Assert.StartsWith("connection 'missing' is unavailable", Text(result));
            }
        }

        Assert.DoesNotContain(stderr, line => line.Contains("exception", StringComparison.OrdinalIgnoreCase) || line.TrimStart().StartsWith("at ", StringComparison.Ordinal));
        Assert.DoesNotContain(stderr, line => line.Contains("fail:", StringComparison.Ordinal));
    }

    private static Dictionary<string, object?> Arguments(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());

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
    [InlineData(new[] { "check" }, 64)]
    [InlineData(new[] { "check", "--settings", "no-such-file.json" }, 1)]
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
        if (exitCode == 64)
        {
            // Issue 31: the usage line named the assembly, Xsolon.DbMcp, not the command a user runs.
            Assert.Equal("usage: dbmcp serve --settings <file>\n       dbmcp check --settings <file>", stderr.Trim().ReplaceLineEndings("\n"));
        }
    }

    /// <summary>Issue 24: dbmcp check prints its report on stdout, logs nothing else, and its exit code says that a
    /// connection wasn't checked. It needs no database: the connection has no string.</summary>
    [Fact]
    public async Task Check_reports_on_stdout_and_exits_with_what_it_found()
    {
        string settings = Path.Combine(_folder, "check.json");
        File.WriteAllText(settings, """{ "Connections": { "missing": { "Engine": "postgres", "ReadOnly": true } } }""");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = _folder };
        foreach (string arg in new[] { ServerDll, "check", "--settings", settings })
        {
            start.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(start)!;
        string stdout = await process.StandardOutput.ReadToEndAsync();
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(3, process.ExitCode);
        Assert.Equal("", stderr);
        Assert.Equal(
            "missing (postgres, read-only): unavailable: no connection string: the settings file gives none and " +
            "DBMCP_Connections__missing__ConnectionString isn't set\n" +
            "\n" +
            "No read-only connection checked has a login that can write, as far as its roles and grants show.\n" +
            "Not checked, in whole or in part: missing.\n",
            stdout.ReplaceLineEndings("\n"));
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}

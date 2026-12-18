using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Output;
using Xsolon.DbMcp.Tools;

namespace Xsolon.DbMcp;

/// <summary>
/// <c>dbmcp serve --settings &lt;file&gt;</c>: a stdio MCP server over the connections the settings file names. It
/// never connects at startup; every tool call opens its own connection and closes it.
/// <c>dbmcp check --settings &lt;file&gt;</c>: a report, for a terminal, of what each connection's login can do.
/// </summary>
internal static class Program
{
    internal const int ExitUsage = 64;
    internal const int ExitSettings = 1;
    internal const int ExitCancelled = 130;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 3 || args[0] is not ("serve" or "check") || args[1] != "--settings")
        {
            Console.Error.WriteLine("usage: dbmcp serve --settings <file>");
            Console.Error.WriteLine("       dbmcp check --settings <file>");
            return ExitUsage;
        }

        string version = Version();
        DbMcpSettings settings;
        try
        {
            settings = DbMcpSettings.Load(args[2], Environment.GetEnvironmentVariable);
        }
        catch (SettingsException ex)
        {
            Console.Error.WriteLine("dbmcp: " + ex.Message);
            return ExitSettings;
        }

        foreach (string warning in settings.Warnings)
        {
            Console.Error.WriteLine("dbmcp: " + warning);
        }

        var registry = new ConnectionRegistry(settings, [new PostgresEngine(), new SqlServerEngine()]);
        if (args[0] == "check")
        {
            return await CheckAsync(registry).ConfigureAwait(false);
        }

        Console.Error.WriteLine(registry.StartupSummary(version));

        // The empty builder adds no configuration source: no appsettings.json from the working folder, no environment
        // variables, no command line. The settings file above is the only configuration.
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());

        // stdio carries JSON-RPC on stdout: every log line goes to stderr.
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);

        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(settings.Limits);
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton<ConnectionGate>();
        builder.Services.AddSingleton(new ResultFormatter(settings.Limits));
        builder.Services.AddSingleton<ToolRunner>();

        // Per class, never WithToolsFromAssembly. The argument must be statically typed IEnumerable<Type>: a bare
        // Type[] binds the SDK's generic WithTools<T>(builder, T) overload and silently registers nothing.
        IEnumerable<Type> toolTypes = [typeof(DatabaseTools)];
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "dbmcp", Version = version };
                options.ServerInstructions = ServerInstructions.Build(registry.Connections);
            })
            .WithStdioServerTransport()
            .WithTools(toolTypes)
            .WithRequestFilters(filters => filters.AddCallToolFilter(ArgumentCheck.Filter));

        await builder.Build().RunAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// The report goes to stdout: check is a command for a terminal, not the MCP server, and serves no protocol. Its
    /// exit code says whether a read-only connection's login can write (2) or something wasn't checked (3).
    /// </summary>
    private static async Task<int> CheckAsync(ConnectionRegistry registry)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        Console.CancelKeyPress += stop;
        try
        {
            return await LoginCheck.RunAsync(registry, new ConnectionGate(), Console.Out, cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.Error.WriteLine("dbmcp: check cancelled");
            return ExitCancelled;
        }
        finally
        {
            Console.CancelKeyPress -= stop;
        }
    }

    /// <summary>The csproj's Version, without the build's +commit suffix.</summary>
    internal static string Version()
    {
        string? informational = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        int plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }
}

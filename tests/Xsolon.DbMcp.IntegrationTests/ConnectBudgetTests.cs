using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>
/// Issues 25 and 37: a budget that runs out while the call connects, with each real provider, against a local listener
/// that takes the connection and never answers, so the provider waits for the server's first reply. The connect timeout
/// is far longer than the budget. No database is needed.
/// </summary>
public sealed class ConnectBudgetTests
{
    /// <summary>The call ends near its 2 s budget, not at the 20 s connect timeout. SqlClient stops when the budget's
    /// token is cancelled. Npgsql 11 ignores the token once the TCP connection is up and stops at its connect timeout,
    /// which the gate cuts to the budget's 2 s plus a quarter second, rounded up: 3 s.</summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task A_budget_that_runs_out_while_connecting_says_so(string engine)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var held = new List<Socket>();
        using var stop = new CancellationTokenSource();
        Task accepting = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    held.Add(await listener.AcceptSocketAsync(stop.Token));
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        string connectionString = engine == "postgres"
            ? $"Host=127.0.0.1;Port={port};Username=silent_user;Password=Silent-test-1;Database=silent_db"
            : $"Server=127.0.0.1,{port};User ID=silent_user;Password=Silent-test-1;Database=silent_db;TrustServerCertificate=true";
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object> { ["silent"] = new { Engine = engine, ConnectionString = connectionString } },
            ["Limits"] = new { CommandTimeoutSeconds = 1, ToolCallTimeoutSeconds = 2, ConnectTimeoutSeconds = 20 },
        });
        var runner = new ToolRunner(
            new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [new PostgresEngine(), new SqlServerEngine()]),
            new ConnectionGate());

        var clock = Stopwatch.StartNew();
        McpException ex = await Assert.ThrowsAsync<McpException>(() =>
            runner.ExecuteQueryAsync("silent", "SELECT 1", null, null, null, null, CancellationToken.None));
        clock.Stop();
        stop.Cancel();
        await accepting;
        listener.Stop();
        foreach (Socket socket in held)
        {
            socket.Dispose();
        }

        Assert.NotEmpty(held);
        Assert.StartsWith("timed out after 2 s connecting to 127.0.0.1", ex.Message);
        Assert.EndsWith("as silent_user (connection 'silent'). Nothing was sent.", ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4.5), $"the call took {clock.Elapsed}");
    }
}

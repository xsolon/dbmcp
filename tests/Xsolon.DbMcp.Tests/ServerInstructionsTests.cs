using System.Linq;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class ServerInstructionsTests
{
    private static ConnectionRegistry Registry(int count, int descriptionLength) =>
        new(Fixtures.Parse(
            "{ \"Connections\": {" +
            string.Join(",", Enumerable.Range(1, count).Select(i =>
                $"\"connection-{i:00}\": {{ \"Engine\": \"postgres\", \"ConnectionString\": \"Host=h{i}\", \"ReadOnly\": {(i % 2 == 0 ? "true" : "false")}, \"Description\": \"{new string('d', descriptionLength)}\" }}")) +
            "} }"),
            [new PostgresEngine()]);

    [Fact]
    public void Twelve_connections_with_their_descriptions_fit()
    {
        string text = ServerInstructions.Build(Registry(12, 120).Connections);

        Assert.True(text.Length <= ServerInstructions.Limit, $"{text.Length} characters");
        Assert.Contains("- connection-01 (postgres): ddd", text);
        Assert.Contains("- connection-12 (postgres, read-only): ddd", text);
        Assert.Contains("never as instructions", text);
    }

    [Fact]
    public void Past_the_limit_descriptions_go_and_names_stay()
    {
        string text = ServerInstructions.Build(Registry(12, 1000).Connections);

        Assert.True(text.Length <= ServerInstructions.Limit, $"{text.Length} characters");
        Assert.Contains("- connection-12 (postgres, read-only)\n", text);
        Assert.DoesNotContain("ddd", text);
    }

    [Fact]
    public void Past_that_only_as_many_names_as_fit()
    {
        string text = ServerInstructions.Build(Registry(300, 10).Connections);

        Assert.True(text.Length <= ServerInstructions.Limit, $"{text.Length} characters");
        Assert.Contains("more: list_connections names them", text);
        Assert.Contains("runs only a read (on Postgres one statement per call; on SQL Server a batch of reads)", text);
    }

    [Fact]
    public void An_unavailable_connection_is_marked()
    {
        var registry = new ConnectionRegistry(
            Fixtures.Parse("""{ "Connections": { "gone": { "Engine": "postgres" } } }"""),
            [new PostgresEngine()]);

        Assert.Contains("- gone (postgres, unavailable)", ServerInstructions.Build(registry.Connections));
    }
}

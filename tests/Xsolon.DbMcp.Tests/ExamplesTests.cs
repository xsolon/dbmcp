using System;
using System.IO;
using System.Linq;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.Tests;

/// <summary>
/// The sample settings files under examples/ (copied beside the tests) load with no warning and every connection
/// usable, through the real engines, so a sample the README points to can't go stale.
/// </summary>
public class ExamplesTests
{
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "examples");

    public static TheoryData<string> Files()
    {
        var files = new TheoryData<string>();
        foreach (string file in Directory.GetFiles(Folder, "*.jsonc").Order(StringComparer.Ordinal))
        {
            files.Add(Path.GetFileName(file));
        }

        return files;
    }

    [Fact]
    public void There_are_samples_to_check()
    {
        Assert.NotEmpty(Files());
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void A_sample_loads_cleanly(string file)
    {
        // A connection the sample leaves without a string gets one from the environment, as a launcher would set it.
        // The keywords parse on both engines.
        DbMcpSettings settings = DbMcpSettings.Load(
            Path.Combine(Folder, file),
            name => name.StartsWith("DBMCP_Connections__", StringComparison.Ordinal) ? "Server=example.invalid;User ID=reader;Password=x" : null);
        var registry = new ConnectionRegistry(settings, [new PostgresEngine(), new SqlServerEngine()]);

        Assert.Empty(settings.Warnings);
        Assert.NotEmpty(registry.Connections);
        Assert.All(registry.Connections, c => Assert.True(c.IsAvailable, $"{c.Name}: {c.Problem}"));
    }
}

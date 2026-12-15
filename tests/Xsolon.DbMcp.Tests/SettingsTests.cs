using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xsolon.DbMcp.Configuration;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class SettingsTests
{
    private const string TwoConnections = """
        {
          // comments and trailing commas are allowed
          "Connections": {
            "pg-dev": { "Engine": "postgres", "Description": "dev and test" },
            "pg-prod": {
              "Engine": "postgres",
              "ConnectionString": "Host=prod;Username=ro_x",
              "ReadOnly": true,
              "Description": "PRODUCTION",
            },
          },
          "Limits": { "MaxRows": 100, "CommandTimeoutSeconds": 60 }
        }
        """;

    [Fact]
    public void File_and_environment_bind()
    {
        DbMcpSettings settings = Fixtures.Parse(TwoConnections, new Dictionary<string, string>
        {
            ["DBMCP_Connections__pg-dev__ConnectionString"] = "Host=pg1;Username=dev_x",
        });

        Assert.Equal(["pg-dev", "pg-prod"], settings.Connections.Select(c => c.Name));
        ConnectionSettings pg1 = settings.Connections[0];
        Assert.True(pg1.IsAvailable);
        Assert.Equal("Host=pg1;Username=dev_x", pg1.ConnectionString);
        Assert.False(pg1.ReadOnly);
        Assert.Equal("dev and test", pg1.Description);

        ConnectionSettings prod = settings.Connections[1];
        Assert.True(prod.IsAvailable);
        Assert.True(prod.ReadOnly);
        Assert.Equal("Host=prod;Username=ro_x", prod.ConnectionString);

        Assert.Equal(100, settings.Limits.MaxRows);
        Assert.Equal(60, settings.Limits.CommandTimeoutSeconds);
        Assert.Equal(40000, settings.Limits.MaxOutputChars);
        Assert.Empty(settings.Warnings);
    }

    [Fact]
    public void Only_connection_string_variables_for_connections_without_one_are_read()
    {
        var asked = new List<string>();
        DbMcpSettings settings = DbMcpSettings.Parse(TwoConnections, name =>
        {
            asked.Add(name);
            return name switch
            {
                "DBMCP_Connections__pg-dev__ConnectionString" => "Host=pg1",
                "DBMCP_Connections__pg-prod__ReadOnly" => "false",
                "DBMCP_Connections__pg-prod__Databases" => "[\"anything\"]",
                "DBMCP_Connections__pg-prod__Databases__0" => "anything",
                "DBMCP_Connections__pg-prod__ConnectionString" => "Host=elsewhere",
                "DBMCP_Connections__ghost__ConnectionString" => "Host=ghost",
                _ => null,
            };
        });

        // One lookup: the connection the file gives no string. Never ReadOnly or Databases, never a name the file
        // lacks, never a connection whose string the file already gives.
        Assert.Equal(["DBMCP_Connections__pg-dev__ConnectionString"], asked);
        Assert.True(settings.Connections.Single(c => c.Name == "pg-prod").ReadOnly);
        Assert.Null(settings.Connections.Single(c => c.Name == "pg-prod").Databases);
        Assert.Equal("Host=prod;Username=ro_x", settings.Connections.Single(c => c.Name == "pg-prod").ConnectionString);
        Assert.DoesNotContain(settings.Connections, c => c.Name == "ghost");
    }

    [Fact]
    public void An_appsettings_file_beside_it_is_not_read()
    {
        string folder = Directory.CreateTempSubdirectory("dbmcp-settings-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "appsettings.json"),
                """{ "Connections": { "ghost": { "Engine": "postgres", "ConnectionString": "Host=ghost" } } }""");
            string path = Path.Combine(folder, "db.json");
            File.WriteAllText(path, """{ "Connections": { "real": { "Engine": "postgres", "ConnectionString": "Host=real" } } }""");

            DbMcpSettings settings = DbMcpSettings.Load(path, _ => null);

            Assert.Equal(["real"], settings.Connections.Select(c => c.Name));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{ "Engine": "postgres" }""", "no connection string: the settings file gives none and DBMCP_Connections__c__ConnectionString isn't set")]
    [InlineData("""{ "Engine": "mysql", "ConnectionString": "x" }""", "unknown engine 'mysql' (postgres or sqlserver)")]
    [InlineData("""{ "ConnectionString": "x" }""", "it names no Engine")]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "x", "ReadOnly": "true" }""", "ReadOnly must be true or false")]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "x", "ReadOnlyy": true }""", "unknown setting 'ReadOnlyy'")]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "x", "Database": ["a"] }""", "unknown setting 'Database'")]
    [InlineData("""{ "Engine": 5, "ConnectionString": "x" }""", "Engine must be a string")]
    [InlineData("""[ "postgres" ]""", "its settings must be a JSON object")]
    public void A_bad_connection_is_unavailable_with_its_reason(string connection, string reason)
    {
        DbMcpSettings settings = Fixtures.Parse($$"""{ "Connections": { "c": {{connection}}, "ok": { "Engine": "postgres", "ConnectionString": "x" } } }""");

        ConnectionSettings bad = settings.Connections.Single(c => c.Name == "c");
        Assert.False(bad.IsAvailable);
        Assert.Contains(reason, bad.Problem);
        Assert.True(settings.Connections.Single(c => c.Name == "ok").IsAvailable);
    }

    [Theory]
    [InlineData("Customer")]
    [InlineData("1db")]
    [InlineData("db_1")]
    [InlineData("db.1")]
    [InlineData("a-very-long-connection-name-of-forty-one-c")]
    public void A_name_that_breaks_the_rule_is_unavailable(string name)
    {
        DbMcpSettings settings = Fixtures.Parse($$"""{ "Connections": { "{{name}}": { "Engine": "postgres", "ConnectionString": "x" } } }""",
            new Dictionary<string, string> { [DbMcpSettings.ConnectionStringVariable(name)] = "y" });

        Assert.False(settings.Connections.Single().IsAvailable);
        Assert.Contains("its name breaks the rule", settings.Connections.Single().Problem);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("sql1")]
    [InlineData("pg-dev")]
    [InlineData("a-forty-character-connection-name-is-oka")]
    public void A_name_within_the_rule_is_fine(string name)
    {
        DbMcpSettings settings = Fixtures.Parse($$"""{ "Connections": { "{{name}}": { "Engine": "postgres", "ConnectionString": "x" } } }""");

        Assert.True(settings.Connections.Single().IsAvailable);
    }

    [Fact]
    public void A_name_given_twice_makes_the_second_unavailable()
    {
        DbMcpSettings settings = Fixtures.Parse("""
            { "Connections": {
                "c": { "Engine": "postgres", "ConnectionString": "one" },
                "c": { "Engine": "postgres", "ConnectionString": "two" } } }
            """);

        Assert.True(settings.Connections[0].IsAvailable);
        Assert.Contains("more than once", settings.Connections[1].Problem);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "Limits": {} }""")]
    [InlineData("""{ "Connections": [] }""")]
    public void A_file_that_is_no_settings_file_is_fatal(string json)
    {
        Assert.Throws<SettingsException>(() => Fixtures.Parse(json));
    }

    /// <summary>The JSON parser's own message quotes the character it stopped at, here the first of a password after
    /// an unescaped quote.</summary>
    [Fact]
    public void A_file_that_isnt_json_is_fatal_and_named_by_place_without_quoting_it()
    {
        SettingsException ex = Assert.Throws<SettingsException>(() => Fixtures.Parse(
            """{ "Connections": { "pg": { "Engine": "postgres", "ConnectionString": "Host=h;Password=ab"Zq7Kx9Wv" } } }"""));

        Assert.StartsWith("the settings file isn't valid JSON at line 1, byte 90 of the line.", ex.Message);
        Assert.DoesNotContain("'Z'", ex.Message);
        Assert.DoesNotContain("zq7", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_missing_file_is_fatal()
    {
        SettingsException ex = Assert.Throws<SettingsException>(() =>
            DbMcpSettings.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "db.json"), _ => null));

        Assert.Contains("can't read the settings file", ex.Message);
    }

    [Fact]
    public void Unknown_settings_and_bad_limits_are_warnings_and_defaults()
    {
        DbMcpSettings settings = Fixtures.Parse("""
            { "Connections": {}, "Extra": 1,
              "Limits": { "MaxRows": -5, "MaxCellLength": "big", "Bogus": 3, "ConnectTimeoutSeconds": 5000 } }
            """);

        Assert.Equal(200, settings.Limits.MaxRows);
        Assert.Equal(500, settings.Limits.MaxCellLength);
        Assert.Equal(LimitSettings.ConnectTimeoutMaximum, settings.Limits.ConnectTimeoutSeconds);
        Assert.Contains(settings.Warnings, w => w.Contains("unknown setting 'Extra'"));
        Assert.Contains(settings.Warnings, w => w.Contains("Limits.MaxRows"));
        Assert.Contains(settings.Warnings, w => w.Contains("Limits.MaxCellLength"));
        Assert.Contains(settings.Warnings, w => w.Contains("unknown limit 'Bogus'"));
        Assert.Contains(settings.Warnings, w => w.Contains("capped at 1024"));
    }

    [Fact]
    public void Inconsistent_limits_are_put_right()
    {
        DbMcpSettings settings = Fixtures.Parse("""
            { "Connections": {},
              "Limits": { "CommandTimeoutSeconds": 200, "CommandTimeoutCeilingSeconds": 100, "ToolCallTimeoutSeconds": 150,
                          "MaxRows": 9000, "MaxCellLength": 50000 } }
            """);

        Assert.Equal(200, settings.Limits.CommandTimeoutCeilingSeconds);
        Assert.Equal(220, settings.Limits.ToolCallTimeoutSeconds);
        Assert.Equal(9000, settings.Limits.MaxRowsCeiling);
        Assert.Equal(40000, settings.Limits.MaxCellLength);
    }

    [Fact]
    public void The_call_budget_stretches_with_the_call_timeout()
    {
        var limits = new LimitSettings();

        Assert.Equal(110, limits.CallBudgetSeconds(90));
        Assert.Equal(110, limits.CallBudgetSeconds(30));
        Assert.Equal(320, limits.CallBudgetSeconds(300));
    }
}

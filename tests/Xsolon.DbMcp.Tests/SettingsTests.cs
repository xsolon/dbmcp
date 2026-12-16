using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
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
    [InlineData("""{ "Engine": "mysql", "ConnectionString": "x" }""", "its Engine is neither postgres nor sqlserver")]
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

    /// <summary>Issue 27: the first entry, writable, was served and the second, read-only, was unavailable. Either may be
    /// the one meant, so neither is served, and the other connections still are.</summary>
    [Fact]
    public void A_name_given_twice_makes_every_entry_of_it_unavailable()
    {
        DbMcpSettings settings = Fixtures.Parse("""
            { "Connections": {
                "dup": { "Engine": "postgres", "ConnectionString": "Host=dev" },
                "ok": { "Engine": "postgres", "ConnectionString": "Host=ok" },
                "dup": { "Engine": "postgres", "ConnectionString": "Host=prod", "ReadOnly": true },
                "tri": { "Engine": "postgres", "ConnectionString": "x" },
                "tri": { "Engine": "postgres", "ConnectionString": "x" },
                "tri": { "Engine": "postgres", "ConnectionString": "x" } } }
            """);

        Assert.All(settings.Connections.Where(c => c.Name == "dup"), c =>
        {
            Assert.False(c.IsAvailable);
            Assert.Equal("the settings file gives its name twice, so no connection of that name is served", c.Problem);
        });
        Assert.All(settings.Connections.Where(c => c.Name == "tri"), c =>
            Assert.Equal("the settings file gives its name 3 times, so no connection of that name is served", c.Problem));
        Assert.True(settings.Connections.Single(c => c.Name == "ok").IsAvailable);
    }

    [Fact]
    public void A_name_given_twice_is_served_by_neither_entry()
    {
        var registry = new ConnectionRegistry(Fixtures.Parse("""
            { "Connections": {
                "dup": { "Engine": "postgres", "ConnectionString": "Host=dev" },
                "dup": { "Engine": "postgres", "ConnectionString": "Host=prod", "ReadOnly": true } } }
            """), [new PostgresEngine()]);

        ModelContextProtocol.McpException ex = Assert.Throws<ModelContextProtocol.McpException>(() => registry.Get("dup"));

        Assert.StartsWith("connection 'dup' is unavailable: the settings file gives its name twice", ex.Message);
    }

    /// <summary>Issue 27: setting names ignore case, and the later one won, so "ReadOnly": true, "readonly": false
    /// served a writable connection without a word.</summary>
    [Theory]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "x", "ReadOnly": true, "readonly": false }""", "it sets ReadOnly twice, as ReadOnly and readonly, and dbmcp can't tell which value is meant")]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "x", "ReadOnly": true, "ReadOnly": true }""", "it sets ReadOnly twice, and dbmcp can't tell which value is meant")]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "x", "Databases": ["a"], "DATABASES": ["b"], "databases": ["a"] }""", "it sets Databases 3 times, as Databases, DATABASES and databases,")]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "Host=a", "connectionString": "Host=b" }""", "it sets ConnectionString twice, as ConnectionString and connectionString,")]
    [InlineData("""{ "Engine": "postgres", "engine": "sqlserver", "ConnectionString": "x" }""", "it sets Engine twice, as Engine and engine,")]
    [InlineData("""{ "Engine": "postgres", "ConnectionString": "x", "Description": "a", "Description": "b" }""", "it sets Description twice,")]
    public void A_setting_given_twice_makes_its_connection_unavailable(string connection, string reason)
    {
        DbMcpSettings settings = Fixtures.Parse($$"""{ "Connections": { "c": {{connection}}, "ok": { "Engine": "postgres", "ConnectionString": "x" } } }""");

        ConnectionSettings bad = settings.Connections.Single(c => c.Name == "c");
        Assert.False(bad.IsAvailable);
        Assert.Contains(reason, bad.Problem);
        Assert.True(settings.Connections.Single(c => c.Name == "ok").IsAvailable);
    }

    [Fact]
    public void A_setting_given_twice_is_said_once_and_says_nothing_untrue()
    {
        DbMcpSettings settings = Fixtures.Parse("""
            { "Connections": { "c": { "Engine": "postgres", "ConnectionString": "x", "Foo": 1, "foo": 2, "ReadOnly": true, "readOnly": true } } }
            """);

        Assert.Equal(
            "it sets Foo twice, as Foo and foo, and dbmcp can't tell which value is meant; unknown setting 'Foo'; unknown setting 'foo'; " +
            "it sets ReadOnly twice, as ReadOnly and readOnly, and dbmcp can't tell which value is meant",
            settings.Connections.Single().Problem);
    }

    /// <summary>#31: the value of an unknown Engine was quoted on stderr, in list_connections and in the instructions.
    /// A connection string pasted into that field would have shown there.</summary>
    [Fact]
    public void An_unknown_engine_is_named_and_never_quoted()
    {
        DbMcpSettings settings = Fixtures.Parse("""
            { "Connections": { "c": { "Engine": "Host=h;Password=Zq7Kx9Wv", "ConnectionString": "x" } } }
            """);
        var registry = new ConnectionRegistry(settings, [new PostgresEngine()]);
        var runner = new Tools.ToolRunner(registry, new ConnectionGate());

        Assert.Equal("its Engine is neither postgres nor sqlserver", settings.Connections.Single().Problem);
        Assert.Equal("", settings.Connections.Single().Engine);
        Assert.DoesNotContain("Zq7", runner.ListConnections());
        Assert.DoesNotContain("Zq7", registry.StartupSummary("1.0.0"));
        Assert.DoesNotContain("Zq7", Tools.ServerInstructions.Build(registry.Connections));
        Assert.Contains("- c (unavailable)", Tools.ServerInstructions.Build(registry.Connections));
    }

    [Theory]
    [InlineData("""{ "Connections": { "a": { "Engine": "postgres", "ConnectionString": "x" } }, "Connections": { "a": { "Engine": "postgres", "ConnectionString": "x", "ReadOnly": true } } }""", "the settings file gives Connections twice, and dbmcp can't tell which one is meant. Give it once")]
    [InlineData("""{ "connections": {}, "Connections": {} }""", "the settings file gives connections twice, as connections and Connections,")]
    [InlineData("""{ "Connections": {}, "Limits": { "MaxRows": 10 }, "limits": { "MaxRows": 5000 } }""", "the settings file gives Limits twice, as Limits and limits,")]
    public void A_section_given_twice_is_fatal(string json, string message)
    {
        SettingsException ex = Assert.Throws<SettingsException>(() => Fixtures.Parse(json));

        Assert.StartsWith(message, ex.Message);
    }

    [Fact]
    public void A_limit_given_twice_warns_and_keeps_its_default()
    {
        DbMcpSettings settings = Fixtures.Parse("""
            { "Connections": {}, "Extra": 1, "extra": 2,
              "Limits": { "MaxRows": 10, "maxrows": 5000, "MaxCellLength": 100 } }
            """);

        Assert.Equal(200, settings.Limits.MaxRows);
        Assert.Equal(100, settings.Limits.MaxCellLength);
        Assert.Contains("the settings file gives Limits.MaxRows twice, as MaxRows and maxrows; its default applies", settings.Warnings);
        Assert.Single(settings.Warnings, w => w.Contains("MaxRows"));
        Assert.Single(settings.Warnings, w => w.Contains("unknown setting", StringComparison.Ordinal));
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
        Assert.Contains(settings.Warnings, w => w.Contains("Limits.ConnectTimeoutSeconds is capped at 1,024"));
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
        Assert.Equal(39300, settings.Limits.MaxCellLength);
        Assert.Contains("Limits.MaxCellLength is above 39,300, the longest value a reply of MaxOutputChars can show; lowered to it", settings.Warnings);
    }

    /// <summary>Issue 30: a limit had no maximum, and a large timeout made every call fail as the cancellation timer
    /// refused the budget. Each limit above its maximum is capped, with a warning.</summary>
    [Theory]
    [InlineData("CommandTimeoutSeconds", 86_400, "86,400")]
    [InlineData("CommandTimeoutCeilingSeconds", 86_400, "86,400")]
    [InlineData("ToolCallTimeoutSeconds", 86_400, "86,400")]
    [InlineData("ConnectTimeoutSeconds", 1024, "1,024")]
    [InlineData("MaxRows", 1_000_000, "1,000,000")]
    [InlineData("MaxRowsCeiling", 1_000_000, "1,000,000")]
    [InlineData("MaxCellLength", 10_000_000, "10,000,000")]
    [InlineData("MaxOutputChars", 10_000_000, "10,000,000")]
    public void A_limit_above_its_maximum_is_capped_with_a_warning(string name, int maximum, string said)
    {
        // A MaxCellLength is also lowered to the longest value a reply can show, so it goes with the largest MaxOutputChars.
        string also = name == "MaxCellLength" ? """, "MaxOutputChars": 10000000""" : "";
        DbMcpSettings settings = Fixtures.Parse($$"""{ "Connections": {}, "Limits": { "{{name}}": 2147483647{{also}} } }""");

        int value = (int)typeof(LimitSettings).GetProperty(name)!.GetValue(settings.Limits)!;
        Assert.Equal(name == "MaxCellLength" ? settings.Limits.CellLengthCeiling : maximum, value);
        Assert.Contains($"Limits.{name} is capped at {said}", settings.Warnings);
    }

    /// <summary>A whole number past an int is capped like any other, not treated as a bad value.</summary>
    [Theory]
    [InlineData("3000000000")]
    [InlineData("1e12")]
    [InlineData("99999999999999999999999")]
    public void A_whole_number_past_an_int_is_capped(string json)
    {
        DbMcpSettings settings = Fixtures.Parse($$"""{ "Connections": {}, "Limits": { "MaxRowsCeiling": {{json}} } }""");

        Assert.Equal(1_000_000, settings.Limits.MaxRowsCeiling);
        Assert.Equal(["Limits.MaxRowsCeiling is capped at 1,000,000"], settings.Warnings);
    }

    [Theory]
    [InlineData("2.5")]
    [InlineData("1e400")]
    [InlineData("\"86400\"")]
    public void A_limit_that_isnt_a_whole_number_keeps_its_default(string json)
    {
        DbMcpSettings settings = Fixtures.Parse($$"""{ "Connections": {}, "Limits": { "MaxRows": {{json}} } }""");

        Assert.Equal(200, settings.Limits.MaxRows);
        Assert.Equal(["Limits.MaxRows must be a whole number above 0; its default applies"], settings.Warnings);
    }

    /// <summary>Issue 31: a MaxOutputChars below the reply's room for notes was raised without a word, and messages
    /// quoted the smaller value.</summary>
    [Fact]
    public void A_MaxOutputChars_below_its_minimum_is_raised_with_a_warning()
    {
        DbMcpSettings settings = Fixtures.Parse("""{ "Connections": {}, "Limits": { "MaxOutputChars": 500, "MaxCellLength": 400 } }""");

        Assert.Equal(1200, settings.Limits.MaxOutputChars);
        Assert.Equal("1,200", settings.Limits.MaxOutputCharsText);
        Assert.Equal(400, settings.Limits.MaxCellLength);
        Assert.Equal(["Limits.MaxOutputChars is raised to its minimum, 1,200, which leaves room for the reply's notes"], settings.Warnings);
    }

    /// <summary>The largest limits leave a call's budget inside an int and inside what a cancellation timer takes.</summary>
    [Fact]
    public void The_largest_budget_fits_a_cancellation_timer()
    {
        var limits = new LimitSettings
        {
            CommandTimeoutSeconds = LimitSettings.TimeoutMaximum,
            CommandTimeoutCeilingSeconds = LimitSettings.TimeoutMaximum,
            ToolCallTimeoutSeconds = LimitSettings.TimeoutMaximum + 20,
        };
        var stretched = new LimitSettings
        {
            CommandTimeoutSeconds = 1,
            CommandTimeoutCeilingSeconds = LimitSettings.TimeoutMaximum,
            ToolCallTimeoutSeconds = LimitSettings.TimeoutMaximum,
        };

        foreach (int budget in new[] { limits.CallBudgetSeconds(LimitSettings.TimeoutMaximum), stretched.CallBudgetSeconds(LimitSettings.TimeoutMaximum) })
        {
            Assert.InRange(budget, 1, LimitSettings.TimeoutMaximum * 2);
            using var timer = new System.Threading.CancellationTokenSource();
            timer.CancelAfter(TimeSpan.FromSeconds(budget));
        }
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

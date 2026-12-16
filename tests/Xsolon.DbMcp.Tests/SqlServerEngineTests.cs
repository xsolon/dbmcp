using System;
using System.Data;
using System.Linq;
using Microsoft.Data.SqlClient;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class SqlServerEngineTests
{
    private const string Hostile = "x'; DROP TABLE y; --";

    private readonly SqlServerEngine _engine = new();

    /// <summary>Issue 30: the largest limits make a string, a connection and a command SqlClient takes.</summary>
    [Fact]
    public void The_largest_limits_make_a_string_SqlClient_takes()
    {
        var limits = new LimitSettings
        {
            CommandTimeoutSeconds = LimitSettings.TimeoutMaximum,
            ConnectTimeoutSeconds = LimitSettings.ConnectTimeoutMaximum,
        };

        string built = _engine.BuildConnectionString("Server=ss1.example;User ID=dev_x;Database=app", null, readOnly: true, limits);
        using var connection = (SqlConnection)_engine.CreateConnection(built);
        using var command = new SqlCommand("SELECT 1", connection) { CommandTimeout = LimitSettings.TimeoutMaximum };

        Assert.Equal(LimitSettings.TimeoutMaximum, new SqlConnectionStringBuilder(built).CommandTimeout);
        Assert.Equal(LimitSettings.ConnectTimeoutMaximum, connection.ConnectionTimeout);
        Assert.Equal(LimitSettings.TimeoutMaximum, command.CommandTimeout);
    }

    [Fact]
    public void The_database_is_swapped_in_and_the_policy_is_forced()
    {
        string configured = new SqlConnectionStringBuilder
        {
            DataSource = "sql1.corp.example",
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            InitialCatalog = "acme_dev_Orders",
            Pooling = true,
            MultipleActiveResultSets = true,
            ConnectRetryCount = 3,
            ConnectTimeout = 300,
            CommandTimeout = 0,
            ApplicationName = "dbmcp-sql",
        }.ConnectionString;
        var limits = new LimitSettings();

        var built = new SqlConnectionStringBuilder(_engine.BuildConnectionString(configured, "acme_test_Orders", readOnly: false, limits));

        Assert.Equal("acme_test_Orders", built.InitialCatalog);
        Assert.False(built.Pooling);
        Assert.False(built.MultipleActiveResultSets);
        Assert.Equal(0, built.ConnectRetryCount);
        Assert.Equal(limits.ConnectTimeoutSeconds, built.ConnectTimeout);
        Assert.Equal(limits.CommandTimeoutSeconds, built.CommandTimeout);
        Assert.Equal("dbmcp-sql", built.ApplicationName);
        Assert.Equal("sql1.corp.example", built.DataSource);
        Assert.True(built.IntegratedSecurity);
        Assert.True(built.TrustServerCertificate);
    }

    [Fact]
    public void A_password_survives_and_the_default_application_name_becomes_dbmcp()
    {
        string configured = new SqlConnectionStringBuilder { DataSource = "h", UserID = "u", Password = "p;w\"o'rd" }.ConnectionString;

        var built = new SqlConnectionStringBuilder(_engine.BuildConnectionString(configured, null, false, new LimitSettings()));

        Assert.Equal("p;w\"o'rd", built.Password);
        Assert.Equal("dbmcp", built.ApplicationName);
        Assert.True(string.IsNullOrEmpty(built.InitialCatalog));
    }

    [Fact]
    public void A_read_only_connection_asks_for_no_read_only_intent()
    {
        // ApplicationIntent=ReadOnly routes or refuses on an availability group; the rule here is the read check.
        var built = new SqlConnectionStringBuilder(_engine.BuildConnectionString("Server=h;Integrated Security=true", null, readOnly: true, new LimitSettings()));

        Assert.Equal(ApplicationIntent.ReadWrite, built.ApplicationIntent);
    }

    [Fact]
    public void The_target_never_shows_the_password()
    {
        ConnectionTarget target = _engine.Describe("Server=sql1,1433;Database=acme_prod_Orders;User ID=ro_x;Password=secret");

        Assert.Equal("sql1,1433", target.Server);
        Assert.Equal("ro_x", target.Login);
        Assert.Equal("acme_prod_Orders", target.Database);
        Assert.DoesNotContain("secret", target.ToString());
    }

    [Fact]
    public void Integrated_security_shows_who_the_server_runs_as_and_a_server_level_string_has_no_database()
    {
        ConnectionTarget target = _engine.Describe("Server=sql1.corp.example;Integrated Security=true;TrustServerCertificate=true");

        string expected = OperatingSystem.IsWindows()
            ? $"{Environment.UserDomainName}\\{Environment.UserName} (Windows)"
            : $"{Environment.UserName} (Kerberos)";
        Assert.Equal(expected, target.Login);
        Assert.Null(target.Database);
    }

    [Fact]
    public void Listing_goes_through_the_own_database_or_master()
    {
        Assert.Equal("acme_dev_Orders", _engine.DatabaseForListing("Server=h;Database=acme_dev_Orders"));
        Assert.Equal("master", _engine.DatabaseForListing("Server=h"));
    }

    [Fact]
    public void Databases_are_listed_when_the_login_may_open_them_user_ones_first()
    {
        string text = SqlServerEngine.ListDatabasesQuery.Text;

        Assert.Contains("HAS_DBACCESS(name) = 1", text);
        Assert.Contains("state_desc = 'ONLINE'", text);
        Assert.Contains("ORDER BY CASE WHEN database_id <= 4 THEN 1 ELSE 0 END, name", text);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, _engine.DatabaseNameComparer);
    }

    [Fact]
    public void The_gate_key_is_the_connection_and_database()
    {
        string dev = _engine.GateKey("sql1", "Server=sql1", "acme_dev_Orders");
        string devOtherCase = _engine.GateKey("sql1", "Server=sql1", "ACME_DEV_orders");
        string test = _engine.GateKey("sql1", "Server=sql1", "acme_test_Orders");
        string otherConnection = _engine.GateKey("sql-old", "Server=sql1", "acme_dev_Orders");

        Assert.Equal(dev, devOtherCase);
        Assert.NotEqual(dev, test);
        Assert.NotEqual(dev, otherConnection);
    }

    [Theory]
    [InlineData(53, true)]
    [InlineData(233, true)]
    [InlineData(10053, true)]
    [InlineData(10054, true)]
    [InlineData(10060, true)]
    [InlineData(18456, false)]
    [InlineData(4060, false)]
    [InlineData(SqlServerEngine.TimeoutNumber, false)]
    public void Transient_failures_to_open(int number, bool transient)
    {
        Assert.Equal(transient, SqlServerEngine.IsTransientNumber(number));
    }

    [Fact]
    public void Other_exceptions_are_neither_transient_nor_timeouts()
    {
        Assert.False(_engine.IsTransientConnectFailure(new InvalidOperationException()));
        Assert.False(_engine.IsCommandTimeout(new TimeoutException()));
        Assert.Equal("plain", _engine.DescribeFailure(new InvalidOperationException("plain")));
    }

    [Fact]
    public void An_error_reads_as_SQL_Server_tools_show_it()
    {
        Assert.Equal(
            "Msg 208, Level 16, State 1, Line 1: Invalid object name 'dbo.nope'.",
            SqlServerEngine.FormatError(208, 16, 1, "", 1, "Invalid object name 'dbo.nope'."));
        Assert.Equal(
            "Msg 229, Level 14, State 5, Procedure dbo.p, Line 3: The UPDATE permission was denied.",
            SqlServerEngine.FormatError(229, 14, 5, "dbo.p", 3, "The UPDATE permission was denied."));
    }

    [Fact]
    public void Hostile_names_reach_the_database_as_parameter_values()
    {
        SqlQuery objects = _engine.ListObjects(Hostile, "table", Hostile, 5001);
        SqlQuery resolve = SqlServerEngine.ResolveObject(new ObjectName(Hostile, Hostile));

        foreach (SqlQuery query in new[] { objects, resolve })
        {
            Assert.DoesNotContain("DROP TABLE", query.Text);
            Assert.Contains(query.Arguments, a => Equals(a.Value, Hostile));
        }

        using var connection = new SqlConnection();
        using var command = (SqlCommand)_engine.CreateCommand(connection, objects, 30);
        Assert.Equal(objects.Text, command.CommandText);
        Assert.Equal(30, command.CommandTimeout);
        SqlParameter schema = command.Parameters["@schema"];
        Assert.Equal(Hostile, schema.Value);
        Assert.Equal(SqlDbType.NVarChar, schema.SqlDbType);
        SqlParameter limit = command.Parameters["@limit"];
        Assert.Equal(5001, limit.Value);
        Assert.Equal(SqlDbType.Int, limit.SqlDbType);
    }

    [Fact]
    public void A_missing_filter_is_a_typed_null()
    {
        using var connection = new SqlConnection();
        using var command = (SqlCommand)_engine.CreateCommand(connection, _engine.ListObjects(null, null, null, 10), 30);

        SqlParameter kind = command.Parameters["@kind"];
        Assert.Equal(DBNull.Value, kind.Value);
        Assert.Equal(SqlDbType.NVarChar, kind.SqlDbType);
        Assert.Equal(4, command.Parameters.Count);
        Assert.All(command.Parameters.Cast<SqlParameter>(), p => Assert.StartsWith("@", p.ParameterName));
    }

    [Fact]
    public void The_registry_serves_a_sqlserver_connection_with_both_engines()
    {
        var registry = new ConnectionRegistry(
            Fixtures.Parse("""{ "Connections": { "sql1": { "Engine": "sqlserver", "ConnectionString": "Server=sql1;Integrated Security=true" } } }"""),
            [new PostgresEngine(), new SqlServerEngine()]);

        RegisteredConnection connection = registry.Get("sql1");

        Assert.True(connection.IsAvailable);
        Assert.Equal("sql1", connection.Target!.Server);
        Assert.Null(connection.DefaultDatabase);
    }

    /// <summary>A batch that ended dbmcp's transaction did so with a COMMIT or ROLLBACK of its own, so what it did may
    /// stay. The reply must never say it was all undone.</summary>
    [Fact]
    public void A_transaction_the_batch_ended_is_not_said_to_be_undone()
    {
        Assert.Contains("ended dbmcp's transaction", SqlServerEngine.TransactionEnded);
        Assert.Contains("may have been committed", SqlServerEngine.TransactionEnded);
        Assert.DoesNotContain("stays", SqlServerEngine.TransactionEnded);
        Assert.Contains("may have been committed", PostgresEngine.TransactionEnded);
    }
}

using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using Npgsql;
using NpgsqlTypes;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.Tests;

public class PostgresEngineTests
{
    private const string Hostile = "x'; DROP TABLE y; --";

    private readonly PostgresEngine _engine = new();

    /// <summary>Issue 30: the largest limits make a string, a connection and a command Npgsql takes.</summary>
    [Fact]
    public void The_largest_limits_make_a_string_Npgsql_takes()
    {
        var limits = new LimitSettings
        {
            CommandTimeoutSeconds = LimitSettings.TimeoutMaximum,
            ConnectTimeoutSeconds = LimitSettings.ConnectTimeoutMaximum,
        };

        string built = _engine.BuildConnectionString("Host=pg1.example;Username=dev_x;Database=app", null, readOnly: true, limits);
        using var connection = (NpgsqlConnection)_engine.CreateConnection(built);
        using var command = new NpgsqlCommand("SELECT 1", connection) { CommandTimeout = LimitSettings.TimeoutMaximum };

        Assert.Equal(LimitSettings.TimeoutMaximum, new NpgsqlConnectionStringBuilder(built).CommandTimeout);
        Assert.Equal(LimitSettings.ConnectTimeoutMaximum, connection.ConnectionTimeout);
        Assert.Equal(LimitSettings.TimeoutMaximum, command.CommandTimeout);
    }

    [Fact]
    public void The_database_is_swapped_in_and_the_policy_is_forced()
    {
        string configured = new NpgsqlConnectionStringBuilder
        {
            Host = "pg1.example",
            Port = 5433,
            Database = "app_dev",
            Username = "dev_x",
            Password = "p;w\"o'rd",
            Pooling = true,
            Timeout = 300,
            CommandTimeout = 0,
            ApplicationName = "dbmcp-pg1",
            SslMode = SslMode.Require,
        }.ConnectionString;
        var limits = new LimitSettings();

        var built = new NpgsqlConnectionStringBuilder(_engine.BuildConnectionString(configured, "app_test", readOnly: false, limits));

        Assert.Equal("app_test", built.Database);
        Assert.False(built.Pooling);
        Assert.Equal(limits.ConnectTimeoutSeconds, built.Timeout);
        Assert.Equal(limits.CommandTimeoutSeconds, built.CommandTimeout);
        Assert.Equal("dbmcp-pg1", built.ApplicationName);
        Assert.Equal("pg1.example", built.Host);
        Assert.Equal(5433, built.Port);
        Assert.Equal("dev_x", built.Username);
        Assert.Equal("p;w\"o'rd", built.Password);
        Assert.Equal(SslMode.Require, built.SslMode);
        Assert.True(built.IncludeErrorDetail);
        Assert.True(string.IsNullOrEmpty(built.Options));
    }

    [Fact]
    public void Without_a_database_the_connection_keeps_its_own()
    {
        var built = new NpgsqlConnectionStringBuilder(_engine.BuildConnectionString("Host=h;Database=own;Username=u", null, false, new LimitSettings()));

        Assert.Equal("own", built.Database);
        Assert.Equal("dbmcp", built.ApplicationName);
    }

    [Fact]
    public void A_read_only_connection_also_starts_its_sessions_read_only()
    {
        var built = new NpgsqlConnectionStringBuilder(
            _engine.BuildConnectionString("Host=h;Username=u;Options=-c search_path=app", null, readOnly: true, new LimitSettings()));

        Assert.Equal("-c search_path=app " + PostgresEngine.ReadOnlyStartupOption, built.Options);
    }

    [Fact]
    public void The_target_never_shows_the_password()
    {
        ConnectionTarget target = _engine.Describe("Host=pg1;Port=5432;Database=app_dev;Username=dev_x;Password=secret");

        Assert.Equal("pg1:5432", target.Server);
        Assert.Equal("dev_x", target.Login);
        Assert.Equal("app_dev", target.Database);
        Assert.DoesNotContain("secret", target.ToString());
        Assert.Equal("192.0.2.11:5432,pg4:5432", _engine.Describe("Host=192.0.2.11:5432,pg4:5432;Username=ro_x").Server);
    }

    [Fact]
    public void Listing_goes_through_the_own_database_or_postgres()
    {
        Assert.Equal("app_dev", _engine.DatabaseForListing("Host=h;Database=app_dev"));
        Assert.Equal("postgres", _engine.DatabaseForListing("Host=h"));
    }

    [Fact]
    public void The_gate_key_is_the_login_on_a_server()
    {
        string dev = _engine.GateKey("pg-dev", "Host=PG1;Database=app_dev;Username=dev_x", "app_dev");
        string test = _engine.GateKey("pg-dev", "Host=pg1;Database=app_dev;Username=dev_x", "app_test");
        string otherConnectionSameLogin = _engine.GateKey("another", "Host=pg1;Database=other;Username=dev_x", null);
        string otherLogin = _engine.GateKey("pg-dev", "Host=pg1;Database=app_dev;Username=dev_y", null);
        string otherServer = _engine.GateKey("pg-prod", "Host=prod;Database=app_dev;Username=dev_x", null);

        Assert.Equal(dev, test);
        Assert.Equal(dev, otherConnectionSameLogin);
        Assert.NotEqual(dev, otherLogin);
        Assert.NotEqual(dev, otherServer);
    }

    [Theory]
    [InlineData(PostgresEngine.TooManyConnections, true)]
    [InlineData(PostgresEngine.CannotConnectNow, true)]
    [InlineData("28P01", false)]
    [InlineData("3D000", false)]
    [InlineData("57P01", false)]
    public void Transient_failures_to_open(string sqlState, bool transient)
    {
        Assert.Equal(transient, _engine.IsTransientConnectFailure(new PostgresException("m", "FATAL", "FATAL", sqlState)));
    }

    [Fact]
    public void Socket_and_stream_failures_to_open_are_transient_and_timeouts_are_not()
    {
        Assert.True(_engine.IsTransientConnectFailure(new NpgsqlException("Failed to connect", new SocketException(10061))));
        Assert.True(_engine.IsTransientConnectFailure(new NpgsqlException("Exception while reading from stream", new IOException("closed"))));
        Assert.False(_engine.IsTransientConnectFailure(new NpgsqlException("Timeout", new TimeoutException())));
        Assert.False(_engine.IsTransientConnectFailure(new InvalidOperationException()));
    }

    [Fact]
    public void A_command_timeout_is_recognised()
    {
        Assert.True(_engine.IsCommandTimeout(new NpgsqlException("Exception while reading from stream", new TimeoutException())));
        Assert.False(_engine.IsCommandTimeout(new PostgresException("canceling statement due to user request", "ERROR", "ERROR", "57014")));
    }

    [Fact]
    public void The_role_limit_is_explained_when_the_retries_run_out()
    {
        string? advice = _engine.ExplainConnectFailure(
            new PostgresException("too many connections for role \"dev_x\"", "FATAL", "FATAL", PostgresEngine.TooManyConnections),
            attempts: 4, waited: TimeSpan.FromSeconds(7));

        Assert.NotNull(advice);
        Assert.Contains("connection limit is reached", advice);
        Assert.Contains("4 times over 7 s", advice);
        Assert.Contains("CONNECTION LIMIT", advice);
        Assert.Null(_engine.ExplainConnectFailure(new PostgresException("bad password", "FATAL", "FATAL", "28P01"), 1, TimeSpan.Zero));
    }

    [Fact]
    public void A_postgres_error_keeps_its_sqlstate()
    {
        string text = _engine.DescribeFailure(new PostgresException("permission denied for table items", "ERROR", "ERROR", "42501"));

        Assert.Equal("ERROR: permission denied for table items (SQLSTATE 42501)", text);
    }

    [Fact]
    public void Hostile_names_reach_the_database_as_parameter_values()
    {
        SqlQuery objects = _engine.ListObjects(Hostile, "table", Hostile, 5001);
        SqlQuery resolve = PostgresEngine.ResolveObject(new ObjectName(Hostile, Hostile));

        foreach (SqlQuery query in new[] { objects, resolve })
        {
            Assert.DoesNotContain("DROP TABLE", query.Text);
            Assert.Contains(query.Arguments, a => Equals(a.Value, Hostile));
        }

        using var connection = new NpgsqlConnection();
        using var command = (NpgsqlCommand)_engine.CreateCommand(connection, objects, 30);
        Assert.Equal(objects.Text, command.CommandText);
        Assert.Equal(30, command.CommandTimeout);
        NpgsqlParameter schema = command.Parameters.Single(p => p.ParameterName == "schema");
        Assert.Equal(Hostile, schema.Value);
        Assert.Equal(NpgsqlDbType.Text, schema.NpgsqlDbType);
        Assert.Equal(5001, command.Parameters.Single(p => p.ParameterName == "limit").Value);
    }

    /// <summary>A read-only statement goes as a batch of one command, its text as it is: Npgsql sends a batch command
    /// whole, in one Parse message, where it splits a command's text at each ';' its own parser reads.</summary>
    [Fact]
    public void One_statement_is_a_batch_of_one_command_with_the_text_unchanged()
    {
        const string statement = "SELECT 1 --\r; COMMIT";
        using var connection = new NpgsqlConnection();

        using NpgsqlBatch batch = PostgresEngine.OneStatement(connection, null!, statement, 42);

        Assert.Equal(1, batch.BatchCommands.Count);
        NpgsqlBatchCommand only = batch.BatchCommands[0];
        Assert.Equal(statement, only.CommandText);
        Assert.Empty(only.Parameters);
        Assert.Equal(42, batch.Timeout);
    }

    [Theory]
    [InlineData("42601", "cannot insert multiple commands into a prepared statement", "exec_parse_message", true)]
    [InlineData("42601", "no se puede insertar múltiples órdenes en una sentencia preparada", "exec_parse_message", true)]
    [InlineData("42601", "cannot insert multiple commands into a prepared statement", null, true)]
    [InlineData("42601", "syntax error at or near \"SELEC\"", "scanner_yyerror", false)]
    [InlineData("25P02", "current transaction is aborted, commands ignored until end of transaction block", "exec_parse_message", false)]
    public void More_than_one_statement_in_a_parse_is_recognised_in_any_language(string sqlState, string message, string? routine, bool expected)
    {
        var exception = new PostgresException(message, "ERROR", "ERROR", sqlState, null, null, 0, 0, null, null, null, null, null, null, null, null, null, routine);

        Assert.Equal(expected, PostgresEngine.IsMoreThanOneStatement(exception));
    }

    [Fact]
    public void A_missing_filter_is_a_typed_null()
    {
        using var connection = new NpgsqlConnection();
        using var command = (NpgsqlCommand)_engine.CreateCommand(connection, _engine.ListObjects(null, null, null, 10), 30);

        NpgsqlParameter kind = command.Parameters.Single(p => p.ParameterName == "kind");
        Assert.Equal(DBNull.Value, kind.Value);
        Assert.Equal(NpgsqlDbType.Text, kind.NpgsqlDbType);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Npgsql;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xunit;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>dbmcp check against the compose databases: what it finds for each fixture login.</summary>
internal static class LoginChecks
{
    public static async Task<(int Exit, string Output)> RunAsync(IDbEngine engine, Dictionary<string, object> connections)
    {
        string json = JsonSerializer.Serialize(new Dictionary<string, object> { ["Connections"] = connections });
        var registry = new ConnectionRegistry(DbMcpSettings.Parse(json, _ => null), [engine]);
        var output = new StringWriter { NewLine = "\n" };
        int exit = await LoginCheck.RunAsync(registry, new ConnectionGate(), output, CancellationToken.None);
        return (exit, output.ToString());
    }
}

[Collection(PostgresCollection.Name)]
public sealed class PostgresLoginCheckTests
{
    private readonly PostgresFixture _db;

    public PostgresLoginCheckTests(PostgresFixture db)
    {
        _db = db;
    }

    private string Main => new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString) { ApplicationName = _db.ApplicationName }.ConnectionString;

    /// <summary>Issue 24: the tests' login owns the database and has CREATEROLE, so a read-only connection on it fails
    /// the check; the SELECT-only role passes.</summary>
    [PostgresFact]
    public async Task The_owners_login_on_a_read_only_connection_fails_the_check_and_the_reader_passes()
    {
        string owner = new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString).Username!;

        (int exit, string output) = await LoginChecks.RunAsync(new PostgresEngine(), new()
        {
            ["pg-ro"] = new { Engine = "postgres", ConnectionString = Main, ReadOnly = true },
            ["pg-reader"] = new { Engine = "postgres", ConnectionString = _db.ReaderConnectionString, ReadOnly = true },
        });

        Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, exit);
        Assert.Matches($@"pg-ro \(postgres, read-only\): PostgreSQL \d+[^ ]* as {owner}, TLS (on|off)\n  login: can write in any database: CREATEROLE\n", output);
        Assert.Contains($"  database {_db.Database}: can write: owns the database; CREATE on schemas ", output);
        Assert.Contains(_db.Schema, output);
        Assert.Contains("; INSERT, UPDATE, DELETE or TRUNCATE on tables, such as ", output);
        Assert.Matches($@"pg-reader \(postgres, read-only\): PostgreSQL \d+[^ ]* as {_db.Reader}, TLS (on|off)\n  database {_db.Database}: no write rights found\n", output);
        Assert.EndsWith("Read-only connections whose login can write: pg-ro.\n", output);
    }

    /// <summary>One table grant is a write, and so is a role the login can SET ROLE to that has CREATEROLE.</summary>
    [PostgresFact]
    public async Task A_grant_on_one_table_is_a_write_and_so_is_a_role_it_can_become()
    {
        string writer = _db.Reader + "_w";
        string boss = _db.Reader + "_boss";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await ExecuteAsync($"CREATE ROLE {writer} LOGIN PASSWORD '{password}'; GRANT INSERT ON {_db.Schema}.items TO {writer};");
        try
        {
            string connectionString = new NpgsqlConnectionStringBuilder(PostgresFixture.ConnectionString)
            {
                Username = writer,
                Password = password,
                ApplicationName = _db.ApplicationName,
            }.ConnectionString;
            var connections = new Dictionary<string, object> { ["pg-w"] = new { Engine = "postgres", ConnectionString = connectionString, ReadOnly = true } };

            (int exit, string output) = await LoginChecks.RunAsync(new PostgresEngine(), connections);
            await ExecuteAsync($"CREATE ROLE {boss} NOLOGIN CREATEROLE; GRANT {boss} TO {writer};");
            (int bossExit, string bossOutput) = await LoginChecks.RunAsync(new PostgresEngine(), connections);

            Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, exit);
            Assert.Contains($"  database {_db.Database}: can write: INSERT, UPDATE, DELETE or TRUNCATE on tables, such as {_db.Schema}.items\n", output);
            Assert.DoesNotContain("login: can write", output);
            Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, bossExit);
            Assert.Contains($"  login: can write in any database: can SET ROLE to {boss}, with superuser, CREATEROLE, CREATEDB or BYPASSRLS\n", bossOutput);
        }
        finally
        {
            await ExecuteAsync($"REVOKE ALL ON {_db.Schema}.items FROM {writer}; DROP ROLE IF EXISTS {writer}; DROP ROLE IF EXISTS {boss};");
        }
    }

    private async Task ExecuteAsync(string sql)
    {
        await using NpgsqlConnection admin = await _db.OpenAdminAsync();
        await using var command = new NpgsqlCommand(sql, admin);
        await command.ExecuteNonQueryAsync();
    }
}

[Collection(SqlServerCollection.Name)]
public sealed class SqlServerLoginCheckTests
{
    private readonly SqlServerFixture _db;

    public SqlServerLoginCheckTests(SqlServerFixture db)
    {
        _db = db;
    }

    private string Main(string? database) =>
        new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString) { InitialCatalog = database ?? "", ApplicationName = _db.ApplicationName }.ConnectionString;

    /// <summary>Issue 24: the tests' login is sysadmin, so a read-only connection on it fails the check in every
    /// database it lists; the db_datareader login passes, and can't see whether its session is encrypted.</summary>
    [SqlServerFact]
    public async Task The_sysadmin_on_a_read_only_connection_fails_the_check_and_the_reader_passes()
    {
        string admin = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString).UserID;

        (int exit, string output) = await LoginChecks.RunAsync(new SqlServerEngine(), new()
        {
            ["ss-ro"] = new { Engine = "sqlserver", ConnectionString = Main(_db.Database), ReadOnly = true, Databases = new[] { _db.Database, _db.Other } },
            ["ss-server"] = new { Engine = "sqlserver", ConnectionString = Main(null) },
            ["ss-reader"] = new { Engine = "sqlserver", ConnectionString = _db.ReaderConnectionString, ReadOnly = true },
        });

        Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, exit);
        Assert.Matches(
            $@"ss-ro \(sqlserver, read-only\): SQL Server [\d.]+ as {admin}, TLS (on|off)\n" +
            "  login: can write in any database: sysadmin\n" +
            $"  database {_db.Database}: can write, through its login\n" +
            $"  database {_db.Other}: can write, through its login\n" +
            "  PROBLEM: ",
            output);
        Assert.Contains("ss-server (sqlserver): SQL Server ", output);
        Assert.Contains("  database master: can write, through its login\n", output);
        Assert.Matches($@"ss-reader \(sqlserver, read-only\): SQL Server [\d.]+ as {_db.Reader}, TLS unknown\n  database {_db.Database}: no write rights found\n", output);
        Assert.EndsWith("Read-only connections whose login can write: ss-ro.\n", output);
    }

    /// <summary>One table grant is a write, and so is db_datawriter.</summary>
    [SqlServerFact]
    public async Task A_grant_on_one_table_is_a_write_and_so_is_db_datawriter()
    {
        string writer = _db.Reader + "_w";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "a!";
        await ExecuteAsync("master", $"CREATE LOGIN [{writer}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF, DEFAULT_DATABASE = [{_db.Database}]");
        try
        {
            await ExecuteAsync(_db.Database, $"CREATE USER [{writer}] FOR LOGIN [{writer}]; GRANT INSERT ON app.items TO [{writer}];");
            string connectionString = new SqlConnectionStringBuilder(SqlServerFixture.ConnectionString)
            {
                UserID = writer,
                Password = password,
                InitialCatalog = _db.Database,
                ApplicationName = _db.ApplicationName,
            }.ConnectionString;
            var connections = new Dictionary<string, object> { ["ss-w"] = new { Engine = "sqlserver", ConnectionString = connectionString, ReadOnly = true } };

            (int exit, string output) = await LoginChecks.RunAsync(new SqlServerEngine(), connections);
            await ExecuteAsync(_db.Database, $"REVOKE INSERT ON app.items FROM [{writer}]; ALTER ROLE db_datawriter ADD MEMBER [{writer}];");
            (int writerExit, string writerOutput) = await LoginChecks.RunAsync(new SqlServerEngine(), connections);

            Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, exit);
            Assert.Contains($"  database {_db.Database}: can write: CONTROL, ALTER, INSERT, UPDATE or DELETE on tables or views, such as app.items\n", output);
            Assert.Equal(LoginCheck.ExitReadOnlyCanWrite, writerExit);
            Assert.Contains($"  database {_db.Database}: can write: db_datawriter", writerOutput);
        }
        finally
        {
            await ExecuteAsync(_db.Database, $"IF USER_ID(N'{writer}') IS NOT NULL DROP USER [{writer}];");
            await ExecuteAsync("master", $"IF SUSER_ID(N'{writer}') IS NOT NULL DROP LOGIN [{writer}];");
        }
    }

    private async Task ExecuteAsync(string database, string sql)
    {
        await using SqlConnection admin = await _db.OpenAdminAsync(database);
        await using var command = new SqlCommand(sql, admin);
        await command.ExecuteNonQueryAsync();
    }
}

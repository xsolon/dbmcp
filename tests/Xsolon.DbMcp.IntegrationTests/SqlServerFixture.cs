using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>A test that needs DBMCP_TEST_SQLSERVER (docker compose up -d --wait, then set the variable: README, Testing);
/// skipped without it.</summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(SqlServerFixture.ConnectionString) && !DatabaseTests.Required)
        {
            Skip = "DBMCP_TEST_SQLSERVER is not set: run docker compose up -d --wait, then set the variable (README, Testing)";
        }
    }
}

/// <summary>
/// A database per run, <c>dbmcp_it_&lt;run&gt;</c>, with schema <c>app</c>: a table and one that references it, a view,
/// a function, a procedure and a sequence; a reader login that is only db_datareader there; and a runner over four
/// connections: <c>ss</c> (the test login, the run's database), <c>ss-ro</c> (the same, ReadOnly), <c>ss-reader</c>
/// (the reader login) and <c>ss-server</c> (the test login with no database). A second, empty database,
/// <c>dbmcp_it_&lt;run&gt;_other</c>, stands in for another environment on the same server and login. Everything is
/// dropped at the end. The container's other databases are never touched.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public static readonly string? ConnectionString = Environment.GetEnvironmentVariable("DBMCP_TEST_SQLSERVER");

    private readonly string _run = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    public string Database => "dbmcp_it_" + _run;

    /// <summary>A second database the test login reaches, for the connections whose settings list databases.</summary>
    public string Other => Database + "_other";

    public string Reader => "dbmcp_it_reader_" + _run;

    /// <summary>The application name the server's connections use, so sys.dm_exec_sessions can find them.</summary>
    public string ApplicationName => "dbmcp-it-" + _run;

    internal ToolRunner Runner { get; private set; } = null!;

    /// <summary>The reader login's connection string, for tests that build connections of their own.</summary>
    public string ReaderConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            DatabaseTests.ThrowIfRequired("DBMCP_TEST_SQLSERVER");
            return;
        }

        string readerPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "a!";
        await using (SqlConnection master = await OpenAdminAsync("master"))
        {
            await ExecuteAsync(master, $"CREATE DATABASE [{Database}]");
            await ExecuteAsync(master, $"CREATE DATABASE [{Other}]");
            await ExecuteAsync(master, $"CREATE LOGIN [{Reader}] WITH PASSWORD = N'{readerPassword}', CHECK_POLICY = OFF, DEFAULT_DATABASE = [{Database}]");
        }

        await using (SqlConnection db = await OpenAdminAsync(Database))
        {
            // CREATE SCHEMA, VIEW, FUNCTION and PROCEDURE must each be alone in their batch.
            await ExecuteAsync(db, "CREATE SCHEMA app");
            await ExecuteAsync(db, """
                CREATE TABLE app.items (
                    id int NOT NULL CONSTRAINT pk_items PRIMARY KEY,
                    name nvarchar(50) NOT NULL,
                    update_date date NULL CONSTRAINT df_items_update DEFAULT (CONVERT(date, GETDATE())),
                    [Delete] bit NULL);
                EXEC sys.sp_addextendedproperty N'MS_Description', N'items for the dbmcp tests', N'SCHEMA', N'app', N'TABLE', N'items';
                CREATE INDEX items_name ON app.items (name);
                INSERT app.items (id, name) VALUES (1, N'one'), (2, N'two'), (3, N'three');
                CREATE TABLE app.item_notes (
                    id int IDENTITY(1, 1) NOT NULL CONSTRAINT pk_item_notes PRIMARY KEY,
                    item_id int NOT NULL CONSTRAINT fk_notes_item REFERENCES app.items (id),
                    note nvarchar(200) NULL);
                CREATE SEQUENCE app.item_seq AS int START WITH 1;
                """);
            await ExecuteAsync(db, "CREATE VIEW app.item_names AS SELECT id, name FROM app.items");
            await ExecuteAsync(db, "CREATE FUNCTION app.item_count() RETURNS int AS BEGIN RETURN (SELECT count(*) FROM app.items) END");
            await ExecuteAsync(db, "CREATE PROCEDURE app.rename_item @id int, @name nvarchar(50) AS UPDATE app.items SET name = @name WHERE id = @id");
            await ExecuteAsync(db, $"CREATE USER [{Reader}] FOR LOGIN [{Reader}]; ALTER ROLE db_datareader ADD MEMBER [{Reader}];");
        }

        string main = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = Database, ApplicationName = ApplicationName }.ConnectionString;
        string server = new SqlConnectionStringBuilder(ConnectionString) { ApplicationName = ApplicationName }.ConnectionString;
        string reader = new SqlConnectionStringBuilder(ConnectionString)
        {
            UserID = Reader,
            Password = readerPassword,
            InitialCatalog = Database,
            ApplicationName = ApplicationName,
        }.ConnectionString;

        ReaderConnectionString = reader;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object>
            {
                ["ss"] = new { Engine = "sqlserver", ConnectionString = main, Description = "test database" },
                ["ss-ro"] = new { Engine = "sqlserver", ConnectionString = main, ReadOnly = true, Description = "test database, read-only" },
                ["ss-reader"] = new { Engine = "sqlserver", ConnectionString = reader, Description = "test database as a db_datareader login" },
                ["ss-server"] = new { Engine = "sqlserver", ConnectionString = server, Description = "the test server, no database" },
            },
        });
        DbMcpSettings settings = DbMcpSettings.Parse(json, _ => null);
        Runner = new ToolRunner(new ConnectionRegistry(settings, [new SqlServerEngine()]), new ConnectionGate());
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            return;
        }

        await using SqlConnection master = await OpenAdminAsync("master");
        await ExecuteAsync(master, $"""
            IF DB_ID(N'{Database}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{Database}];
            END;
            IF DB_ID(N'{Other}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{Other}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{Other}];
            END;
            IF SUSER_ID(N'{Reader}') IS NOT NULL DROP LOGIN [{Reader}];
            """);
    }

    /// <summary>A connection of the tests' own, outside the server: a different application name.</summary>
    public async Task<SqlConnection> OpenAdminAsync(string? database = null)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(ConnectionString)
        {
            InitialCatalog = database ?? Database,
            ApplicationName = "dbmcp-it-admin",
            Pooling = false,
        }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using SqlConnection admin = await OpenAdminAsync();
        await using var command = new SqlCommand(sql, admin);
        object? value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    /// <summary>The server's sessions still open on the test server (by application name).</summary>
    public async Task<int> OpenSessionsAsync() =>
        Convert.ToInt32(await ScalarAsync($"SELECT count(*) FROM sys.dm_exec_sessions WHERE program_name = N'{ApplicationName}'"));

    public static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "sqlserver";
}

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Npgsql;
using Xsolon.DbMcp.Configuration;
using Xsolon.DbMcp.Connections;
using Xsolon.DbMcp.Tools;
using Xunit;

namespace Xsolon.DbMcp.IntegrationTests;

/// <summary>A test that needs DBMCP_TEST_POSTGRES (docker compose up -d --wait, then set the variable: README, Testing);
/// skipped without it.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(PostgresFixture.ConnectionString) && !DatabaseTests.Required)
        {
            Skip = "DBMCP_TEST_POSTGRES is not set: run docker compose up -d --wait, then set the variable (README, Testing)";
        }
    }
}

/// <summary>
/// One schema per run with a table, a view, a function and a sequence; a reader role that may only SELECT from the
/// table; and a runner over three connections to the test database: <c>pg</c>, <c>pg-ro</c> (ReadOnly) and
/// <c>pg-reader</c> (the reader role). Everything is dropped at the end.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public static readonly string? ConnectionString = Environment.GetEnvironmentVariable("DBMCP_TEST_POSTGRES");

    private readonly string _run = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    public string Schema => "dbmcp_it_" + _run;

    public string Reader => "dbmcp_it_reader_" + _run;

    /// <summary>The application name the server's connections use, so pg_stat_activity can find them.</summary>
    public string ApplicationName => "dbmcp-it-" + _run;

    public string Database { get; private set; } = "";

    internal ToolRunner Runner { get; private set; } = null!;

    /// <summary>The reader login's connection string, for tests that build connections of their own.</summary>
    public string ReaderConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            DatabaseTests.ThrowIfRequired("DBMCP_TEST_POSTGRES");
            return;
        }

        string readerPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await using (NpgsqlConnection admin = await OpenAdminAsync())
        {
            Database = admin.Database;
            await ExecuteAsync(admin, $"""
                CREATE SCHEMA {Schema};
                CREATE TABLE {Schema}.items (id int PRIMARY KEY, name text NOT NULL, update_date date DEFAULT current_date);
                COMMENT ON TABLE {Schema}.items IS 'items for the dbmcp tests';
                CREATE INDEX items_name ON {Schema}.items (name);
                INSERT INTO {Schema}.items (id, name) VALUES (1, 'one'), (2, 'two'), (3, 'three');
                CREATE VIEW {Schema}.item_names AS SELECT id, name FROM {Schema}.items;
                CREATE FUNCTION {Schema}.item_count() RETURNS bigint LANGUAGE sql AS 'SELECT count(*) FROM {Schema}.items';
                CREATE SEQUENCE {Schema}.item_seq;
                CREATE ROLE {Reader} LOGIN PASSWORD '{readerPassword}';
                GRANT USAGE ON SCHEMA {Schema} TO {Reader};
                GRANT SELECT ON {Schema}.items TO {Reader};
                """);
        }

        string main = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = ApplicationName }.ConnectionString;
        string reader = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Username = Reader,
            Password = readerPassword,
            ApplicationName = ApplicationName,
        }.ConnectionString;

        ReaderConnectionString = reader;
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Connections"] = new Dictionary<string, object>
            {
                ["pg"] = new { Engine = "postgres", ConnectionString = main, Description = "test database" },
                ["pg-ro"] = new { Engine = "postgres", ConnectionString = main, ReadOnly = true, Description = "test database, read-only" },
                ["pg-reader"] = new { Engine = "postgres", ConnectionString = reader, Description = "test database as a SELECT-only role" },
            },
        });
        DbMcpSettings settings = DbMcpSettings.Parse(json, _ => null);
        Runner = new ToolRunner(new ConnectionRegistry(settings, [new PostgresEngine()]), new ConnectionGate());
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            return;
        }

        await using NpgsqlConnection admin = await OpenAdminAsync();
        await ExecuteAsync(admin, $"DROP SCHEMA IF EXISTS {Schema} CASCADE; DROP ROLE IF EXISTS {Reader};");
    }

    /// <summary>A connection of the tests' own, outside the server: a different application name.</summary>
    public async Task<NpgsqlConnection> OpenAdminAsync()
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            ApplicationName = "dbmcp-it-admin",
            Pooling = false,
        }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using NpgsqlConnection admin = await OpenAdminAsync();
        await using var command = new NpgsqlCommand(sql, admin);
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

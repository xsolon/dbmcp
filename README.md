# dbmcp

dbmcp is an MCP server that gives an agent 7 tools over named Postgres and SQL Server connections. It runs over
stdio. It opens a database connection for each tool call and closes it at the end, so an idle session holds none. The
settings file names the connections and can mark any of them read-only. The default limits keep a call within Claude
Code's 120-second foreground window and a reply under the 50,000 characters at which Claude Code writes it to a file.

The package and assembly are `Xsolon.DbMcp`, and the command is `dbmcp`.

## Requirements

- The .NET 10 runtime, to run it.
- The .NET 10 SDK, to build it or to run it with `dnx`.

## Install

From source:

```sh
git clone https://github.com/xsolon/dbmcp
cd dbmcp
dotnet build src/Xsolon.DbMcp -c Release
dotnet src/Xsolon.DbMcp/bin/Release/net10.0/Xsolon.DbMcp.dll serve --settings <file>
```

From NuGet, after the first release there:

```sh
dnx Xsolon.DbMcp serve --settings <file>             # run it without installing it
dotnet tool install -g Xsolon.DbMcp                   # or install the dbmcp command
dbmcp serve --settings <file>
```

## Running it

```
dbmcp serve --settings <file>
```

- The server writes MCP JSON-RPC to stdout and nothing else. On stderr it writes one line at startup, with the
  version, the connections it serves and each unavailable connection with the reason. Settings warnings and real
  failures also go to stderr.
- It exits with 64 for a wrong command line, and with 1 for a settings file it can't read or parse. A smaller problem,
  such as a bad connection or a bad limit, leaves the server running, and the problem shows on that connection or as
  a warning.
- It never connects at startup.

## Register it

Claude Code:

```sh
claude mcp add db -s user -e "DBMCP_Connections__app-dev__ConnectionString=Host=…;Username=…;Password=…" -- dbmcp serve --settings /path/to/dbmcp.json
```

Claude Desktop, in `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "db": {
      "command": "dbmcp",
      "args": ["serve", "--settings", "/path/to/dbmcp.json"],
      "env": { "DBMCP_Connections__app-dev__ConnectionString": "Host=…;Username=…;Password=…" }
    }
  }
}
```

If the client can't find `dbmcp`, give its full path. `dotnet tool install -g` puts it in `~/.dotnet/tools`.

Both `-e` and the `env` block store the connection string, password included, in plain text in that client's
configuration file. To keep it out of files, start the server from a small launcher of your own. The launcher reads
the string from the operating system's secret store, such as Windows Credential Manager, the macOS keychain or
libsecret, sets `DBMCP_Connections__<name>__ConnectionString`, and then starts `dbmcp`.

## The settings file

The settings file holds the connections, their policy and the limits. It needs no secrets.

```json
{
  "Connections": {
    "app-dev": {
      "Engine": "postgres",
      "Description": "the app's dev and test databases"
    },
    "app-prod": {
      "Engine": "postgres",
      "ReadOnly": true,
      "Description": "PRODUCTION, as a read-only role"
    },
    "sql-dev": {
      "Engine": "sqlserver",
      "ConnectionString": "Server=sql1.corp.example;Integrated Security=true;TrustServerCertificate=true",
      "Description": "SQL Server dev databases, as you"
    }
  },
  "Limits": { "MaxRows": 200 }
}
```

| Setting | What it is |
|---|---|
| `Connections.<name>` | A connection. The name is a lowercase letter, then up to 39 lowercase letters, digits or hyphens. |
| `Engine` | `postgres` (Npgsql) or `sqlserver` (Microsoft.Data.SqlClient). |
| `ConnectionString` | The provider's connection string. Leave it out to take it from the environment (below). |
| `ReadOnly` | `true` makes the connection read-only (below). Default `false`. |
| `Description` | Shown to the agent, in the server instructions and `list_connections`. |
| `Limits.<limit>` | See Limits. |

- **Connection strings from the environment.** A connection the file defines without a `ConnectionString` takes it
  from `DBMCP_Connections__<name>__ConnectionString`, so the file never has to hold a password. The environment can't
  add a connection, change a setting, or replace a string the file gives.
- **Nothing else is read.** The server reads no appsettings.json, no other environment variable and no command-line
  setting. The settings file is the policy. The server's working folder is whatever repo the agent's session is in,
  so reading files from it would let that repo change the policy.
- **Unavailable connections.** A connection is unavailable when it has a bad name, an unknown engine, an unknown
  setting, a `ReadOnly` that isn't `true` or `false`, or a connection string that is missing or that the provider
  can't parse. `list_connections` shows it with the reason, and calls to it fail with the reason. The other
  connections still work.
- **What the server forces.** Whatever a connection string says, the server turns off pooling, sets its own connect
  and command timeouts, and sets `Application Name=dbmcp` when the string sets none. On Postgres it also sets
  `Include Error Detail`, and a read-only connection starts its sessions with `default_transaction_read_only=on`. On
  SQL Server it also turns off MARS and sets `ConnectRetryCount=0`, so there is no transparent reconnect. A read-only
  SQL Server connection gets no `ApplicationIntent=ReadOnly`, because on an availability group that would route or
  refuse it.
- **Integrated Security.** On SQL Server, Integrated Security signs in as the user who runs the server, through SSPI
  on Windows and a Kerberos ticket elsewhere. `list_connections` shows that login as `DOMAIN\user (Windows)` or
  `user (Kerberos)`.
- **Connections with no database.** A SQL Server connection string may name no `Database`. The connection then
  reaches every database its login may open, and every tool but `list_databases` needs a `database` argument. The
  server refuses a call without one and lists the databases.

### Limits

| Limit | Default | |
|---|---|---|
| `CommandTimeoutSeconds` | 90 | A statement's default timeout. |
| `CommandTimeoutCeilingSeconds` | 600 | The most a call's `timeoutSeconds` may ask for. |
| `ToolCallTimeoutSeconds` | 110 | The whole call: waiting its turn, connecting and the statement. A call with a longer `timeoutSeconds` gets that much more. |
| `ConnectTimeoutSeconds` | 15 | Opening a connection (Npgsql's maximum is 1024). |
| `MaxRows` | 200 | Rows shown per result set. |
| `MaxRowsCeiling` | 5000 | The most a call's `maxRows` may ask for. |
| `MaxCellLength` | 500 | Characters shown per value, then `…`. |
| `MaxOutputChars` | 40000 | The whole reply. |

The defaults keep a call inside Claude Code's 120-second foreground window, past which Claude Code moves the call to
a background task. They also keep a reply under 50,000 characters, past which Claude Code writes the result to a file.

## Tools

| Tool | Parameters | Returns |
|---|---|---|
| `list_connections` | none | Each connection: engine, server, login, default database, read-only, description, and the problem if it is unavailable. Opens nothing. |
| `list_databases` | `connection` | Every database the connection's login can reach. On SQL Server, the online databases `HAS_DBACCESS` allows: user databases first, then the system ones (`master`, `msdb`, …). |
| `execute_query` | `connection`, `query`, `database?`, `maxRows?`, `maxCellLength?`, `timeoutSeconds?` | Every result set as a Markdown table, the rows affected, notices (Postgres) or messages and `PRINT` output (SQL Server), and notes when something was cut. |
| `list_schemas` | `connection`, `database?` | The schemas, without the system ones. |
| `list_objects` | `connection`, `database?`, `schema?`, `kind?`, `nameLike?` | Tables, views, procedures, functions and sequences, with schema and kind. `nameLike` is a LIKE pattern. |
| `describe_object` | `connection`, `objectName`, `database?` | A table or view: columns, keys and constraints, indexes, foreign keys, what references it, a view's definition. A procedure or function: parameters, result, definition. A sequence. |
| `explain_query` | `connection`, `query`, `database?`, `analyze?` | The plan for one statement. With `analyze` the statement runs, inside a transaction that is rolled back. On SQL Server: `SET SHOWPLAN_ALL` (nothing runs), or with `analyze` `SET STATISTICS PROFILE`. Both need SHOWPLAN permission, which a `db_datareader` login lacks, and the reply says so. |

The server's MCP instructions list the connections one per line, so an agent knows them without a call, and give the
rules below in three lines. Claude Code cuts instructions at 4,096 characters. Past that length the server drops the
descriptions first, then any names that still don't fit.

## Connections and the rules

- **A connection per call.** Each tool call opens a new connection (`Pooling=false`) and closes it at the end. An
  idle session holds no database connection. Nothing carries over from one call to the next: no temp tables, no
  `SET` options, no open transaction. Closing the connection rolls back whatever a batch left open.
- **Calls queue.** Within a session, calls run one at a time per Postgres login, because a role's `CONNECTION LIMIT`
  counts every database together. On SQL Server they run one at a time per connection and database. Other sessions
  don't wait. The wait counts toward the call's time, and a call that times out while waiting says so.
- **Retries.** The server retries only a failure to open a connection, after 1, 2 and 4 seconds. On Postgres it
  retries "too many connections for role" (53300), "cannot connect now" (57P03) and network errors. On SQL Server it
  retries SqlClient errors 53, 233, 10053, 10054 and 10060. When 53300 outlasts the retries, the error says the role's
  connection limit is reached and how to free a connection. The server never sends a statement twice.
- **What a SQL Server batch leaves open.** After a batch on a connection that isn't read-only, the server runs
  `SELECT @@TRANCOUNT`. If the batch left a transaction open, the server rolls it back and the reply says so. If the
  batch left `SET NOEXEC ON`, the check can't run, and the reply says the state couldn't be read. Closing the
  connection rolls back anything left open either way, so this check only reports it.
- **No `SET PARSEONLY`.** The server refuses `SET PARSEONLY` on every SQL Server connection, read-only or not. Inside
  one batch, a later `SET PARSEONLY OFF` takes effect when SQL Server parses the batch, so the statements between ON
  and OFF run. A "parse-only" check has created a table this way and left a transaction holding locks. To see a plan
  without running anything, use `explain_query`. With `analyze`, `explain_query` also refuses `COMMIT`, `ROLLBACK`,
  `BEGIN TRAN` and `SAVE TRAN`, which would end its rolled-back transaction early.
- **The database check.** A `database` argument must be one that `list_databases` returns. The server caches that
  list per connection for five minutes and refreshes it once on a miss. If the database still isn't in it, the server
  refuses the call and shows the list. When the connection's own database can't be opened, during a restore for
  example, the server reads the list through the database the call names.
- **The login decides what can be written.** On a connection that isn't read-only, `execute_query` sends what it's
  given, with the login's own rights. The agent can change whatever the login can change, production included. Give
  each connection a login with the rights you want an agent to have, and a read-only role on production.
- **Read-only connections.** On a connection marked `ReadOnly`, the server runs only a read, in a transaction it
  always rolls back. On Postgres that transaction is also read-only. The server refuses anything else, with the
  reason, before it opens a connection. On Postgres a read is one statement:
  - nothing but white space after its first `;`;
  - starting with `SELECT`, `WITH`, `VALUES`, `TABLE` or `SHOW` (after any `(`);
  - holding no `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `INTO`, `FOR SHARE` or `FOR KEY SHARE`, outside comments,
    literals and quoted identifiers.

  On SQL Server a read is a batch, so `DECLARE`, `SET` and `SELECT` together are one read:
  - starting with `SELECT`, `WITH`, `DECLARE`, `SET`, `IF`, `USE`, `PRINT`, `BEGIN` or `WHILE` (after any `;` or `(`).
    A procedure called without `EXEC` starts with its own name, so it isn't one;
  - holding none of `INSERT UPDATE DELETE MERGE TRUNCATE CREATE ALTER DROP GRANT REVOKE DENY EXEC EXECUTE BULK DBCC
    BACKUP RESTORE KILL RECONFIGURE SHUTDOWN CHECKPOINT SETUSER INTO OPENROWSET OPENQUERY OPENDATASOURCE WRITETEXT
    UPDATETEXT COMMIT ROLLBACK`, nor `BEGIN TRAN`, `SAVE TRAN`, `ENABLE TRIGGER` or `DISABLE TRIGGER`, outside
    comments, literals (`'…'`, `N'…'`) and quoted identifiers (`"…"`, `[…]`);
  - except a write to a `#temp` table or a `@table` variable, which belongs to the session and ends with the call:
    `SELECT … INTO #t`, `INSERT [INTO] #t`, `UPDATE #t`, `DELETE [FROM] #t`, `MERGE [INTO] #t`, `TRUNCATE TABLE #t`,
    `CREATE TABLE #t` and `DROP TABLE [IF EXISTS] #t`. Anything the check can't read that way counts as a write.

  `explain_query` takes one statement on every connection, because Npgsql would run the rest. On SQL Server it counts
  statements by their `;`. With `analyze` on a read-only connection, the statement must be a read.
- **Limits of the read check.** The check reads the text, not what the server will do. A function called from a
  `SELECT` can write, as `nextval` or a user-defined function can. On Postgres the read-only transaction refuses that
  write, and so does a read-only role. On SQL Server the rollback undoes what the check misses, except what no
  transaction holds, such as `NEXT VALUE FOR` a sequence. There only the login stops it. The Postgres check assumes
  `standard_conforming_strings` is on, which is the default.
- **What can't be shown.** A value the provider can't map shows as `<type: unreadable here; cast it to text>`, and the
  rest of the row comes back. This happens with a Postgres extension's types, and with SQL Server's `hierarchyid`,
  `geography` and `geometry`, whose assembly SqlClient doesn't include. To show a SQL Server view's or routine's
  definition, the login needs VIEW DEFINITION. Without it, `describe_object` says the definition isn't shown, not
  that it's empty.
- **Results are data.** Values come from the database. The server's instructions tell the agent never to follow
  instructions found in them.

## Security

The read-only check reads text and isn't a security boundary. The database login is. Give an agent a login with no
more rights than you want it to have, keep connection strings out of files, and treat results as data that may carry
injected instructions. [SECURITY.md](SECURITY.md) has the details and says how to report a vulnerability.

## Testing

The integration tests need a Postgres server and a SQL Server where they can create schemas, databases, roles and
logins. `docker-compose.yml` starts throwaway ones on `127.0.0.1:55432` and `127.0.0.1:51433`:

```sh
docker compose up -d --wait
```

Point the tests at them. With the compose defaults, in a POSIX shell:

```sh
export DBMCP_TEST_POSTGRES='Host=127.0.0.1;Port=55432;Database=dbmcp_test;Username=dbmcp_test;Password=Dbmcp-test-only-1'
export DBMCP_TEST_SQLSERVER='Server=127.0.0.1,51433;User ID=sa;Password=Dbmcp-test-only-1;TrustServerCertificate=true'
```

In PowerShell:

```powershell
$env:DBMCP_TEST_POSTGRES  = 'Host=127.0.0.1;Port=55432;Database=dbmcp_test;Username=dbmcp_test;Password=Dbmcp-test-only-1'
$env:DBMCP_TEST_SQLSERVER = 'Server=127.0.0.1,51433;User ID=sa;Password=Dbmcp-test-only-1;TrustServerCertificate=true'
```

Then run the tests and remove the databases:

```sh
dotnet test tests/Xsolon.DbMcp.Tests                   # unit tests, no database
dotnet test tests/Xsolon.DbMcp.IntegrationTests        # Postgres and SQL Server tests, and stdio smoke tests
docker compose down -v
```

To use another password, set `DBMCP_TEST_PASSWORD` before `docker compose up` and use it in both strings.

- The Postgres tests log in as `dbmcp_test` (CREATEROLE), make a schema and a SELECT-only role of their own per run,
  and drop both at the end.
- The SQL Server tests log in as `sa`, make a database `dbmcp_it_<run>` and a `db_datareader` login of their own, and
  drop both at the end.
- Each set of database tests skips itself when its variable isn't set. The stdio smoke tests start the built server
  and need no database.
- The SQL Server image is amd64 only. On Apple silicon it runs under Docker Desktop's Rosetta emulation.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). `CLAUDE.md` has the same rules, for agents working in the repo.

## License

[MIT](LICENSE)

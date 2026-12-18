# dbmcp

[![ci](https://github.com/xsolon/dbmcp/actions/workflows/ci.yml/badge.svg)](https://github.com/xsolon/dbmcp/actions/workflows/ci.yml)
[![license: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/xsolon/dbmcp/blob/main/LICENSE)
[![NuGet](https://img.shields.io/nuget/v/Xsolon.DbMcp.svg)](https://www.nuget.org/packages/Xsolon.DbMcp)

dbmcp is an MCP server that lets Claude Code, or any MCP client, query and inspect your Postgres and SQL Server
databases through connections you name in one settings file.

- It has 7 tools. They list the connections, databases, schemas and objects, describe a table, view or routine, run a
  query, and explain a plan.
- A connection can be read-only. On a read-only connection the server runs only reads, in a transaction it rolls back.
- It opens a connection for each call and closes it at the end. Nothing stays open between calls, and nothing carries
  over from one call to the next.
- Its default limits fit Claude Code. A call ends within Claude Code's 120-second foreground window, and a reply stays
  under the 50,000 characters at which Claude Code writes a reply to a file.
- The settings file needs no password. A connection string can come from an environment variable, which a launcher
  sets from your operating system's secret store.

It runs over stdio on Windows, macOS and Linux. The package and assembly are `Xsolon.DbMcp`, and the command is
`dbmcp`.

## Quick start

You need the [.NET SDK](https://dotnet.microsoft.com/download), version 10 or later. `dotnet --version` shows the
version you have.

### 1. Install the dbmcp command

```sh
dotnet tool install -g Xsolon.DbMcp
```

`dbmcp` with no arguments prints its usage. The install puts the command in `~/.dotnet/tools`. If your shell can't
find it, open a new terminal or add that folder to your PATH. `dotnet tool update -g Xsolon.DbMcp` moves to the latest
version.

To run dbmcp without installing it, use `dnx Xsolon.DbMcp --yes -- serve --settings <file>`, and add `@<version>` to
the package name to pin a version. `dnx` comes with the .NET SDK. On native Windows `dnx` is a `.cmd` file, so Claude
Code has to start it through `cmd /c`, as in `cmd /c dnx Xsolon.DbMcp --yes -- serve --settings <file>`.

Each [GitHub Release](https://github.com/xsolon/dbmcp/releases) attaches the package with its build provenance.
`gh attestation verify Xsolon.DbMcp.<version>.nupkg --repo xsolon/dbmcp` checks the attached file. The copy from
nuget.org carries nuget.org's repository signature, so it doesn't match.

To build it from source instead:

```sh
git clone https://github.com/xsolon/dbmcp
cd dbmcp
dotnet pack src/Xsolon.DbMcp -c Release
dotnet tool install -g Xsolon.DbMcp --add-source ./artifacts
```

### 2. Write a settings file

Make a folder of your own outside any repo, `~/.dbmcp`, and save this in it as `settings.jsonc`:

```jsonc
{
  "Connections": {
    "app-dev": {
      "Engine": "postgres", // or "sqlserver"
      "Description": "the app's dev database"
    }
  }
}
```

The connection has no `ConnectionString`, so dbmcp reads it from the environment variable
`DBMCP_Connections__app-dev__ConnectionString`, and the file holds no password.
[examples/settings.jsonc](https://github.com/xsolon/dbmcp/blob/main/examples/settings.jsonc) shows every setting,
with a read-only production connection and two SQL Server ones.

### 3. Register it with Claude Code

This command gives Claude Code the connection string. It works in bash, zsh and PowerShell:

```sh
claude mcp add db -s user -e "DBMCP_Connections__app-dev__ConnectionString=Host=localhost;Database=app_dev;Username=app_dev;Password=…" -- dbmcp serve --settings "$HOME/.dbmcp/settings.jsonc"
```

`-e` stores the string, password included, in Claude Code's own configuration file. A launcher keeps it out of every
file, as [Keep passwords out of files](#keep-passwords-out-of-files) describes.

### 4. Check it

`claude mcp list` shows whether `db` connects. In Claude Code, ask *"Which databases can you reach?"* The agent calls
`list_connections`, which shows each connection's server, login and database, and why a connection is unavailable.

To see what each connection's login can write, run `dbmcp check --settings <file>` in a terminal, with the same
`DBMCP_Connections__…` variables the server gets. [What each login can do](#what-each-login-can-do) says what it
reports.

## Sample settings

[examples/settings.jsonc](https://github.com/xsolon/dbmcp/blob/main/examples/settings.jsonc) is a commented settings
file to copy from. The unit tests load it, so it stays valid. It holds four connections and lists every limit with its
default.

| Connection | What it shows |
|---|---|
| `app-dev` | Postgres for development, limited to the dev and test databases with `Databases`. Its string comes from the environment. |
| `app-prod` | Postgres production, read-only. Its string comes from the environment. |
| `sql-dev` | SQL Server, signed in as the user who runs dbmcp with Integrated Security. Its string holds no password, so it's in the file. |
| `sql-reports` | SQL Server with no default database, read-only. A SQL login's string comes from the environment. |

## Keep passwords out of files

A connection without a `ConnectionString` takes it from `DBMCP_Connections__<name>__ConnectionString`. A launcher
reads the strings from your operating system's secret store, sets those variables and starts dbmcp. Then neither the
settings file nor your MCP client's configuration holds a password. dbmcp comes with two launchers:

| Launcher | Where it reads the strings | How to save a string once |
|---|---|---|
| [dbmcp.ps1](https://github.com/xsolon/dbmcp/blob/main/examples/launchers/dbmcp.ps1) for Windows | A file that Windows encrypted with DPAPI for your account on this machine | `Read-Host -AsSecureString 'app-prod connection string' \| Export-Clixml "$HOME\.dbmcp\app-prod.secret.xml"` |
| [dbmcp.sh](https://github.com/xsolon/dbmcp/blob/main/examples/launchers/dbmcp.sh) for macOS | The keychain | `security add-generic-password -s dbmcp -a app-prod -w` |
| [dbmcp.sh](https://github.com/xsolon/dbmcp/blob/main/examples/launchers/dbmcp.sh) for Linux | GNOME Keyring or KWallet, through libsecret | `secret-tool store --label='dbmcp app-prod' service dbmcp connection app-prod` |

Each command asks for the string, so it stays out of your shell's history. Then:

1. Copy the launcher to `~/.dbmcp`, and name your connections in its list, `$Connections` or `CONNECTIONS`.
2. Leave `ConnectionString` out of those connections in `settings.jsonc`.
3. Register the launcher in place of `dbmcp`. On Windows:

   ```powershell
   claude mcp add db -s user -- pwsh -NoProfile -ExecutionPolicy Bypass -File "$HOME\.dbmcp\dbmcp.ps1"
   ```

   On macOS and Linux:

   ```sh
   chmod +x ~/.dbmcp/dbmcp.sh
   claude mcp add db -s user -- ~/.dbmcp/dbmcp.sh
   ```

If a string isn't saved, its connection shows as unavailable, with the reason, and the other connections still work.
The comments at the top of each launcher say how to change its folder and the `dbmcp` it starts. The strings travel
only in the environment, never on a command line, so the process list never shows them. `dbmcp.sh` needs an `env`
with the `-S` option for that. macOS and BSD have one, and so does GNU coreutils from 8.30.

## Other MCP clients

Any MCP client that starts a stdio server can run dbmcp. The command is `dbmcp` or a launcher, and the arguments are
`serve --settings <file>`. For Claude Desktop, add this to `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "db": {
      "command": "dbmcp",
      "args": ["serve", "--settings", "/path/to/settings.jsonc"],
      "env": { "DBMCP_Connections__app-dev__ConnectionString": "Host=…;Username=…;Password=…" }
    }
  }
}
```

- A desktop app doesn't read your shell's PATH. If it can't start `dbmcp`, give the full path, `~/.dotnet/tools/dbmcp`,
  or `%USERPROFILE%\.dotnet\tools\dbmcp.exe` on Windows.
- The `env` block stores the string in the client's configuration file, as `-e` does. A launcher keeps it out.

## Troubleshooting

At startup the server writes one line to stderr, with its version, the connections it serves, and why any connection
is unavailable. In Claude Code, `/mcp` shows the server's status. Claude Desktop writes the server's stderr to
`mcp-server-db.log` in its logs folder.

| What you see | Why | What to do |
|---|---|---|
| The client can't start the server, or says `dbmcp` isn't found | The client doesn't search your shell's PATH. | Give the full path, `~/.dotnet/tools/dbmcp`, or `%USERPROFILE%\.dotnet\tools\dbmcp.exe` on Windows. |
| `You must install or update .NET to run this application` | The client can't find a .NET runtime of version 10 or later. | Install .NET 10 or later. If you installed it in a folder of your own, set `DOTNET_ROOT` to that folder in the server's `env`. |
| A connection is `unavailable: no connection string …` | No environment variable matches the connection's name. | Name the variable `DBMCP_Connections__<name>__ConnectionString`, with two underscores on each side and the connection's name exactly as the settings file spells it. |
| `export: … not a valid identifier` | The shell refuses a variable name with a hyphen in it. | Set the variable with `env "DBMCP_Connections__app-dev__ConnectionString=…" dbmcp serve …`, in the client's `env` block, or with a launcher. |
| `Unexpected token '-dev'` in PowerShell | `$env:` ends the variable's name at the hyphen. | Put the name in braces, as in `${env:DBMCP_Connections__app-dev__ConnectionString} = '…'`. |
| A connection is `unavailable: unknown setting '…'` | You misspelled a setting's name. | A connection takes `Engine`, `ConnectionString`, `ReadOnly`, `Databases` and `Description`. |
| A connection is `unavailable: the settings file gives its name twice …`, or `… it sets ReadOnly twice …` | The file gives a connection's name, or one of its settings, more than once. Setting names ignore case, so `ReadOnly` and `readonly` are one setting. | Keep one of them. Until then no connection of that name is served. |
| A connection is `unavailable: the database its connection string names isn't in Databases …` | The connection's `Databases` leaves out its own database, which a call uses when it passes no `database`. | Add that database to `Databases`, or name a listed one in the string. The reason doesn't name the string's database, because after an unquoted password it can be the rest of the password. |
| A connection is `unavailable: its connection string doesn't parse …` | The string isn't `Key=value` pairs separated by `;`. A pasted URI, such as `postgresql://user:password@host/db`, is the usual cause, and so is a value that holds an unquoted `;`. | Write the string as `Key=value` pairs, such as `Host=…;Username=…;Password=…` for Postgres or `Server=…;User ID=…;Password=…` for SQL Server. Quote a value that holds `;`, as in `Password='a;b'`. The reason names the part by its number and never quotes the string. |
| A connection is `unavailable: the … provider refuses its connection string …` | The string parses, but two of its settings don't go together, such as `Authentication=ActiveDirectoryIntegrated` with a `Password` on SQL Server, or `Target Session Attributes` other than `any` with a single host on Postgres. | Take out one of the two settings. The reason quotes the provider's message when that message holds none of the string's values. |
| A connection is `unavailable: part … of its connection string sets …, which part … already set` | The string sets a keyword twice, and the provider would keep the later value. A password with an unquoted `;` does this when the rest of it reads as a pair, as `Password=ab;Database=cd` does after an earlier `Database`. | Quote a password that holds `;`, as in `Password='a;b'`, or take out the extra part. Until then the connection shows no server, login or database. |
| A login fails, and the error ends with `The part after the password sets …` | The password is unquoted and another part follows it. If the password holds a `;`, the provider ended it there and read the rest as that part. When the string sets that keyword nowhere else, dbmcp can't tell it from a string that means what it says, so `list_connections` and the login's error show the rest of the password as that setting, such as the default database. | Quote the password, as in `Password='a;b'`. |
| A Postgres call fails because the role's connection limit is reached | Other sessions or clients hold the role's connections, up to its `CONNECTION LIMIT`. | The error says how to free a connection. [Connections and the rules](#connections-and-the-rules) has more. |
| A long statement times out | A statement gets `CommandTimeoutSeconds`, 90 by default. | Ask the agent to pass `timeoutSeconds`, up to `CommandTimeoutCeilingSeconds`, 600 by default. |
| A reply says it was cut, or values end with `…` | The reply reached an output limit. | Ask for fewer rows or columns, or have the agent pass `maxRows` and `maxCellLength`. [Limits](#limits) lists the limits. |

## Running it

```
dbmcp serve --settings <file>
dbmcp check --settings <file>
```

`serve` is the MCP server:

- The server writes MCP JSON-RPC to stdout and nothing else. On stderr it writes one line at startup, with the
  version, the connections it serves and each unavailable connection with the reason. Settings warnings and real
  failures also go to stderr.
- It exits with 64 for a wrong command line, and with 1 for a settings file it can't read or parse, or that gives
  `Connections` or `Limits` twice. A smaller problem, such as a bad connection or a bad limit, leaves the server
  running, and the problem shows on that connection or as a warning.
- It never connects at startup.

### What each login can do

`check` is for a terminal. It reads the settings file as `serve` does, with the same
`DBMCP_Connections__<name>__ConnectionString` variables. It opens each connection's own database and every database its
`Databases` lists, once each, as a call would, and runs fixed catalog queries there that change nothing. On stdout it
prints, for each connection, the server version, the login, whether the session uses TLS, and what lets the login
write:

- **Postgres**: superuser; `CREATEROLE`, `CREATEDB` or `BYPASSRLS`, its own or a role's it can `SET ROLE` to;
  membership of `pg_write_all_data`; owning the database; `CREATE` on the database or on a schema; `INSERT`,
  `UPDATE`, `DELETE` or `TRUNCATE` on a table, view or foreign table, through the roles it inherits.
- **SQL Server**: `sysadmin` or `CONTROL SERVER`; `db_owner`, `db_datawriter`, `db_ddladmin` or `db_securityadmin`;
  `CONTROL`, `ALTER`, `INSERT`, `UPDATE` or `DELETE` on the database, a schema, a table or a view.

```
app-prod (postgres, read-only): PostgreSQL 17.6 as app_owner, TLS on
  database app_prod: can write: owns the database; CREATE on schema public; INSERT, UPDATE, DELETE or TRUNCATE on tables, such as public.orders
  PROBLEM: the connection is read-only, but its login can write. dbmcp's read-only check reads text and isn't a boundary: sign this connection in with a login that can only read.
app-reports (sqlserver, read-only): SQL Server 16.0.4185.3 as reports_reader, TLS unknown
  database reports: no write rights found

Read-only connections whose login can write: app-prod.
```

- It exits with 2 when a read-only connection's login can write, with 3 when it couldn't check a connection or one of
  its databases, and with 0 otherwise. Like `serve`, it exits with 64 for a wrong command line and with 1 for a
  settings file it can't read. Ctrl+C stops it with 130.
- It says what a login can do through the roles and grants it reads, not what anyone will do with it. It doesn't see
  every way to write: a `SECURITY DEFINER` function on Postgres, or a module signed with a certificate or running
  `EXECUTE AS` on SQL Server, can write with rights the login doesn't hold itself.
- On SQL Server, TLS shows as unknown for a login without `VIEW SERVER STATE` (`VIEW SERVER PERFORMANCE STATE` from
  SQL Server 2022), which reading it takes.

## The settings file

The settings file holds the connections, their policy and the limits. It needs no secrets.
[examples/settings.jsonc](https://github.com/xsolon/dbmcp/blob/main/examples/settings.jsonc) is a commented one, with
every setting.

| Setting | What it is |
|---|---|
| `Connections.<name>` | A connection. The name is a lowercase letter, then up to 39 lowercase letters, digits or hyphens. |
| `Engine` | `postgres` (Npgsql) or `sqlserver` (Microsoft.Data.SqlClient). |
| `ConnectionString` | The provider's connection string. Leave it out to take it from the environment (below). |
| `ReadOnly` | `true` makes the connection read-only (below). Default `false`. |
| `Databases` | The databases the connection may reach, as a JSON array of exact names, such as `["app_dev", "app_test"]`. Leave it out to reach any database the login can (below). |
| `Description` | Shown to the agent, in the server instructions and `list_connections`. |
| `Limits.<limit>` | See Limits. |

- **Connection strings from the environment.** A connection the file defines without a `ConnectionString` takes it
  from `DBMCP_Connections__<name>__ConnectionString`, so the file never has to hold a password. The environment can't
  add a connection, change a setting, or replace a string the file gives.
- **Nothing else is read.** The server reads no appsettings.json, no other environment variable and no command-line
  setting. The settings file is the policy. The server's working folder is whatever repo the agent's session is in,
  so reading files from it would let that repo change the policy.
- **Unavailable connections.** A connection is unavailable when it has a bad name, an unknown engine, an unknown
  setting, a `ReadOnly` that isn't `true` or `false`, or a connection string that is missing, that the provider
  can't parse, that sets a keyword twice, or that the provider refuses when it creates a connection, because two of
  its settings don't go together. So is every connection whose name the file gives more than once, and a connection
  that gives one setting twice, in any case, such as `ReadOnly` and `readonly`, because either may be the one meant.
  So is a connection whose `Databases` isn't a JSON array, is empty, holds an entry that isn't a non-empty string,
  names one database twice, or leaves out the database the connection string names. `list_connections` shows it with
  the reason, and calls to it fail with the reason. The other connections still work. A reason never quotes the
  connection string, nor an unknown `Engine`. For a string that doesn't parse, it says which part, by its number, the
  provider stopped at and why, or that the string looks like a URI. For a keyword set twice, it names both parts and
  the keyword. For a string the provider refuses, it gives the provider's message when that message quotes none of
  the string's values, and otherwise only the kind of error.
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
  reaches every database its login may open, or the ones its `Databases` lists, and every tool but `list_databases`
  needs a `database` argument. The server refuses a call without one and lists the databases.

### Limits

| Limit | Default | Maximum | |
|---|---|---|---|
| `CommandTimeoutSeconds` | 90 | 86,400 | A statement's default timeout. |
| `CommandTimeoutCeilingSeconds` | 600 | 86,400 | The most a call's `timeoutSeconds` may ask for. |
| `ToolCallTimeoutSeconds` | 110 | 86,400 | The whole call: waiting its turn, connecting and the statement. A call with a longer `timeoutSeconds` gets that much more. A call that runs past it says which of the three it was doing. Each attempt to connect gets no more than what is left of it. On Postgres, a server that takes the connection but never answers can hold the call up to a second and a quarter past it, because Npgsql times a connect in whole seconds and doesn't stop when the call is cancelled. |
| `ConnectTimeoutSeconds` | 15 | 1,024 | Opening a connection. The maximum is Npgsql's. |
| `MaxRows` | 200 | 1,000,000 | Rows shown per result set. |
| `MaxRowsCeiling` | 5000 | 1,000,000 | The most a call's `maxRows` may ask for. |
| `MaxCellLength` | 500 | 10,000,000 | Characters shown per value, then `…`. A call's `maxCellLength` goes up to the longest value a reply can show, `MaxOutputChars` less 700. |
| `MaxOutputChars` | 40000 | 10,000,000 | The whole reply. At least 1,200. The last 600 characters are kept for the notes that end a reply: where it stopped, what was cut, the rows affected, and the server's messages. When they don't all fit, the server's messages are left out first, the reply says how many notes it left out, and the note that a transaction the batch left open was rolled back is always kept. |

A limit that isn't a whole number above 0, or that `Limits` gives twice, keeps its default, and stderr says so. A
limit above its maximum is capped, and a `MaxOutputChars` below 1,200 is raised to it, with a warning on stderr.
Limits that don't fit together are also put right, with a warning: `CommandTimeoutCeilingSeconds` is raised to
`CommandTimeoutSeconds`, a `ToolCallTimeoutSeconds` that isn't above `CommandTimeoutSeconds` is set to it plus 20,
`MaxRowsCeiling` is raised to `MaxRows`, and `MaxCellLength` is lowered to `MaxOutputChars` less 700.

The defaults keep a call inside Claude Code's 120-second foreground window, past which Claude Code moves the call to
a background task. They also keep a reply under 50,000 characters, past which Claude Code writes the result to a file.

## Tools

| Tool | Parameters | Returns |
|---|---|---|
| `list_connections` | none | Each connection: engine, server, login, default database, the databases it may reach (its `Databases`, or `any`), read-only, description, and the problem if it is unavailable. Opens nothing. |
| `list_databases` | `connection` | Every database the connection's login can reach. On SQL Server, the online databases `HAS_DBACCESS` allows: user databases first, then the system ones (`master`, `msdb`, …). For a connection with `Databases`, only the listed ones among them. |
| `execute_query` | `connection`, `query`, `database?`, `maxRows?`, `maxCellLength?`, `timeoutSeconds?` | Every result set as a Markdown table, the rows affected, notices (Postgres) or messages and `PRINT` output (SQL Server), and notes when something was cut. |
| `list_schemas` | `connection`, `database?` | The schemas, without the system ones. |
| `list_objects` | `connection`, `database?`, `schema?`, `kind?`, `nameLike?` | Tables, views, procedures, functions and sequences, with schema and kind. `nameLike` is a LIKE pattern. |
| `describe_object` | `connection`, `objectName`, `database?` | A table or view: columns, keys and constraints, indexes, foreign keys, what references it, a view's definition. A procedure or function: parameters, result, definition. A sequence. |
| `explain_query` | `connection`, `query`, `database?`, `analyze?` | The plan for one statement. With `analyze` the statement runs, inside a transaction that is rolled back, and on SQL Server it must be a `SELECT`, `INSERT`, `UPDATE`, `DELETE` or `MERGE` without `EXEC` ([below](#connections-and-the-rules)). On SQL Server: `SET SHOWPLAN_ALL` (nothing runs), or with `analyze` `SET STATISTICS PROFILE`. Both need SHOWPLAN permission, which a `db_datareader` login lacks, and the reply says so. |

A call whose arguments don't match the tool's parameters, such as a missing `query` or a `maxRows` of `"abc"`, gets
an error result that names the argument and what it takes, and nothing runs. An argument a tool doesn't have is
ignored.

The server's MCP instructions list the connections one per line, so an agent knows them without a call, and give the
rules below in three lines. Claude Code cuts instructions at 4,096 characters. Past that length the server drops the
descriptions first, then any names that still don't fit.

## Connections and the rules

- **A connection per call.** Each tool call opens a new connection (`Pooling=false`) and closes it at the end. An
  idle session holds no database connection. Nothing carries over from one call to the next: no temp tables, no
  `SET` options, no open transaction. Closing the connection rolls back whatever a batch left open.
- **Calls queue.** Within a session, calls run one at a time per Postgres login, because a role's `CONNECTION LIMIT`
  counts every database together. On SQL Server they run one at a time per connection and database. Other sessions
  don't wait. The wait counts toward the call's time, and a call that times out while waiting says so, and names the
  login, or the connection and database, it waited for.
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
  without running anything, use `explain_query`.
- **`explain_query` with `analyze`.** The statement runs inside a transaction that the server rolls back. On SQL
  Server, on every connection, it must start with `SELECT`, `WITH`, `INSERT`, `UPDATE`, `DELETE` or `MERGE`, and hold
  none of `EXEC`, `EXECUTE`, `OPENQUERY`, `OPENROWSET`, `OPENDATASOURCE`, `COMMIT`, `ROLLBACK`, `BEGIN TRAN` and
  `SAVE TRAN`, outside comments, literals and quoted identifiers. A procedure or dynamic SQL can commit and end that
  transaction early, and what runs after it stays. A pass-through query runs in a session of its own. The rollback
  undoes only what the transaction holds. It can't undo a sequence's next value, or a write through `dblink` on
  Postgres. If a call fails after its transaction has ended, as a trigger's `COMMIT` ends it, the reply says that what
  ran may have been committed.
- **The database check.** A `database` argument must be one that `list_databases` returns. The server caches that
  list per connection for five minutes and refreshes it once on a miss. If the database still isn't in it, the server
  refuses the call and shows the list. When the connection's own database can't be opened, during a restore for
  example, the server reads the list through the database the call names.
- **A connection's list of databases.** A connection with `Databases` reaches only the databases it lists. The server
  refuses a `database` argument outside the list before it opens a connection, on every tool that takes one, and the
  refusal names the databases the connection may reach. `list_databases` shows only the listed databases that exist,
  and `list_connections` shows the list, or `any` for a connection without one. The database the connection string
  names must be on the list, or the connection is unavailable. When the string names none, each call still passes
  `database`, and the server reads the list of databases through the first listed one. Names are exact, with no
  patterns, and compare as the engine compares them, exactly on Postgres and without case on SQL Server. Use it when
  a dev and a production database share a server and a login, so the writable dev connection can't open production.
- **What the list doesn't stop.** `Databases` decides which database a call opens, not what its SQL names. On SQL
  Server a query can reach another database the login may open, with a three-part name such as
  `app_prod.dbo.orders` or with `USE`. On Postgres a query reaches another database only through an extension such as
  `dblink` or `postgres_fdw`. Only the login stops those.
- **The login decides what can be written.** On a connection that isn't read-only, `execute_query` sends what it's
  given, with the login's own rights. The agent can change whatever the login can change, production included. Give
  each connection a login with the rights you want an agent to have, and a read-only role on production.
  [`dbmcp check`](#what-each-login-can-do) shows what each login can write.
- **Read-only connections.** On a connection marked `ReadOnly`, the server runs only a read, in a transaction it
  always rolls back. On Postgres that transaction is also read-only. The server refuses anything else, with the
  reason, before it opens a connection. If a batch ends that transaction on its own, the call fails and says that what
  the batch did may have been committed. On Postgres a read is one statement:
  - nothing but white space after its first `;`;
  - starting with `SELECT`, `WITH`, `VALUES`, `TABLE` or `SHOW` (after any `(`);
  - holding no `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `INTO`, `FOR SHARE` or `FOR KEY SHARE`, outside comments,
    literals and quoted identifiers.

  The server sends only that statement, without the white space after its `;`, as one statement of the protocol.
  Postgres refuses it if its own parser reads more than one there, and then nothing runs.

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
    An `UPDATE #t` or `DELETE #t` with a `FROM` clause counts as a write, because `#t` can be another table's alias
    there. A `FROM` after the statement's `;` doesn't count. A write to a `#name` also counts as a write when the batch
    may define a common table expression with a quoted name or a `#name`, because the write would then reach the
    table behind it.

  `explain_query` takes one statement on every connection. On Postgres it sends only that statement, as one statement
  of the protocol, and Postgres refuses text that holds more. On SQL Server it counts statements by their `;`. With
  `analyze` on a read-only connection, the statement must be a read.
- **Limits of the read check.** The check reads the text, not what the server will do. A function called from a
  `SELECT` can write, as `nextval` or a user-defined function can. On Postgres the read-only transaction refuses that
  write, and so does a read-only role. On SQL Server the rollback undoes what the check misses, except what no
  transaction holds, such as `NEXT VALUE FOR` a sequence. There only the login stops it. The Postgres check assumes
  `standard_conforming_strings` is on, which is the default. With it off, the check can misread a literal, and the
  read-only transaction is what refuses a write. The SQL Server check reads a batch's words, not its grammar, so a
  login with no more rights than it needs matters most there.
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
injected instructions. [`dbmcp check`](#what-each-login-can-do) shows what each login can write, and fails when a
read-only connection's login can. [SECURITY.md](https://github.com/xsolon/dbmcp/blob/main/SECURITY.md) has the
details and says how to report a vulnerability.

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

Without a variable, its database's tests skip, and the run can pass without them. Set
`DBMCP_TEST_REQUIRE_DATABASES=true` to make them fail instead, as CI's Linux jobs do.

- The Postgres tests log in as `dbmcp_test` (CREATEROLE), make a schema and a SELECT-only role of their own per run,
  and drop both at the end. They also open the server's `postgres` database, as a second database on the same login.
- The SQL Server tests log in as `sa`, make two databases, `dbmcp_it_<run>` and `dbmcp_it_<run>_other`, and a
  `db_datareader` login of their own, and drop them at the end.
- Each set of database tests skips itself when its variable isn't set. The stdio smoke tests start the built server
  and need no database.
- The SQL Server image is amd64 only. On Apple silicon it runs under Docker Desktop's Rosetta emulation.

## Contributing

See [CONTRIBUTING.md](https://github.com/xsolon/dbmcp/blob/main/CONTRIBUTING.md). `CLAUDE.md` has the same rules, for
agents working in the repo.

## License

[MIT](https://github.com/xsolon/dbmcp/blob/main/LICENSE)

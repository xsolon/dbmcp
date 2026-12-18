# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this repo is

`dbmcp`, the `Xsolon.DbMcp` package, is a stdio MCP server that gives an agent 7 tools over any number of named
database connections, on Postgres (Npgsql) and SQL Server (Microsoft.Data.SqlClient). The settings file decides which
connections it serves, what they are called and which are read-only. The server has no notion of dev or production.
A connection is read-only only when the settings file marks it so.

`README.md` has the settings file, the tools and the rules. `CHANGELOG.md` has the versions.

## Build and test

```sh
dotnet build src/Xsolon.DbMcp -c Release
dotnet test tests/Xsolon.DbMcp.Tests                   # unit tests, no database
docker compose up -d --wait                             # throwaway Postgres and SQL Server (README, Testing)
dotnet test tests/Xsolon.DbMcp.IntegrationTests        # Postgres and SQL Server tests, and stdio smoke tests
docker compose down -v
```

The Postgres tests skip themselves without `DBMCP_TEST_POSTGRES`, and the SQL Server tests without
`DBMCP_TEST_SQLSERVER`, unless `DBMCP_TEST_REQUIRE_DATABASES=true` (CI's Linux jobs), which makes them fail instead. README.md, under Testing, has both values for the compose databases. The smoke tests start the
built server and need no database. The SQL Server tests work in databases of their own, `dbmcp_it_<run>` and
`dbmcp_it_<run>_other`, and drop them at the end.

## Rules

- **Raise `<Version>` in `src/Xsolon.DbMcp/Xsolon.DbMcp.csproj` (SemVer), and both `version` values in
  `src/Xsolon.DbMcp/.mcp/server.json` with it, and add a `CHANGELOG.md` entry with every change under `src/`.**
  `ServerJsonTests` fails when `server.json` and `<Version>` differ. CONTRIBUTING.md, under Releasing, has the release
  steps.
- **stdout is the protocol** under `serve`. Every log line goes to stderr. Never write to `Console.Out`, except
  for `dbmcp check`'s report, a command for a terminal that serves no protocol.
- **Register tools per class**, with `WithTools((IEnumerable<Type>)…)`, never by assembly scan. A bare `Type[]` binds
  the SDK's generic overload and registers nothing. `ToolRegistrationTests` pins the 7 names and their annotations, so
  a new or renamed tool changes that test and the README.
- **Build no SQL text from any argument but `query`.** Names and patterns go to the database as parameters.
- **Expected errors are `McpException`s** whose message says what happened and what to do. `DatabaseTools` returns
  them as error results. If it threw them, the SDK would prefix them and log each with a stack trace. Any other
  exception is a bug. `ArgumentCheck`, a call-tool filter, answers arguments that wouldn't bind before the SDK binds
  them, from each tool's input schema. It refuses only what the binder would refuse.
- **Configuration is the settings file plus `DBMCP_Connections__<name>__ConnectionString`, nothing else.** The host
  is `Host.CreateEmptyApplicationBuilder`, so it reads no appsettings.json, environment variable or command line. The
  settings file is the policy, and the working folder is whatever repo the session is in, which must not be able to
  change it.
- **No `InvariantGlobalization`.** Microsoft.Data.SqlClient refuses to open a connection under it.
- **Npgsql 10 or later.** From 10.0, Npgsql trusts only the `Root Certificate` a connection string names, where
  earlier versions added it to the machine's store.

## The safety model

- **The login decides what a connection can write.** The login is the boundary. On production, use a read-only role
  or login.
- **`ReadOnly` and `Databases` are the server's two policy rules.** A read-only connection runs only what
  `StatementClassifier` calls a read: one statement on Postgres, a batch on SQL Server. The server runs it in a
  transaction that it rolls back, and Postgres sessions also start with `default_transaction_read_only`. The server
  refuses anything else before it opens a connection. The check reads text and is not a boundary.
- **`Databases` limits the database a call opens, not what its SQL names.** A `database` argument off the list is
  refused before anything connects, and `Call.OpenAsync` checks again before it opens. Names compare with the engine's
  `DatabaseNameComparer`. A three-part name on SQL Server, or `dblink` on Postgres, still reaches other databases.
- **`StatementClassifier.Refusal` refuses `SET PARSEONLY` on every SQL Server connection.** A later
  `SET PARSEONLY OFF` in the same batch makes the statements between them run, and a "parse-only" check has created a
  table that way. Never loosen it without re-running the integration test that pins it.
- **`explain_query` with `analyze` runs the statement in a transaction it rolls back.** On SQL Server,
  `StatementClassifier.Refusal` takes only a `SELECT`, `INSERT`, `UPDATE`, `DELETE` or `MERGE` with no `EXEC`,
  pass-through rowset function or transaction control, on every connection: a `COMMIT` in dynamic SQL ends the
  transaction and keeps the write. When a statement fails after its transaction has ended, the engine says what ran
  may have been committed.
- **A connection per call**, with `Pooling=false`. An idle session holds nothing, no session state carries from one
  call to the next, and closing the connection rolls back whatever a batch left open.
- **Calls queue** one at a time per Postgres login, because a role's CONNECTION LIMIT counts every database, and per
  connection and database on SQL Server. The server retries only a failed connect, never a statement.

## Layout

- `src/Xsolon.DbMcp/`: `Program.cs` (`serve --settings`, `check --settings`), `Configuration/` (the settings file),
  `Connections/` (registry, gate, engines, the login check), `Sql/` (stripping and the read check), `Output/`
  (Markdown tables and the limits), `Tools/` (the 7 tools, `ToolRunner`, the server instructions), `.mcp/server.json`
  (how an MCP client runs the package, for nuget.org).
- `.github/workflows/`: `ci.yml`, and `release.yml`, which a `v<version>` tag starts.
- `tests/Xsolon.DbMcp.Tests/`: unit tests, with a fake engine (`TestDoubles.cs`).
- `tests/Xsolon.DbMcp.IntegrationTests/`: Postgres and SQL Server tests, and stdio smoke tests.
- `docker-compose.yml`, `tests/compose/`: the test databases.
- `examples/`: the commented settings file the README points to, which `ExamplesTests` loads, and the launchers that
  set connection strings from the OS secret store. A launcher must write nothing to stdout.
- Catalog SQL for SQL Server uses `FOR XML PATH`, not `STRING_AGG`, so it runs on servers older than 2017. It joins
  catalog strings with `COLLATE DATABASE_DEFAULT`, because the `*_desc` columns' own collation fails a join with
  Msg 451.

# Contributing

For anything larger than a fix, open an issue first, so we can agree on the change before you write it.

## Build and test

You need the .NET 10 SDK, and Docker for the database tests.

```sh
dotnet build src/Xsolon.DbMcp -c Release              # warnings are errors
dotnet test tests/Xsolon.DbMcp.Tests                   # unit tests, no database
docker compose up -d --wait                             # throwaway Postgres and SQL Server
export DBMCP_TEST_POSTGRES='Host=127.0.0.1;Port=55432;Database=dbmcp_test;Username=dbmcp_test;Password=Dbmcp-test-only-1'
export DBMCP_TEST_SQLSERVER='Server=127.0.0.1,51433;User ID=sa;Password=Dbmcp-test-only-1;TrustServerCertificate=true'
dotnet test tests/Xsolon.DbMcp.IntegrationTests        # Postgres and SQL Server tests, and stdio smoke tests
docker compose down -v
```

In PowerShell, set the two variables with `$env:DBMCP_TEST_POSTGRES = '…'` and `$env:DBMCP_TEST_SQLSERVER = '…'`.
README.md, under Testing, has the details.

## The rules

- **stdout is the protocol.** Every log line goes to stderr. Never write to `Console.Out`.
- **Register tools per class**, with `WithTools((IEnumerable<Type>)…)`, never by assembly scan.
  `ToolRegistrationTests` pins the 7 tools, their names and their annotations, so a new or renamed tool changes that
  test and the README.
- **Build no SQL text from any argument but `query`.** Names and patterns go to the database as parameters.
- **Expected errors are `McpException`s** whose message says what happened and what to do.
- **The read-only check only gets stricter**, unless an integration test proves a looser rule safe on the engine it
  touches. The server keeps refusing `SET PARSEONLY` on every SQL Server connection.
- **Every change under `src/` raises `<Version>`** in `src/Xsolon.DbMcp/Xsolon.DbMcp.csproj` (SemVer) and adds an
  entry to `CHANGELOG.md`.

`CLAUDE.md` has the same rules and the safety model, for agents working in the repo.

## Pull requests

- Keep a pull request to one change, with tests that pin it.
- CI builds and tests on Linux and Windows. On Linux it runs the database tests against `docker-compose.yml`. On
  Windows the database tests skip and the stdio smoke tests run.
- By contributing, you license your contribution under the MIT license.

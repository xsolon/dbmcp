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
Without them the database tests skip; `DBMCP_TEST_REQUIRE_DATABASES=true` makes them fail instead, as CI's Linux jobs
do. README.md, under Testing, has the details.

## The rules

- **stdout is the protocol** under `serve`. Every log line goes to stderr. Never write to `Console.Out`, except
  for `dbmcp check`'s report, a command for a terminal that serves no protocol.
- **Register tools per class**, with `WithTools((IEnumerable<Type>)…)`, never by assembly scan.
  `ToolRegistrationTests` pins the 7 tools, their names and their annotations, so a new or renamed tool changes that
  test and the README.
- **Build no SQL text from any argument but `query`.** Names and patterns go to the database as parameters.
- **Expected errors are `McpException`s** whose message says what happened and what to do.
- **The read-only check only gets stricter**, unless an integration test proves a looser rule safe on the engine it
  touches. The server keeps refusing `SET PARSEONLY` on every SQL Server connection.
- **Every change under `src/` raises `<Version>`** in `src/Xsolon.DbMcp/Xsolon.DbMcp.csproj` (SemVer), and both
  `version` values in `src/Xsolon.DbMcp/.mcp/server.json` with it, and adds an entry to `CHANGELOG.md`. A unit test
  fails when `server.json` and `<Version>` differ.

`CLAUDE.md` has the same rules and the safety model, for agents working in the repo.

## Pull requests

- Keep a pull request to one change, with tests that pin it.
- CI builds and tests on Linux and Windows. On Linux it runs the database tests against `docker-compose.yml`. On
  Windows the database tests skip and the stdio smoke tests run.
- By contributing, you license your contribution under the MIT license.

## Releasing

A tag `v<version>` on main releases that version. Pushing the tag starts
[the release workflow](.github/workflows/release.yml), which runs these jobs in order.

1. `check` fails unless the tag is `v` followed by `<Version>`, `CHANGELOG.md` has an entry for that version, and the
   tagged commit is on main.
2. `test` builds and tests the way CI does, on Linux and Windows. On Linux it runs the database tests against
   `docker-compose.yml` and packs the package, once.
3. `publish` runs in the `nuget` environment and waits there for approval. It attests the package's build provenance
   and pushes the package to nuget.org with Trusted Publishing. The repo stores no API key.
4. `release` creates the GitHub Release. Its notes are the version's `CHANGELOG.md` section, and the package is
   attached.

### Cut a release

1. In a pull request, raise `<Version>` and both versions in `src/Xsolon.DbMcp/.mcp/server.json`. Head the
   `CHANGELOG.md` entry `## [<version>] - <yyyy-mm-dd>`, and add the version's link above the other links at the end of
   the file. The link compares the last tag with the new one, as in
   `[1.3.6]: https://github.com/xsolon/dbmcp/compare/v1.3.5...v1.3.6`. Only tagged versions get a link.
2. Merge the pull request after CI passes.
3. Tag the merged commit on main and push the tag.

   ```sh
   git switch main
   git pull --ff-only
   git tag -a v<version> -m "dbmcp <version>"
   git push origin v<version>
   ```

4. Open the run in the repo's Actions tab. When `check` and `test` pass, choose **Review deployments**, select
   `nuget` and approve it.
5. nuget.org validates the package before it lists it, which can take several minutes. Check the package page and the
   GitHub Release.

When a job fails, fix the cause and re-run the failed jobs from the run's page. nuget.org takes each version once, so
a re-run of `publish` fails once the push has succeeded. A fix to the package needs a new version.

The attestation covers the package attached to the GitHub Release.
`gh attestation verify Xsolon.DbMcp.<version>.nupkg --repo xsolon/dbmcp` checks that file. nuget.org adds its own
repository signature to every package, so the file it serves has another digest and doesn't match the attestation.

### One-time setup

The owner does these steps once, before the first tag.

1. On nuget.org, sign in as the account that will own `Xsolon.DbMcp`. Open the account menu and choose
   **Trusted Publishing**. Create a policy with these values.
   - **Policy Name** `dbmcp`
   - **Package Owner** your account
   - **CI/CD Provider** GitHub Actions
   - **Repository Owner** `xsolon`
   - **Repository** `dbmcp`
   - **Workflow File** `release.yml`
   - **Environment** `nuget`
   - **Select Scopes**, **Push** with **Push new packages and package versions**, because the first release creates
     the package
   - **Glob Patterns and Packages** `Xsolon.DbMcp`
2. On GitHub, open the repo's **Settings**, then **Environments**, and choose **New environment**. Name it `nuget`.
   - Under **Required reviewers**, add yourself. Leave **Prevent self-review** off, because the person who pushes the
     tag also approves the run.
   - Under **Deployment branches and tags**, choose **Selected branches and tags** and add a tag rule `v*`.
   - Save the protection rules.
3. In the repo's **Settings**, open **Secrets and variables**, then **Actions**, then the **Variables** tab. Add a
   repository variable `NUGET_USER` whose value is the nuget.org user name that created the policy. Use the profile
   name, not the email address.

A workflow that names an environment that doesn't exist creates it with no protection rules. Create `nuget` before
the first tag, so the first release waits for approval.

# Changelog

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.5.1] - 2026-12-18

### Fixed

- On Postgres, a call's budget (`ToolCallTimeoutSeconds`) couldn't stop it while it connected to a server that takes
  the TCP connection but never answers. Npgsql ignores the call's cancellation once the TCP connection is up and waits
  for the server's first reply until its own connect timeout, so the call ran to `ConnectTimeoutSeconds` (up to 1,024
  s) past its budget, holding its login's queue. Each attempt to connect, the retries after 1, 2 and 4 s included, now
  gets a connect timeout no longer than what is left of the budget plus a quarter second, in whole seconds rounded up.
  The call ends at most about a second and a quarter past its budget, and says the budget ran out. `dbmcp check` keeps
  to `ToolCallTimeoutSeconds` the same way.

### Tests

- Unit tests for each attempt's connect timeout: what is left of the budget after each retry delay, a shorter timeout
  in the string, a budget all but spent (never 0, which waits forever), a budget cancelled before an attempt (a
  cancellation, not a refused string), a call without a budget, a tool call with a longer `timeoutSeconds`, and
  `dbmcp check`. The integration test against a server that never answers now gives the
  connect a 20 s timeout and a 2 s budget: on Postgres the call took 20 s before this fix and takes 3 s now.

## [1.5.0] - 2026-12-18

### Added

- `dbmcp check --settings <file>`, a command for a terminal, says what each connection's login can write. It reads
  the settings file as `serve` does, opens each connection's own database and every database its `Databases` lists,
  and runs fixed catalog queries that change nothing. For each connection it prints the server version, the login,
  whether the session uses TLS, and what lets the login write: on Postgres, superuser, `CREATEROLE`, `CREATEDB` or
  `BYPASSRLS` (its own or a role's it can `SET ROLE` to), `pg_write_all_data`, owning the database, `CREATE` on the
  database or a schema, and a table it can write; on SQL Server, `sysadmin`, `CONTROL SERVER`, the fixed database roles
  that write, and `CONTROL`, `ALTER`, `INSERT`, `UPDATE` or `DELETE` on the database, a schema, a table or a view. A
  read-only connection whose login can write gets a PROBLEM line, and the command exits with 2. It exits with 3 when
  it couldn't check a connection or a database, and with 0 otherwise. The report goes to stdout; under `serve`,
  stdout is still the protocol alone.
- The usage line lists both commands.

### Tests

- Unit tests run the command over the fake engine: which databases it opens and in what order, the report, and each
  exit code. Integration tests check the tests' own logins on both engines (an owner with `CREATEROLE`, `sysadmin`, and
  a reader), a login with one table grant, a Postgres role it can `SET ROLE` to, and `db_datawriter`. A stdio smoke test
  runs the command and checks its stdout, stderr and exit code.

## [1.4.7] - 2026-12-16

### Fixed

- A row wider than the room left in a reply showed no rows and advised a `maxCellLength` "up to" `MaxOutputChars`,
  which can never fit. With `MaxOutputChars` 2,000, `SELECT repeat('y', 3000)` with a `maxCellLength` of 40,000
  said "pass maxCellLength, up to 2000". A call's `maxCellLength`, and `MaxCellLength` in the settings, now stop at
  the longest value a reply can show, `MaxOutputChars` less 700, so that row shows, cut at 1,300 characters, and the
  note about cut values advises no more than that. A first row that is still too wide, of several long values, says
  which `maxCellLength` fits: "Pass maxCellLength N or less, or select fewer columns." A later result set that
  doesn't fit says where it stopped, as before, since it met only what the earlier ones left.
- The notes at the end of a reply share 600 characters, and those that didn't fit were dropped without a word, last
  first. Twenty `PRINT` messages could push out the note that the batch left a transaction open and that it was
  rolled back. That note is now always kept. When the notes don't all fit, the server's messages and notices are left
  out first, the others keep their order, and a last line says how many notes were left out.
- The usage line said `usage: Xsolon.DbMcp serve --settings <file>`. It now names the command, `dbmcp serve`.
- CI passed when the database tests skipped, so a misnamed variable would have let a release through untested. The
  Linux jobs of ci.yml and release.yml set `DBMCP_TEST_REQUIRE_DATABASES=true`, which makes a database test fail,
  not skip, when its variable is missing.

### Tests

- Unit tests for which notes are kept, the advice for a row too wide and the cell length ceiling. Integration tests
  for the issue's repro on Postgres, and for a full reply of `PRINT` messages that still says the open transaction was
  rolled back on SQL Server. The usage smoke test checks the line.

## [1.4.6] - 2026-12-16

### Fixed

- A tool call whose arguments the SDK couldn't bind, such as `execute_query` without `query` or with a `maxRows` of
  `"abc"`, returned only "An error occurred invoking 'execute_query'.", and stderr got the binding exception with its
  stack trace. A call-tool filter now checks the arguments against the tool's input schema first. A missing argument,
  or a value of the wrong JSON type, gets an error result that names the argument and what it takes, such as
  "maxRows must be a whole number, such as 100, not a string.", and nothing is logged. What bound before still
  binds: `null` for an optional argument or a string, a whole number written as a string, and an argument the tool
  doesn't have, which is ignored.

### Tests

- Unit tests read each tool's own input schema: every required argument missing, every argument of the wrong type,
  and what binds going through. A stdio smoke test sends arguments that don't bind and arguments that do, and checks
  that stderr holds no exception.

## [1.4.5] - 2026-12-16

### Fixed

- A limit had no maximum, and a very large timeout made every call fail with an `ArgumentOutOfRangeException`, as
  the call's cancellation timer refused its budget. Each limit now has a maximum, and a larger value is capped, with
  a warning on stderr: 86,400 for the three timeouts, 1,024 for `ConnectTimeoutSeconds` as before, 1,000,000 for
  `MaxRows` and `MaxRowsCeiling`, and 10,000,000 for `MaxCellLength` and `MaxOutputChars`. A whole number too large
  for a 32-bit integer is capped too, where it used to keep its default as if it weren't a number.
- A `MaxOutputChars` below 1,200 was raised to 1,200 without a word, and messages quoted the smaller value. It is now
  raised as the settings load, with a warning on stderr, and messages quote 1,200.

### Changed

- The warning for a `ConnectTimeoutSeconds` above its maximum writes the number as `1,024`, as the other limits'
  warnings do.

### Tests

- Unit tests pin each limit's cap and its warning, a number past a 32-bit integer, a fraction, the `MaxOutputChars`
  floor, the largest call budget, a string each provider takes at the largest limits, and the issue's repro: a call
  with every limit at the largest integer.

## [1.4.4] - 2026-12-16

### Fixed

- On SQL Server, a call that ran past its budget while its statement ran came back as SqlClient's "A severe error
  occurred on the current command. Operation cancelled by user", because SqlClient reports a cancelled command as a
  `SqlException`. A budget that ran out while connecting could come back as a failure to connect, on either engine.
  Once the budget has run out, any failure is now the budget's timeout, which says whether the call was waiting its
  turn, connecting or running. A message the server had already given, such as that what ran may have been
  committed, is kept.
- A failure to connect after the budget ran out, or after the client cancelled the call, is no longer retried. A
  call the client cancels goes to the SDK as a cancellation, whatever the provider threw.
- On SQL Server, a call that timed out waiting for its turn said it waited for "the same login". It now names the
  connection and database it waited for. On Postgres it says that calls on one login run one at a time, whatever
  their database.
- The queue for each login, or each connection and database, lasted as long as the server, and on SQL Server the
  key holds the call's `database` argument, so every name a call tried left a queue behind. A queue now lasts only
  while a call holds it or waits for it.

### Tests

- Unit tests pin a budget that runs out while running or connecting, whatever the provider throws; a message given
  as it runs out; a call the client cancels; both waiting messages; and queues that go once idle.
- Integration tests on both engines pin a budget that runs out while the statement runs, behind another call, and
  while connecting to a local listener that never answers. The connect test needs no database, so it runs on every
  CI job.

## [1.4.3] - 2026-12-15

### Fixed

- A connection string that parses but that the provider refuses when it creates a connection, because two of its
  settings don't go together, showed as `ok`, and then every call on it failed as "dbmcp failed unexpectedly", with a
  stack trace on stderr. SqlClient refuses `Authentication=ActiveDirectoryIntegrated` with a `Password`, and Npgsql
  refuses `Target Session Attributes` other than `any` with a single host. At startup the server now builds each
  string as a call would and creates a connection without opening it, and a refused string makes its connection
  unavailable. The reason gives the provider's message when that message quotes none of the string's values, and
  otherwise only the kind of error.
- Should the provider still refuse a string as a call builds or creates a connection, the call fails as a connect
  failure that says so, without the provider's message, and is not retried.

### Tests

- Unit tests pin both providers' refusals at startup, a multi-host string that Npgsql takes, a refusal whose message
  quotes the string, and a refusal at call time.

## [1.4.2] - 2026-12-15

### Fixed

- A name or setting given twice in the settings file failed open. Of two connections with one name, the first was
  served and the second was unavailable, and inside a connection the later of `"ReadOnly": true, "readonly": false`
  won without a word, so a connection meant to be read-only could be served writable. Now every connection whose
  name the file gives more than once is unavailable, and so is a connection that gives one setting twice, in any
  case. The reason names the setting and how it was spelled.
- A limit that `Limits` gives twice keeps its default, with a warning. A file that gives `Connections` or `Limits`
  twice is refused at startup, with exit code 1.
- An unknown `Engine` is no longer quoted in the reason, on stderr, in `list_connections` or in the server's
  instructions, in case a connection string was pasted into that field. The reason says it is neither `postgres` nor
  `sqlserver`. (#31)

### Tests

- Unit tests pin a name given twice and three times, each setting given twice in another case, a repeated limit, a
  repeated section, and an unknown engine that never shows.

## [1.4.1] - 2026-12-15

### Security

- `explain_query` with `analyze` could keep a write on a SQL Server connection that isn't read-only, although the tool
  promises to roll the statement back. A `COMMIT` inside dynamic SQL, such as `EXEC('COMMIT; DELETE …')`, ended the
  transaction, the statements after it stayed, and the reply was a bare Msg 266. With `analyze`, SQL Server now takes
  only a `SELECT`, `INSERT`, `UPDATE`, `DELETE` or `MERGE`, with or without `WITH`, that holds no `EXEC`, `EXECUTE`,
  `OPENQUERY`, `OPENROWSET` or `OPENDATASOURCE`, on every connection. Read-only connections were not affected,
  because their read check already refused `EXEC`.
- When a SQL Server statement fails after the transaction dbmcp runs it in has ended, as a trigger's `COMMIT` ends
  it, the reply now says that what ran may have been committed. This covers `explain_query` with `analyze` and
  `execute_query` on a read-only connection.

### Changed

- The `explain_query` description and the README say what `analyze` takes on SQL Server, and that the rollback can't
  undo what runs outside its transaction, such as a sequence's next value or a write through `dblink` on Postgres.

### Tests

- Unit tests pin the statements `analyze` takes and refuses on SQL Server, and that it refuses them before anything
  is opened.
- Integration tests on SQL Server refuse the issue's `EXEC('COMMIT; DELETE …')` and keep the row, show that the
  engine reports the kept write if the check misses it, report a trigger's `COMMIT`, and don't report one after an
  ordinary error.

## [1.4.0] - 2026-12-15

### Added

- A connection can list the databases it may reach, in a `Databases` array in the settings file. A `database`
  argument outside the list is refused before anything connects, on every tool that takes one, and the refusal names
  the databases the connection may reach. `list_databases` shows only the listed databases that exist, and
  `list_connections` shows the list in a new `databases` column, or `any`. Names are exact and compare as the engine
  compares them, exactly on Postgres and without case on SQL Server. A connection without `Databases` works as before.
- A connection is unavailable when its `Databases` isn't an array, is empty, holds an entry that isn't a non-empty
  string, names one database twice, or leaves out the database its connection string names.

### Tests

- Unit tests pin each settings error, the refusal on all five tools before anything is opened, `list_databases`
  filtering, an own database off the list, the comparison on each engine, and the fallback that reads the list through
  the database a call names.
- Integration tests on both engines reach a listed second database, refuse an unlisted one before connecting, and
  filter `list_databases`. The SQL Server tests make a second database, `dbmcp_it_<run>_other`, and drop it.

## [1.3.5] - 2026-12-15

### Added

- The package is an MCP server as well as a .NET tool. Its `.mcp/server.json` tells an MCP client to run
  `serve --settings <file>` and names the `DBMCP_Connections__<name>__ConnectionString` variables. nuget.org builds
  the MCP configuration it shows from that file.
- A release workflow publishes a version to nuget.org when its tag is pushed. It checks the tag against `<Version>`
  and this file, runs the tests, attests the package's build provenance, publishes it with nuget.org Trusted
  Publishing and creates the GitHub Release.

### Changed

- The server runs on a later major version of .NET when .NET 10 isn't installed, because `RollForward` is `Major`.
  Where .NET 10 is installed, it still runs on .NET 10.
- The README links to the repo's other files by their GitHub address, so the links also work on nuget.org.
- The README's quick start installs the command from NuGet, or runs it with `dnx`, and keeps building from source as
  another way.

### Tests

- Unit tests pin the versions in `.mcp/server.json` to `<Version>`, and pin its package ID and the server's
  arguments.

## [1.3.4] - 2026-12-15

### Security

- A `ReadOnly` connection could commit a write. The read check read some text differently from the engine, so it saw
  one read where the engine saw more statements, and one of them could end the rolled-back transaction. The check now
  reads comments, strings and names as each engine does. A carriage return ends a `--` comment on both engines. On
  Postgres an `E'…'` string keeps its backslash escapes across a continued line, and `#` and `@` are operator
  characters, so a quote may follow them.
- On Postgres a read-only call sends only the statement the check read, as one statement of the protocol, and so does
  `explain_query` on every connection. Postgres refuses text that holds more than one statement there, and nothing
  runs.
- On SQL Server a write to a `#name` stays exempt only where the name is a temp table. An `UPDATE #t` or `DELETE #t`
  with a `FROM` clause counts as a write, because `#t` can be another table's alias there. A write to a `#name` also
  counts as a write when the batch may define a common table expression with a quoted name or a `#name`.
- On SQL Server a read-only batch that ends dbmcp's transaction fails, and the error says that what the batch did may
  have been committed. Before, the reply said that nothing the batch did stayed.
- The macOS and Linux launcher gives the connection strings to dbmcp in the environment only. Before, they were on
  `env`'s command line, where the process list showed them while dbmcp started. The launcher now needs an `env` with
  the `-S` option.

### Tests

- Unit tests pin how each dialect reads comments, strings, dollar quotes and names, the reported texts on both
  engines, and that a read-only Postgres call sends only its statement.
- Integration tests on both engines send each reported text to a read-only connection and check that the call is
  refused and every row stays. Others send text the engine reads as more than one statement straight to the engine.
  They check that Postgres refuses it, and that SQL Server reports a transaction the batch ended.

## [1.3.3] - 2026-12-15

### Fixed

- A connection string that sets a keyword twice makes its connection unavailable. Both providers keep the last value
  and say nothing, so a password with an unquoted `;`, as in `Password=ab;Database=cd`, could replace an earlier
  `Database` and show `cd`, the rest of the password, in `list_connections`. Synonyms count as one keyword. The reason
  names the two parts by number and the keyword by the provider's name, and points at the password when the later part
  follows it. The connection shows no server, login or database.
- A login that fails with Postgres SQLSTATE 28P01 or SQL Server error 18456 says when the password is unquoted and
  another part follows it. The error names that part's keyword and says to quote a password that holds `;`.

### Tests

- Unit tests pin the reasons, and that a keyword set twice shows no part of the password in the reason, the startup
  line, the error a call gets or `list_connections`.
- Integration tests on both engines pin the login hint, and that a quoted password or a password in last place gets
  none.

## [1.3.2] - 2026-12-15

The first public release.

### Fixed

- A connection string that doesn't parse no longer shows any of its text. Its reason went to `list_connections`, to
  the error a call to that connection gets, and to the startup line on stderr, which an MCP client may keep in a log
  file. The reason quoted the provider's message, and both providers quote everything before a pair's `=` as the
  keyword, lowercased. In a pasted URI such as `postgresql://app:password@host/db`, or after a password that holds an
  unquoted `;`, that text is the password. SqlClient also quotes a value it can't convert, such as the one in
  `Connect Timeout=abc`.
- The reason now says what is wrong without quoting the string. It says when the string looks like a URI, and shows
  the `Key=value` form the engine takes. Otherwise it names the part the provider stopped at, by its number, and says
  why. The part may have no `=`, a quote that doesn't close, a keyword the engine doesn't take, or a value its keyword
  doesn't take. When the part follows the password, the reason says to quote a password that holds `;`. Otherwise it
  suggests a keyword from the provider's list that is one or two letters away.
- A Postgres string that names `Multiplexing` or `Write Coalescing Buffer Threshold Bytes` says that Npgsql 11 removed
  the keyword, which it names from dbmcp's own list.
- A settings file that isn't valid JSON is reported by line and byte. The JSON parser's message quoted the character
  it stopped at, which can be one of a connection string's.

### Tests

- Unit tests pin that a Postgres URI, a SQL Server URI, and a password with an unquoted `;` on each engine show no
  part of the password in the reason, the startup line, the error a call gets or `list_connections`, in any case. So
  do 20 more strings that fail in their form, a keyword or a value.
- Unit tests pin the reasons, the suggestions, the part numbers, and that a quoted password with `;` parses and stays
  hidden.
- The multiplexing test checks that the reason names the removed keyword, and no longer looks for the keyword the
  string spells.
- A unit test pins that a settings file that isn't valid JSON is reported without quoting it.

## [1.3.1] - 2026-12-14

### Fixed

- A SQL Server `vector` value shows its numbers, where it showed its .NET type name. It shows as the JSON array that
  SQL Server reads in `CAST`, such as `[1,2,3]` or `[0.5,-1.25]`, each number in invariant culture and as short as it
  can be while it still reads back as the same value. A long vector is cut at `maxCellLength` like any other value,
  and a NULL vector shows as `NULL`.
- A `float16` vector, which SQL Server 2025 allows only with the database scoped configuration `PREVIEW_FEATURES` on,
  comes from the server as JSON text and shows as that text. When SqlClient reads one as `SqlVector<Half>`, from a
  server that sends it in binary, it shows as a JSON array like a `float32` one.

### Tests

- Unit tests pin how a vector shows: the array, invariant numbers, a `float16` vector, NULL, and a long one cut.
- An integration test reads a `vector` column on SQL Server 2025 and casts the array it shows back to a vector.

## [1.3.0] - 2026-12-14

### Changed

- The server runs on Npgsql 11, Microsoft.Data.SqlClient 8, Microsoft.Extensions.Hosting 11 and ModelContextProtocol
  2.4.1. Npgsql 11 needs the 11.x Microsoft.Extensions packages, so Hosting moved to 11 with it.
- Npgsql 11 removed multiplexing. A Postgres connection string that names `Multiplexing` or
  `Write Coalescing Buffer Threshold Bytes` no longer parses, whatever the value, and its connection shows as
  unavailable with the reason. Remove the keyword. The server no longer sets `Multiplexing=false` itself, because no
  string can turn multiplexing on.
- SqlClient 8.0.0 asks for Microsoft.Bcl.Cryptography 10.0.15, which has a high severity advisory
  (GHSA-jhxf-6qff-p2jg). The server references the patched 10.0.16 itself.

### Tests

- The tests run on xunit.runner.visualstudio 4.0.2 and Microsoft.NET.Test.Sdk 18.13.0, still with xunit 2.9.3. The
  runner discovers the same tests that 3.1.5 did.
- A new test pins that a Postgres string that names `Multiplexing` makes its connection unavailable.

## [1.2.0] - 2026-12-14

### Changed

- Renamed to `Xsolon.DbMcp` (assembly, namespace and package id), packaged as the .NET tool `dbmcp`.
- The default `Application Name`, used when a connection string sets none, is now `dbmcp`.
- An Integrated Security login on SQL Server shows as `user (Kerberos)` off Windows. Windows keeps
  `DOMAIN\user (Windows)`.
- When a Postgres role's connection limit is reached, the error now says how to free a connection.
- A refusal on a read-only connection, and `list_connections`, now say that the connection's settings make it
  read-only.

### Tests

- The integration tests run against `docker-compose.yml` (Postgres 19 and SQL Server 2025) on any OS with Docker. They
  replace a Windows-only setup script. CI runs them on Linux.
- The test count is unchanged. The tests use neutral names, and the assertions on the default application name, the
  connection-limit message, the read-only refusal and the Integrated Security label follow the changes above.

## [1.1.0] - 2026-12-03

### Added

- The SQL Server engine, and the T-SQL read check for read-only SQL Server connections.
- The server refuses `SET PARSEONLY` on every SQL Server connection.

## [1.0.0] - 2026-11-17

### Added

- The server, with the Postgres engine: 7 tools over named connections, a connection per call, read-only connections
  and output limits.

[1.5.0]: https://github.com/xsolon/dbmcp/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/xsolon/dbmcp/compare/v1.3.5...v1.4.0
[1.3.5]: https://github.com/xsolon/dbmcp/releases/tag/v1.3.5

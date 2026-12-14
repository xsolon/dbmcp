# Changelog

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.2.0] - 2026-12-14

The first public release.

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

[1.2.0]: https://github.com/xsolon/dbmcp/releases/tag/v1.2.0

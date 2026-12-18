# Security

## Supported versions

Security fixes go into the latest minor release only. To get a fix, upgrade to it.

## Reporting a vulnerability

Report it privately, through this repository's **Security** tab ("Report a vulnerability"). Please don't open a public
issue for it. Say what an attacker can do, on which engine and version, and how to reproduce it.

## The threat model

dbmcp gives an agent a way to run SQL. Plan for an agent that makes mistakes, and for one that follows instructions
planted in text it read.

- **The read-only check is not a security boundary.** On a `ReadOnly` connection the server refuses anything its
  check doesn't read as a read, and runs the rest in a transaction it rolls back. The check reads the text, not what
  the server will do. A function called from a `SELECT` can write, and some effects outlast a rollback, such as taking
  the next value of a SQL Server sequence. The check stops an agent's honest mistakes, not a determined one. On
  Postgres the server sends a read-only call's statement as one statement of the protocol, so Postgres itself refuses
  text that holds a second one.
- **The database login is the boundary.** Every connection runs with its login's own rights, production included.
  Give an agent a login with no more rights than you want it to have. On production, use a read-only role or login,
  and where you can, one that sees only the data it needs. `dbmcp check --settings <file>` reports what each
  connection's login can write and exits with 2 when a read-only connection's login can. It reads roles and grants:
  it says what a login can do, not what it will do, and doesn't see rights a function or module lends.
- **`Databases` narrows what one connection reaches, but doesn't make a login safe.** The server opens only the
  databases a connection's `Databases` lists. A query's own text can still reach another database the login may open,
  on SQL Server with a three-part name or `USE`, and on Postgres through an extension such as `dblink`. Where dev and
  production share a login, a separate login for each is still the fix.
- **Keep connection strings out of files.** Leave `ConnectionString` out of the settings file, and set
  `DBMCP_Connections__<name>__ConnectionString` from a secret store when the server starts. A client's `-e` option or
  `env` block writes the string, password included, to that client's configuration file.
- **Results are data, and may carry injected instructions.** A value in a table can hold text written to steer an
  agent. The server's instructions tell the agent never to follow such text. That is a request to the agent, not a
  control. Only the login's rights limit the damage.
- **What the server shows.** `list_connections` shows each connection's server, login and database, never its
  password. The server passes on the provider's error messages, which can name servers, databases and objects.

These are in scope:

- a way past the read-only check that the README doesn't already describe;
- a way for a call to open a database that its connection's `Databases` leaves out;
- a password or connection string that reaches the agent or a log;
- SQL built from an argument other than `query`;
- anything `dbmcp serve` writes to stdout outside the protocol.

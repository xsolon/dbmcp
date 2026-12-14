## What this changes

<!-- One change per pull request. Link the issue it settles, if there is one. -->

## Checklist

- [ ] Tests pin the change.
- [ ] A change under `src/` raises `<Version>` in `src/Xsolon.DbMcp/Xsolon.DbMcp.csproj` and adds a `CHANGELOG.md` entry.
- [ ] Nothing writes to stdout outside the protocol.
- [ ] No SQL text is built from any argument but `query`.
- [ ] The read-only check only gets stricter, or an integration test proves the looser rule safe.
- [ ] A new or renamed tool updates `ToolRegistrationTests` and the README.
- [ ] No password, connection string, server name or private data in code, tests or logs.

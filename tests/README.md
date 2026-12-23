# `tests/` — Automated Test Suites

> **AI agents:** Start at [../AGENTS.md](../AGENTS.md), then read [SteamSync.Core.Tests/CONTEXT.md](SteamSync.Core.Tests/CONTEXT.md) for isolation rules, the complete test-file index, and exact PowerShell commands.

## Projects

- [SteamSync.Core.Tests](SteamSync.Core.Tests/README.md) — isolated xUnit test suite referencing both `src/SteamSync.Core` and `src/SteamSync.UI`.

All default tests use temporary directories, in-memory loggers (`SyncLogger(false)`), and fake HTTP/process handlers. They do **not** touch real Steam files, `%AppData%\SteamSync`, running processes, or external networks.

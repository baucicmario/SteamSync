# `src/` — Solution Source Code

> **AI agents:** Start at [../AGENTS.md](../AGENTS.md), then read the matching component guide before editing:
> - [SteamSync.Core/CONTEXT.md](SteamSync.Core/CONTEXT.md) — core library, detectors, SQLite v2, media pipeline, Steam VDF sync
> - [SteamSync.UI/CONTEXT.md](SteamSync.UI/CONTEXT.md) — Avalonia 12.1.1 MVVM desktop app

## Projects

| Project | Output | Purpose |
|---|---|---|
| [SteamSync.Core](SteamSync.Core/README.md) | Class library (`net10.0-windows10.0.17763.0`) | Game detection, persistence, media/artwork caching, Steam VDF injection, logging |
| [SteamSync.UI](SteamSync.UI/README.md) | Windows desktop app (`WinExe`, `net10.0-windows10.0.17763.0`) | Avalonia MVVM UI for library browsing, settings, Edit Game, Fix Match, and sync |

Tests live in [../tests/SteamSync.Core.Tests](../tests/SteamSync.Core.Tests/README.md).

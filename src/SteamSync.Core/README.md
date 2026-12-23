# SteamSync.Core

> **AI agents:** Read [CONTEXT.md](CONTEXT.md) before editing anything here (module map, invariants, deferred legacy code, paired tests, and verification commands). Root rules: [../../AGENTS.md](../../AGENTS.md).

Core .NET class library (`net10.0-windows10.0.17763.0`) implementing game discovery, SQLite persistence, artwork/media caching, Steam shortcut injection, and logging for SteamSync.

## Folder Map

- [LibraryWorkflow.cs](LibraryWorkflow.cs) — end-to-end discovery, enrichment, match changes, and sync coordinator
- `Detection/` — 7 native launcher detectors (Epic, GOG, Ubisoft, EA, Battle.net, Rockstar, Xbox), `CustomFolderScanner`, `DiscoveryCache`, `DetectorStatus`, `LauncherActions`, `GameDetectionService`
- `Data/` — `SteamSyncDbContext` (SQLite `PRAGMA user_version = 2`), `GameRepository`, `SettingsStore`
- `Artwork/` — `MediaService` (`.cs`, `.Artwork.cs`, `.Matching.cs`), `MediaHttpClient`, `ArtworkIndex` (`media-index.json`)
- `Steam/` — `ShortcutProfile`, `ShortcutsVdfParser`, `ShortcutsVdfWriter`, `SteamInjectorService`, `SteamPathResolver`, `SteamProcessManager`, `AppIdGenerator` *(plus 6 unused legacy `*ExecutableGenerator.cs` files kept outside the sync path pending owner decision)*
- `Models/` — `DetectedGame`, `AppSettings`, `SteamShortcut`, `SteamGridDbModels`, `SteamStoreModels`
- `Utilities/` — `Crc32`, `ExecutableMetadataReader`, `TitleSanitizer`, `VrDetectionUtility`
- `Logging/` — `SyncLogger` (use `new SyncLogger(false)` in tests)
- `Assets/Logos/` — platform logos copied to output by `SteamSync.Core.csproj`

## Details & Verification

- Architecture & workflows: [../../docs/01-BIG-PICTURE.md](../../docs/01-BIG-PICTURE.md)
- Agent guide & invariants: [CONTEXT.md](CONTEXT.md)
- Referenced by `src/SteamSync.UI` and `tests/SteamSync.Core.Tests`

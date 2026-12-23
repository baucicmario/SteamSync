# `src/SteamSync.Core` — Component Context

> `net10.0-windows10.0.17763.0` | Used by `SteamSync.UI`, `SteamSync.Core.Tests`. Rules: [../../AGENTS.md](../../AGENTS.md).

Core engine: discovery, SQLite v2, settings, media/artwork cache, binary `shortcuts.vdf`, AppIDs, Steam process control, logging.

| Path | Key Symbols | Paired Tests |
|---|---|---|
| `LibraryWorkflow.cs` | `Load`, `DiscoverAsync`, `EnrichAsync`, `ChangeMatch`, `SyncAsync` | `WorkflowTests.cs` |
| `Detection/` (14) | `GameDetectionService`, `IGameDetector`, `DetectorStatus`, `DiscoveryCache`, `LauncherActions`, `CustomFolderScanner`, `EaContentIdResolver`, 7 detectors (`BattleNet`, `EaApp`, `EpicGames`, `Gog`, `Rockstar`, `Ubisoft`, `Xbox`) | `DiscoveryRegressionTests.cs`, `CustomFolderScannerTests.cs`, `GameDetectionServiceTests.cs`, `*DetectorTests.cs` |
| `Data/` (3) | `SteamSyncDbContext` (`user_version = 2`), `GameRepository`, `SettingsStore` | `LibraryTests.cs`, `AppSettingsTests.cs`, `WorkflowTests.cs` |
| `Artwork/` (5) | `MediaService` (`.cs`/`.Artwork.cs`/`.Matching.cs`), `MediaHttpClient`, `ArtworkIndex` | `MediaServiceTests.cs`, `ArtworkManagerTests.cs` |
| `Steam/` (7 active) | `AppIdGenerator`, `ShortcutProfile`, `ShortcutsVdfParser`, `ShortcutsVdfWriter`, `SteamInjectorService`, `SteamPathResolver`, `SteamProcessManager` | `SteamProfileTests.cs`, `ShortcutsVdfTests.cs`, `AppIdGeneratorTests.cs`, `SteamInjectorServiceTests.cs` |
| `Steam/` (**6 deferred**) | `Dummy`, `BattleNet`, `Ea`, `Epic`, `Gog`, `Ubisoft` `*ExecutableGenerator.cs` — **unused outside tests (`OQ-001`)** | `*ExecutableGeneratorTests.cs` |
| `Models/` (5) | `AppSettings`, `DetectedGame`, `SteamShortcut`, `SteamGridDbModels`, `SteamStoreModels` | `AppSettingsTests.cs`, `LibraryTests.cs` |
| `Utilities/` (4) | `Crc32`, `ExecutableMetadataReader`, `TitleSanitizer`, `VrDetectionUtility` | `AppIdGeneratorTests.cs`, `TitleSanitizerTests.cs`, `MediaServiceTests.cs` |
| `Logging/SyncLogger.cs` | File + observable log (`new SyncLogger(false)` in tests) | In-memory |
| `Assets/Logos/**` | Protected logos copied by `.csproj` | — |

## Invariants & Caveats

- **Identity:** Never key by `Title`; keep `SourcePlatform`+`SourceId`+`SourceScope`+`SourceTitle` separate from overrides and `SteamAppId`.
- **Reconciliation:** Demote installed → uninstalled only for `CompletedSources`. Failed/missing sources never imply uninstall.
- **Steam/artwork safety:** Never delete user shortcuts implicitly; preserve unknown VDF fields/tags/manual edits; atomic replace + `.bak` + `.steamsync.pending`; overwrite grid PNGs only when SHA-256 matches `media-index.json`.
- **Profiles/VR/limits:** Sync only `SelectedProfiles`; `IncludeUninstalledGames` defaults `false` (reversibly hides); never cache VR network failures (`AutoVR = null`); caps: `Store:2`, `Grid:3`, `CDN:4`, image `2`.
- **Keep Core testable:** Accept injected paths, `HttpMessageHandler`, `ISteamProcess`, `SyncLogger(false)`.
- **Do not touch without approval:** deferred `*ExecutableGenerator.cs` (`EpicExecutableGenerator.cs:77` has known `CS8604`). Note: `AppSettings.GetUninstalledImagesCacheDirectory()` is unused legacy (active caches: `Cache\Detection`, `Cache\Media`).

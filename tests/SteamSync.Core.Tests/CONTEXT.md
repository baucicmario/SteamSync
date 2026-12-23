# `tests/SteamSync.Core.Tests` — Component Context

> `net10.0-windows10.0.17763.0` | xUnit `2.9.2` | Uses `SteamSync.Core` & `SteamSync.UI`. Rules: [../../AGENTS.md](../../AGENTS.md).

## Isolation Rules (Mandatory)

- Temp directories only for DBs, settings, caches, fake Steam profiles, and scan roots.
- Always pass `new SyncLogger(false)` (in-memory).
- Fake `HttpMessageHandler` and `ISteamProcess` only — zero real HTTP, Steam installs, or processes.

## File Index (27 `.cs` files)

| Area | Files |
|---|---|
| Workflows & benches | `WorkflowTests.cs`, `BenchmarkFixture.cs`, `ScanPerformanceTests.cs` |
| SQLite v2 & settings | `LibraryTests.cs`, `AppSettingsTests.cs` |
| Steam VDF & profiles | `SteamProfileTests.cs`, `ShortcutsVdfTests.cs`, `AppIdGeneratorTests.cs`, `SteamInjectorServiceTests.cs` |
| Media, VR & Fix Match | `MediaServiceTests.cs`, `ArtworkManagerTests.cs` |
| Detection & titles | `DiscoveryRegressionTests.cs`, `CustomFolderScannerTests.cs`, `GameDetectionServiceTests.cs`, `TitleSanitizerTests.cs`, `BattleNetDetectorTests.cs`, `EaAppDetectorTests.cs`, `EpicGamesDetectorTests.cs`, `GogDetectorTests.cs`, `RockstarDetectorTests.cs`, `UbisoftDetectorTests.cs`, `XboxDetectorTests.cs` |
| UI ViewModels, isolated XAML startup and logging | `EditGameViewModelTests.cs`, `RuntimeTests.cs` (in-memory writers only) |
| Deferred legacy (`OQ-001`) | `EaExecutableGeneratorTests.cs`, `GogExecutableGeneratorTests.cs`, `UbisoftExecutableGeneratorTests.cs` |

## Commands (PowerShell)

```powershell
dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --nologo
dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~SteamProfileTests"
```

Opt-in benchmarks (`STEAMSYNC_BENCH_GAMES=100|1000`, `STEAMSYNC_SCAN_BENCH=1`): see [../../docs/PERFORMANCE.md](../../docs/PERFORMANCE.md). They assert **work counts** (0 warm remote/write churn), not real-world wall time. Add reproduced `V2-*` regressions as permanent tests here.

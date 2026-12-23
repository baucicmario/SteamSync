# L2 Contract — Feature or Launcher Detector

> Rules & approval gates: [../../AGENTS.md](../../AGENTS.md).

| Section | Contract |
|---|---|
| **Inputs** | Approved spec & acceptance criteria; relevant section of [../../docs/01-BIG-PICTURE.md](../../docs/01-BIG-PICTURE.md); matching component `CONTEXT.md` |
| **Allowed Scope** | Approved `src/` files + isolated tests + targeted doc updates (`docs/01-BIG-PICTURE.md`, `_ai/status.md`, `_ai/decisions.md`) |
| **Outputs** | Working minimal implementation + isolated tests + updated state/docs + `NOT_VERIFIED` list for unrun live checks |

## Steps

1. Confirm invariants before coding:
   - **New detector:** implement `IGameDetector` + inherit `DetectorStatus`; stable `SourceId`/`SourcePlatform`/`SourceScope`/`SourceTitle`; validate IDs strictly in `LauncherActions`; wire `AppSettings`, `GameDetectionService.ConfigureDefaults`, `LibraryWorkflow.Enabled`, `SettingsViewModel`, `SettingsView.axaml`.
   - **UI/Steam/Artwork:** keep heavy I/O off UI thread; use `SettingsStore` field ownership; never implicitly delete shortcuts or overwrite user artwork.
2. Implement the minimal change inside approved scope.
3. Add isolated tests (happy path, missing source, corrupt input, duplicate titles, caching/idempotency, cancellation as applicable).
4. Run `dotnet build SteamSync.sln -c Release` and `dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --nologo`.
5. Update `_ai/status.md` (and `_ai/decisions.md` for lasting choices).

## Stop & Ask (Checkpoint)

Stop if launcher protocol/manifest format is unconfirmed, or if work requires schema migration, new NuGet packages, or breaking existing `SteamAppId`/`shortcuts.vdf` compatibility.

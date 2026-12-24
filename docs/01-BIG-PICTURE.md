# SteamSync — Architecture, Workflows & Operations Guide

## Architecture Overview

SteamSync keeps the two-project structure (`SteamSync.Core` + `SteamSync.UI`). The Avalonia view models handle presentation, commands, and dispatching; `LibraryWorkflow` coordinates local discovery, persistence, media enrichment, artwork sync, and Steam shortcut updates on background threads.

```mermaid
flowchart LR
    UI["SteamSync.UI<br/>MainViewModel / GameListViewModel<br/>SettingsViewModel / EditGameViewModel"] --> STORE["SettingsStore<br/>settings.json (.bak)"]
    UI --> WF["LibraryWorkflow"]
    WF --> GDS["GameDetectionService"]
    GDS --> DET["8 IGameDetector impls<br/>+ DiscoveryCache"]
    DET --> ACT["LauncherActions<br/>product-ID URIs"]
    WF --> REPO["GameRepository<br/>SteamSyncDbContext (SQLite v2)"]
    WF --> MEDIA["MediaService<br/>MediaHttpClient + ArtworkIndex"]
    MEDIA --> API["Steam Store & SteamGridDB APIs<br/>shared original cache"]
    WF --> INJ["SteamInjectorService<br/>ShortcutProfile per selected profile"]
    INJ --> VDF["ShortcutsVdfParser / Writer<br/>atomic replace + .bak + journal"]
    INJ --> PROC["SteamProcessManager<br/>ISteamProcess (Force Sync)"]
```

## Component Responsibilities

| Component | Location | Responsibility |
|---|---|---|
| `LibraryWorkflow` | `src/SteamSync.Core/LibraryWorkflow.cs` | End-to-end discovery, enrichment, artwork sync, and shortcut sync orchestration |
| `GameDetectionService` | `src/SteamSync.Core/Detection/GameDetectionService.cs` | Runs enabled detectors, tracks completed vs incomplete scopes, manages `DiscoveryCache`, configures `LauncherActions`, deduplicates by `Platform` + `SourceId` |
| `DiscoveryCache` | `src/SteamSync.Core/Detection/DiscoveryCache.cs` | Caches parsed local manifests/metadata keyed by file length and UTC timestamp (`discovery-v1.json`) |
| `LauncherActions` | `src/SteamSync.Core/Detection/LauncherActions.cs` | Builds install/launch URIs strictly from validated product IDs (never display titles) |
| `SteamSyncDbContext` & `GameRepository` | `src/SteamSync.Core/Data/` | Transactional `PRAGMA user_version = 2` schema migration, batched upsert/reconciliation, preference persistence without probing Steam grids |
| `SettingsStore` | `src/SteamSync.Core/Data/SettingsStore.cs` | Single settings snapshot with atomic replacement and `.bak` backup; views mutate only the properties they own |
| `MediaService`, `MediaHttpClient`, `ArtworkIndex` | `src/SteamSync.Core/Artwork/` | Shared Store/SteamGridDB mapping, per-provider concurrency and throttling, shared originals cache, per-profile SHA-256 ownership index (`media-index.json`), grayscale/installing variant generation |
| `SteamInjectorService` & `ShortcutProfile` | `src/SteamSync.Core/Steam/` | Per-profile mutex-guarded merge, lossless VDF read/write, journal recovery, reversible hide/restore, collision protection, Force Sync lifecycle |
| `ShortcutsVdfParser` & `ShortcutsVdfWriter` | `src/SteamSync.Core/Steam/` | Strict binary KeyValues parser (rejects truncated/malformed input, preserves unknown fields and tag indices) and atomic writer with `.bak` backup |
| `VrDetectionUtility` | `src/SteamSync.Core/Utilities/VrDetectionUtility.cs` | Tokenized local VR marker/flag detection only; no HTTP calls |

## End-to-End Workflows

### 1. Startup & Library Load
The first process owns a session-local event. A second manual launch signals it to open the existing UI. The per-user Windows Run entry passes `--tray`. Avalonia uses explicit shutdown and creates the window only on demand. Tray Exit cancels work and drains saves. Setup waits for first display.

1. `MainViewModel` creates `SettingsStore`, `SyncLogger`, `SettingsViewModel`, and `GameListViewModel`.
2. `GameListViewModel.LoadAsync` loads saved rows from SQLite on a worker thread (no Steam grid probes or directory creation) and filters uninstalled entries according to `IncludeUninstalledGames`.
3. `SettingsViewModel.RefreshProfilesAsync` discovers numeric `userdata/<id>` profiles when opening Settings.

4. If the key is blank and setup has not been dismissed, the main window offers SteamGridDB validation. Authentication errors allow correction. Connectivity failures allow retry. Only a successful validation saves the entered key through the existing settings store.

### Automatic reconciliation

Tray startup starts automation directly. Manual startup waits for setup. Settings changes and pause/resume replace the cancellable schedule. The UI dispatcher serializes checks with manual commands. Checks defer during edits and busy operations. Discovery uses the existing metadata cache and complete-inventory rules. The next interval starts when work ends. The [session preview](../README.md#automatic-sync-and-steam-ownership) coalesces notifications by source and runs targeted discovery, including live additions when enabled. Shutdown cancels the loop and active operation and drains pending selections.

Each check reloads detached rows, updates the list and uses normal sync for selected profiles. During live sync SteamSync reads the shortcut file and committed journal without modifying either. The scheduler checks for exit every ten seconds after deferral. [Live mode](../README.md#experimental-artwork-refresh) uses one serial session per pass through a fixed local Steam debugger target.

Manual detection, monitored discovery and normal sync can add selected installed games for the signed-in, selected profile. The client account must agree with the Windows active user. SteamSync records intent in `shortcuts.vdf.steamsync.live` before requesting creation. It only configures a fresh Steam-assigned ID. An uncertain reply prevents blind retries. Once Steam exits, the profile merge checks the saved ID, name and command before tagging the entry and recording its source. Uncertain matches require review. The local library ID stays stable. Automatic removal requires a completed source scope.

Changed artwork can use the new ID immediately. Later passes require a matching live record or a verified managed shortcut. Pending images retry on the next live sync after fingerprint verification. An individual image rejection does not block other slots. The profile writer checks Steam again during commit. The client can still start after the check. Disk completion does not guarantee a live refresh.

### 2. Detection & Enrichment
1. `LibraryWorkflow.DiscoverAsync` configures enabled detectors and `DiscoveryCache` (bypassed on **Full rescan**).
2. Each detector returns games plus `DetectorStatus` warnings and reconciliation eligibility (`CanReconcile`, or per-root `CompletedRoots`/`IncompleteRoots` for `CustomFolderScanner`).
3. `GameRepository.Reconcile` merges observations inside one transaction. Installed rows are demoted to uninstalled **only** when their source scope completed successfully. Missing or failed detectors never imply uninstall.
4. The UI immediately displays the local library before remote calls start.
5. `LibraryWorkflow.EnrichAsync` runs `MediaService.EnrichAsync` over eligible selected games (with cancellation), using tokenized local VR evidence first, then bounded Steam Store and SteamGridDB lookups, and saves updated rows in one transaction.

### 3. Synchronization & Force Sync
1. Sync requires an explicit non-empty `SelectedProfiles` list in Settings.
2. `LibraryWorkflow.SyncAsync` enriches eligible games, then runs `SteamInjectorService` across only the selected profiles.
   With [Steam ownership](Ownership.md) configured, enrichment also resolves Store IDs for manual VR matches. The injector fetches profile-specific ownership before taking profile locks. Native matches stay out of that profile's artwork map and count as satisfied for mixed-profile synchronization.
3. For each profile, `ShortcutProfile.Sync`:
   - Acquires a named mutex for that profile path.
   - Recovers any `.steamsync.pending` journal left by an interrupted sync.
   - Parses `shortcuts.vdf` strictly; corrupt or unexpectedly missing files abort only that profile.
   - Merges SteamSync-owned fields while preserving user shortcuts, unknown VDF fields, custom tags, icons, `LastPlayTime`, and manual Steam edits.
   - Reversibly hides previously synced uninstalled shortcuts when `IncludeUninstalledGames` is `false` (leaving pre-existing manual hides untouched).
   - Skips writing when serialized bytes are identical.
   - Stages to a temp file, flushes to disk, validates, verifies original bytes, writes `.bak`, atomically replaces `shortcuts.vdf`, and commits `.steamsync.json`.
4. Normal sync refuses VDF changes while the target Steam client runs. **Force Sync** requests shutdown and may kill the matching client after 15 seconds. It keeps Steam closed through shortcut and artwork processing, which can take time on a cold library. The `finally` block attempts to relaunch the client even after cancellation if it was running at entry.
5. `MediaService.SyncArtworkAsync` fetches each missing original **once** into `%AppData%\SteamSync\Cache\Media\`, generates derived uninstalled/installing variants locally, and updates only missing files or unchanged files whose SHA-256 hash matches `media-index.json`. Pre-existing or user-edited files are never overwritten.

## Game Identity & Matching Methodology

The library keeps source identity, display metadata and external IDs separate.

- **Source identity** uses `SourcePlatform` + `SourceId` (launcher product ID, Appx `PFN!AppId` or the top-level game directory under a custom root). `SourceScope` determines which complete scan can prove absence. A same-title replacement folder is held unselected for review when a previous path disappears. Selecting it syncs a separate record. The previous row and Steam shortcut stay intact.
- **Source title:** `SourceTitle` (original title from the source, preserved independently of user edits to `Title`).
- **Official Steam AppID:** `OfficialSteamAppId` (validated Steam Store ID; reused for both VR checks and artwork fallback).
- **SteamGridDB ID:** `SteamGridDbId` (automatic) and `ManualMatchId` (persistent user override; takes precedence).
- **Steam shortcut ID:** `SteamAppId` (deterministic CRC32 Non-Steam ID assigned once and retained across renames and install-state transitions).

### Matching rules
- Prefer `ManualMatchId`, then validated `OfficialSteamAppId` -> `/games/steam/{id}`, then normalized `SourceTitle` preserving edition, number, and year tokens.
- Folder cleanup preserves bracketed years and unknown edition labels. It strips recognized release tags, explicit version markers and build numbers. Use **Full rescan** after upgrading to reread PE titles cached by an older scanner.
- Normalize punctuation, accents, ampersands and installment numbers while retaining edition and release evidence. Try alternate numerals, a standalone trailing VR suffix removed, or a plausible release year removed. A confident match still needs matching year evidence when the source includes one.
- On a tie, use the first matching Grid entry in provider order. If no confident match exists after alternate queries, use the first valid suggestion. Both cases keep `NeedsMatchReview` set and allow artwork sync. An empty result stays flagged without a Grid ID. Detection retries these empty rows, while ordinary sync respects cached empty results. Provisional IDs never become Steam Store IDs.
### Fix Match

1. **Needs match review** sorts the visible library without hiding other games. On load, detection or sync, **Show me** puts flagged games first. **Don't show this again** saves the reminder preference in Settings. Possible custom folder moves still require checking the launch path separately.
2. **Fix Match** searches by source title on opening. It shows source, Grid, Store and shortcut IDs. Executable details stay local. The current ID is preselected and looked up separately if absent from the title results. Without a current ID, the first result is preselected. Selection alone changes nothing on disk.
3. Refine the query by title, `#ID` or SteamGridDB game URL. The [provider search and game lookup](https://github.com/SteamGridDB/node-steamgriddb/blob/master/src/index.ts) use the existing HTTP, authentication and backoff path. Check title, year and edition before confirming.
4. Selecting a candidate cancels the previous preview. After a short delay, the view uses a hash-checked original or requests a portrait thumbnail, falling back to the full image when no thumbnail URL is supplied. The dialog keeps a bounded in-memory preview cache. Closing it cancels pending requests. Previewing never writes to Steam.
5. **Confirm match** saves the selected ID as a manual override and clears review, even for an unchanged suggestion. **Reset to automatic** clears the Grid IDs and preserves pending review until confirmation. Both check row and source identity through `LibraryWorkflow.ChangeMatch`. Edit Game also supports a manual numeric Grid ID.
6. The next sync uses the new ID for just that product's managed assets. Existing manual artwork stays protected. The independently stored official Steam ID, VR selection, title and launch target stay intact. If the official Steam ID is wrong, correct it separately in Edit Game before resetting to automatic.

### Detection diagnostics

- The Windows target now includes build 17763 so [PackageManager.FindPackagesForUserWithPackageTypes](https://learn.microsoft.com/en-us/uwp/api/windows.management.deployment.packagemanager.findpackagesforuserwithpackagetypes) can enumerate current-user main packages without starting PowerShell. Each scan still checks package membership, and unchanged Appx manifests reuse the detection cache.
- EA distinguishes missing registry paths on available fixed disks from access failures, redirected paths and unavailable volumes. The former are logged as notices. The latter block absence-based reconciliation. A readable inventory is still required.
- The scanner counts files and directories separately and reports slow paths and metadata time. Logs can include local paths. Redact identifying details before sharing them.
- Force Sync keeps handles to the verified client processes through shutdown. Only those clients are eligible for a forced exit. Transient error 299 during identification has bounded retries. An unverifiable live process aborts the operation.

## Launcher Capabilities & Install Lifecycle Limits

| Source | Detection Data | Installed | Owned / Uninstalled | Install Action | Installing Progress | Notes & Limits |
|---|---|---:|---:|---|---|---|
| **Epic Games** | `.item` manifests + `catcache.bin` | Yes | Yes | `com.epicgames.launcher://apps/...?action=installer` | Not confirmed locally | Needs sandbox, product and artifact. Falls back to a product page for a known slug. Malformed manifests mark Epic incomplete. |
| **GOG Galaxy** | Registry + `galaxy-2.0.db` SQLite | Yes | Yes | `goggalaxy://openGameView/{id}` | Not confirmed locally | Opens GOG Galaxy game view; user starts install in client |
| **Ubisoft Connect** | Registry + launcher config | Yes | Yes | `uplay://install/{id}` | Not confirmed locally | Installed games launch via `uplay://launch/{id}/0` |
| **EA App** | Registry, manifests, `.mfst`, logs and `.dlf` licenses | Yes | Partial | `origin2://game/launch?offerIds={id}&autoDownload=1` | Yes (from `.mfst` `downloading=1&paused=0&jobid=...`) | Active downloads open `origin2://` without re-triggering install; unknown `.dlf` IDs are logged as unresolved instead of inventing titles |
| **Battle.net** | Agent DB, product configs and license evidence | Yes | Partial | `battlenet://{code}` | Not confirmed locally | Targets the product in the client for a recognized code. Installation may require confirmation. |
| **Rockstar Games** | Registry, XML filenames, local title data and logs | Yes | Partial | No verified per-product install command | Not confirmed locally | Skips missing actions with a warning. A user can supply a command in Edit Game. |
| **Xbox / Windows Store** | Windows PackageManager + `AppxManifest.xml` | Yes | No (installed only) | `ms-windows-store://pdp/?PFN={pfn}` | Not confirmed locally | Selects the qualifying `Application` element matching `GameLaunchHelper`/Xbox protocol; Store link uses a previously seen package family. No account-wide inventory. |
| **Custom Folders** | Recursive directory scan + PE metadata | Yes | N/A | Local executable | N/A | Each configured root is tracked independently (`CompletedRoots` / `IncompleteRoots`) |

Local catalogs, license tables and logs can be stale. Confirm the account, edition, install location and any launcher prompts. Protocol construction has fixture coverage. Live launcher responses still need manual verification. Ubisoft registry IDs and cache IDs can differ, so verify editions when both identifiers are present. No local install command exists for a missing standalone executable.

A click requests installation. Manual and automatic discovery read launcher evidence. Choosing Exit in the tray stops monitoring. A confirmed uninstall restores the saved install action or hides the managed entry when the option is off. An incomplete scan retains prior installs. Steam can require a restart to show changes.

## Database Schema & Migrations

`SteamSyncDbContext` manages `%AppData%\SteamSync\steamsync.db` using `PRAGMA user_version`:

- **Version 0 -> 1 (transactional):** Ensures the `Games` table exists, validates required columns, adds identity/override/state columns (`SourcePlatform`, `SourceId`, `SourceScope`, `SourceTitle`, `InstallExe`, `InstallArguments`, `IsInstalling`, `IsSelected`, `ManualTitle`, `ManualLaunch`, `PlayExeOverride`, `PlayDirOverride`, `PlayArgumentsOverride`, `ManualVR`, `AutoVR`, `ManualMatchId`, `NeedsMatchReview`, `RetryAfterUtc`, `MatchChecked`, `StoreChecked`), creates the unique partial index `IX_Games_Product` on `(SourcePlatform, SourceId) WHERE SourceId <> ''`, and sets `PRAGMA user_version = 1`.
- **Version 1 → 2** adds `ManualInstall` to distinguish a user-supplied install command from automatic launcher actions. The migration clears `MatchChecked` once for previously unresolved rows with no manual or automatic Grid ID. The next eligible enrichment can retry them. Existing mappings and selection history survive.
- **Future versions above 2** fail with `InvalidDataException`.
- **Legacy adoption** uses a unique compatible source and launch target where possible. Ambiguous identities should be inspected before sync. Saved profile mappings can use a different short ID from the database, and artwork follows the actual profile ID.
- **Unchanged rows:** `GameRepository.WriteBatch` uses `WHERE Id = @Id AND (...) IS NOT (...)` with reused prepared commands so unchanged rescans perform zero row updates. Media processing compares its persisted fields before submitting a write batch. The Artwork column is a last-sync summary. Actual completeness is checked against each target folder on sync.

## Artwork Processing & Caching

- **Shared originals:** Stored under `%AppData%\SteamSync\Cache\Media\sgdb-{id}{suffix}.png` and downloaded at most once across all profiles and duplicate-match shortcuts.
- **Derived variants:** Grayscale uninstalled and striped-bottom installing variants are generated locally with `ImageSharp` (max 2 concurrent image jobs, max 16M pixels, single frame) and cached beside originals. Variant keys include a transformation version and the original fingerprint. Fast lossless PNG compression trades disk space for [lower encoding time](PERFORMANCE.md).
- **Ownership index (`media-index.json`):** Stores SHA-256 hashes of every file written by SteamSync to each profile's `grid/` directory. SteamSync updates a file **only** when its current hash matches the recorded hash. Corrupt indexes are quarantined as `.invalid` and existing grid files are conservatively preserved.
- **Negative caching & retries:** Missing assets are deferred for 24 hours; transient failures for 5 minutes. `MediaHttpClient` pools connections with per-provider concurrency (`SteamGridDB: 3`, `Store: 2`, `CDN: 4`), respects `Retry-After` (capped, non-blocking above 5 s), retries transient `429`/`502`/`503`/`504` once, and does not retry `401`/`403` or cancellation.

## VR Detection

1. Manual override (`ManualVR`) always wins.
2. Tokenized local evidence (`VrDetectionUtility.HasLocalEvidence`): flags like `-vr` / `-vrmode` or whole-token markers (`VR`, `Virtual Reality`, `VRChat`) in title, executable name, or parent directory. Substrings inside unrelated words are ignored.
3. Steam Store `appdetails` categories `53` / `54` (VR Supported / VR Only). Network timeouts, HTTP errors, and cancellations remain **unknown** (`AutoVR = null`) with a retry cooldown rather than being cached as permanent negatives.

## Cache Refresh & Troubleshooting

- **Force local manifest re-parse:** Click **Full rescan** in the Games view (ignores `discovery-v1.json`, keeps saved manual overrides and matches).
- **Clear detection cache manually:** Delete `%AppData%\SteamSync\Cache\Detection\discovery-v1.json`.
- **Correct a match** in **Edit Game** by entering the right Grid ID. Clear an existing ID to resume automatic matching. Sync fetches only missing originals and replaces only managed variants. A missing grid file can be restored from cache. Keep `media-index.json` with its images. Removing the index loses ownership evidence, and removing only cached PNGs does not refresh existing Steam artwork.
- **Settings recovery** starts with no selected profiles after invalid JSON. Inspect `settings.json.bak` while SteamSync is closed. Saving new settings quarantines the bad file as `.invalid`. Back up the database before manual recovery. Do not clear the library as a refresh step.
- **Recover an interrupted shortcut sync:** Inspect `shortcuts.vdf.bak` and `shortcuts.vdf.steamsync.pending` in `userdata/<id>/config/`. Close Steam and preserve copies of the VDF, backup and journals before retrying. An unchanged original discards the pending journal. A committed replacement promotes it. Any other contents require manual reconciliation. The backup holds one previous version per profile. No cross-profile rollback occurs.
- **Review warning** The title search returned zero or multiple equally matching candidates; assign the SteamGridDB ID in **Edit Game**.
- **EA license warnings:** Logged when a `.dlf` filename cannot be mapped to a known product ID locally; these entries are intentionally not fabricated into game rows.

## Safe Testing & Repeatable Benchmarks

Run the isolated automated suite (no Steam, launcher, `%AppData%`, or network access):

```powershell
dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release
```

See [measured results and runnable commands](PERFORMANCE.md). For repeatable performance measurements, `tests/SteamSync.Core.Tests/BenchmarkFixture.cs` provides a synthetic `IGameDetector` and `HttpMessageHandler`. Measure cold and warm `LibraryWorkflow` runs against temporary Steam profile roots, database directories, and caches for 100 and 1,000 games across 1 and 2 profiles; record discovery time, DB load time, total time, request counts by provider, downloaded bytes, VDF writes, and errors.

## Adding Support for Another Launcher

1. Create a detector under `src/SteamSync.Core/Detection/` implementing `IGameDetector` and inheriting `DetectorStatus` (so warnings, `CanReconcile`, and `Cache` work automatically).
2. Populate a stable `SourceId`, `SourcePlatform`, `SourceScope`, and `SourceTitle` for every game; do not rely on display titles as keys.
3. Add install/launch protocol construction to `LauncherActions.Configure` using strictly validated product IDs.
4. Add a toggle property to `AppSettings`, wire it in `GameDetectionService.ConfigureDefaults`, `LibraryWorkflow.Enabled`, `SettingsViewModel`, and `SettingsView.axaml`.
5. Add isolated fixture tests covering missing source, corrupt input, duplicate titles, incremental caching, and cancellation.

## Implementation references

- [Microsoft.Data.Sqlite bulk operations](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/bulk-insert) and [SQLite user_version](https://www.sqlite.org/pragma.html#pragma_user_version) informed the transaction, command reuse and migration choices. The existing provider handles this single-table workload.
- [File.Replace](https://learn.microsoft.com/en-us/dotnet/api/system.io.file.replace) supports a previous-file backup. A separate journal associates shortcut bytes with the correct ownership state.
- The [SteamGridDB client](https://github.com/SteamGridDB/node-steamgriddb) illustrates provider lookups by store ID. SteamSync keeps one HTTP path for matching and artwork. A launcher product number alone cannot be treated as an official Steam ID.
- [GameFinder](https://github.com/erri120/GameFinder), [Playnite’s Ubisoft reader](https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/UplayLibrary/UplayLibrary.cs) and [Vortex discovery guidance](https://github.com/Nexus-Mods/Vortex/wiki/MODDINGWIKI-Developers-General-Game-detection) provide useful comparisons for registry and file evidence. SteamSync still needs its own owned-game data and per-source completion checks. No additional launcher framework was introduced.

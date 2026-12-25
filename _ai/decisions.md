# Architectural & Restructuring Decisions

> Records **CONFIRMED** decisions (explicit user approval) and **OBSERVED** architectural choices (seen in code/config without inventing historical reasoning). Do not convert `OBSERVED` choices into fabricated history.

## CONFIRMED — Restructuring / AI Operating Decisions

### DEC-001 — Level A Context Overlay (Zero Moves, Zero Git Ops)
- **Date:** 2026-12-23 | **Status:** `APPROVED` | **Decision maker:** Project owner
- **Decision:** Adapt ICM using additive navigation/context files (`AGENTS.md`, thin agent pointers, `_ai/`, 3 component `CONTEXT.md` files) plus targeted README/docs-index accuracy edits. Keep existing `src/`, `tests/`, `docs/`, and `references/` layout intact. Do not touch Git.
- **Reasoning:** Existing .NET solution layout is already clean; working tree has uncommitted changes and `docs/` overlap with `origin/master`; additive overlay maximizes AI reliability with minimal risk.

### DEC-002 — Single Source of Truth in `AGENTS.md` + Thin Tool Pointers
- **Date:** 2026-12-23 | **Status:** `APPROVED` | **Decision maker:** Project owner
- **Decision:** Maintain all shared AI instructions in root `AGENTS.md`; keep `CLAUDE.md`, `GEMINI.md`, `.github/copilot-instructions.md`, `.cursorrules`, and `.windsurfrules` as minimal redirect pointers only.
- **Consequences:** Instruction updates happen in one file (`AGENTS.md`) with zero rule drift across tools.

### DEC-003 — Component `CONTEXT.md` Granularity (Option A)
- **Date:** 2026-12-23 | **Status:** `APPROVED` | **Decision maker:** Project owner
- **Decision:** Create exactly 3 component context guides: `src/SteamSync.Core/CONTEXT.md`, `src/SteamSync.UI/CONTEXT.md`, and `tests/SteamSync.Core.Tests/CONTEXT.md`. Defer deeper subfolder guides unless cold-start or task tests prove they are needed.

### DEC-004 — Decouple Permanent Context from Temporary Audit Reports
- **Date:** 2026-12-23 | **Status:** `APPROVED` | **Decision maker:** Project owner
- **Decision:** Keep owner-managed audit reports local in the ignored `.local-reports/` directory. Do not edit/move them, and keep durable facts/task IDs inside `_ai/` without hard-linking permanent docs to temporary files.

### DEC-005 — Adapt Van Clief ICM Budgets & Deterministic Script (Skip Pipeline Folders)
- **Date:** 2026-12-23 | **Status:** `APPROVED` | **Decision maker:** Project owner
- **Decision:** Tightened `AGENTS.md`, `_ai/status.md`, `_ai/tasks.md`, L2 workflows (`Inputs`/`Scope`/`Outputs`/`Steps`/`Checkpoint`), and component `CONTEXT.md` files to cut cold-start overhead by ~40%, and added read-only `_ai/scripts/verify-context.ps1` for deterministic link/case/secret/budget checks.
- **Explicitly rejected (not suited to brownfield C#):** `stages/01-.../input|output` conveyor-belt folders (designed for linear content pipelines, not random-access codebases), a duplicate root `CONTEXT.md` beside auto-loaded `AGENTS.md`, and a separate `memory/` folder duplicating `_ai/decisions.md` + `_ai/status.md`.

### DEC-006 — Local task continuity
- **2026-12-23 · APPROVED by owner.** Keep one ignored, client-independent [working snapshot](workflows/session.md#snapshot) separate from durable ICM records. Primary checkpoint maintenance alone is allowed in read-only reviews unless all writes are forbidden. Secondary workers inherit scope and cannot approve or coordinate work.

### DEC-007 — Stage 2 runtime and package baseline
- **2026-12-23 · APPROVED by owner.** Move Core, UI and tests to .NET 10 LTS while retaining the Windows target. Remove unused DataGrid and its theme. The UI and tests require Microsoft.NETCore.App 10.0.16 or a later 10.0 patch for [the JSON fix](https://github.com/advisories/GHSA-jhxf-6qff-p2jg). Set the floor on that framework only to avoid overriding the Windows SDK reference. Keep the existing build target unchanged.

### DEC-008 — Antigravity delegation
- **Owner direction.** Use [Antigravity](workflows/session.md#antigravity) selectively for net token savings or meaningful independent review. The primary verifies results and remains accountable.

### DEC-009 — Provisional Grid matches
- **2026-12-24 · Owner approved.** Use the first matching suggestion for uncertain artwork, retaining `NeedsMatchReview` until confirmation. Keep manual and Store identities separate. The optional `ShowMatchReviewPrompt` setting defaults to true. See [Fix Match](../docs/01-BIG-PICTURE.md#fix-match).

### DEC-010 — Cross-launcher duplicate detection & prioritisation
- **2026-12-24 · Owner approved.** Persist `PrioritiseLaunchers` (default `true`) and `LauncherPriority` (default: `GOG`, `Ubisoft`, `EA`, `BattleNet`, `Rockstar`, `Epic`, `Xbox`) in `settings.json` with additive normalization in `SettingsStore.Validate`. Group duplicates purely by conservative normalized title (`GamePrioritizer.GetDuplicateKey`, preserving sequels/remakes/years/editions; empty titles ungrouped; `Custom`/unlisted ranked below configured launchers). Keep all rows visible, preserve manual selections, apply priority rules to newly discovered games and `Select All` (plus deduplicating active multi-selected groups when toggling prioritisation ON).

### DEC-011 — Managed shortcut removal on Sync
- **2026-12-24 · Owner approved.** Supersedes the earlier omit-never-deletes rule: on Sync, delete uniquely-owned SteamSync-managed shortcuts (`SteamSync` tag + unique `.steamsync.json` `Source`) from `shortcuts.vdf` when unchecked or removed from the library, and clear their `.steamsync.json` record so re-checking re-adds cleanly. Never delete user-created shortcuts, unrecorded/ambiguous orphans, or shortcuts whose launcher or Custom scan directory is disabled in Settings (`Entry.Scope`). Keep reversible hiding for checked uninstalled games when `IncludeUninstalledGames` is `false`.

### DEC-012 - Profile ownership and unattended sync

- CONFIRMED #18 uses [Valve ownership](../docs/Ownership.md) plus a matching AppID and source title. Preserve global selections and hide only proven managed shortcuts. The Steam Web API key comes from the process environment.
- CONFIRMED #17 uses opt-in periodic discovery, normal sync and completed-source removal guards. DEC-014 extends the original artwork-only behavior while Steam runs. Recheck for exit after deferral. No automatic Steam termination. Owner requested an optional [Griddle-style refresh](../README.md#experimental-artwork-refresh) with normal file fallback. Games and Settings share a live artwork switch. Owner approved tracking the created marker by Windows file identity and removing it only on explicit switch-off if still empty, with no other links. Keep the process flag as a default for unset preferences. Save the automatic sync switch immediately. #19 uses the existing key store and optional dismissal flag. Owner approved these additive settings.
- CONFIRMED #16 uses source-specific variant keys and faster lossless compression under existing concurrency limits. See [measurements](../docs/PERFORMANCE.md).

### DEC-013 - Windows sign-in and tray lifetime

Per-user Run registration uses a quoted executable path and `--tray`. HKCU Software\SteamSync records the initial choice independently of the settings file. Only an exact matching startup command may be removed. Closing hides the window. Exit drains the existing automation and save queues. Notification-based discovery is a session preview pending gaming measurements. DEC-012 governs unattended writes.

### DEC-014 - Live shortcut additions, install replacements and custom folder removals

CONFIRMED owner requested detection-time additions without a separate sync, complete managed shortcut removal on custom folder disappearance and recreation on return, targeted auto-watching for checked uninstalled/installing games (no `settings.json` change), and live shortcut replacement (CDP remove + re-add) when a greyed-out shortcut finishes installing while Steam runs. Reuse the debugger opt-in and explicit profile selection. [Live shortcuts](../src/SteamSync.Core/Steam/ShortcutProfile.Live.cs) only target the signed-in profile. Preserve Steam’s returned ID separately from the library ID, record add/remove intents separately from the committed journal (`.steamsync.live`, reading legacy JSON array format, optional `Supplied` default entry to preserve `CustomPlay` across closed merge), defer uncertain replies, and verify the saved shortcut before normal ownership and tag reconciliation. Live replace only targets uniquely-owned `SteamSync`-managed shortcuts tagged `Uninstalled`/`Installing` (not `Installed`), matching `owner.Title`, not manually hidden, and with no replacement conflict/launch gap; `SyncLiveArtworkAsync` writes and live-repaints color artwork afterward. Live and closed/Force merges remove only uniquely-owned managed shortcuts for disappeared `Custom` games from enabled/completed sources (even on zero-detected scans). Confirmed live removals exclude stale VDF rows and allow reused IDs during recreation. Disconnected roots and other non-custom shortcut edits remain protected/deferred.

### DEC-015 - Sort uninstalled Steam shortcuts last

- **2026-12-25 · APPROVED by owner.** Add `AppSettings.SortUninstalledLast` (default `true`, toggleable in Settings → `Steam Library`, Steam only). Use `sortas` (`"zzzzzzzzz " + displayTitle`) in `shortcuts.vdf` without changing `AppName`, plus guarded `SteamClient.Apps.SetShortcutSortAs` during live syncs/adds. Parse `sortas` as a string (preserving original key casing, omitted when unset) and track `Entry.SortAs` in `.steamsync.json` so manual user sort titles are never overwritten or cleared. Steam client persistence of `sortas`/`SetShortcutSortAs` remains `NOT_VERIFIED` pending live testing.

### DEC-016 - GitHub Releases auto-updater

- **2026-12-25 · APPROVED by owner.** Target public `baucicmario/SteamSync` GitHub Releases (no auth token, zero new NuGet packages) built by `.github/workflows/release.yml` on `v*` tags attaching `SteamSync-Setup.exe` + `SHA256SUMS.txt`. Keep version at `1.0.0` until bumped. Add `AppSettings.AutoCheckUpdates` (default `true`, saved immediately in Settings → `Updates`). Check on non-blocking startup (5 s delay), every 24h while running/in tray, and manually. Enforce HTTPS + GitHub host allowlisting across redirects, verify SHA-256 + `MZ` PE header before launching, surface an in-app banner (with release summary/link) plus a tray menu item (no native Windows toasts), guard against restarting while a sync is busy, and invoke `SteamSync-Setup.exe /SILENT /NORESTART /CLOSEAPPLICATIONS /LAUNCHAFTERUPDATE=1` followed by clean shutdown (`vm.ShutdownAsync()`). `installer/SteamSync.iss` relaunches only when `LAUNCHAFTERUPDATE=1` on silent runs.

## OBSERVED — Existing Product Architecture Choices

- **Stage 1 concurrency:** [GameRepository](../src/SteamSync.Core/Data/GameRepository.cs) compares detached row snapshots across connections. Save edits against the loaded object and reload after conflicts. [ShortcutProfile](../src/SteamSync.Core/Steam/ShortcutProfile.cs) keeps ownership and recovery state per profile. A conflicting replacement requires review before further writes.

*(Original historical reasoning is `UNKNOWN` unless explicitly recorded in docs; evidence points to current code.)*

- **Two-project split (`SteamSync.Core` + `SteamSync.UI`) + isolated `SteamSync.Core.Tests`:** Native C# library + Avalonia 12.1.1 MVVM UI without a DI container or MediatR. *Evidence:* `SteamSync.sln`, `src/SteamSync.Core/LibraryWorkflow.cs`, `src/SteamSync.UI/ViewModels/MainViewModel.cs`.
- **Native C# storefront detectors (not Playnite SDK shim):** Replaced the historical Playnite-shim idea described in `project description.txt`. *Evidence:* `src/SteamSync.Core/Detection/*.cs`, `project description.txt:1`.
- **Explicit `SelectedProfiles` & reversible shortcut hiding:** Sync requires non-empty `SelectedProfiles`; `IncludeUninstalledGames` defaults to `false`; disabling it hides managed uninstalled shortcuts rather than deleting them. *Evidence:* `src/SteamSync.Core/Models/AppSettings.cs`, `src/SteamSync.Core/Steam/ShortcutProfile.cs`, `docs/01-BIG-PICTURE.md`.
- **Separate source identity vs. display metadata & overrides:** `SourcePlatform` + `SourceId` + `SourceScope` + `SourceTitle` remain decoupled from `Title`, `ManualMatchId`, `OfficialSteamAppId`, `ManualVR`, and `SteamAppId`. *Evidence:* `src/SteamSync.Core/Data/SteamSyncDbContext.cs`, `src/SteamSync.Core/Models/DetectedGame.cs`, `docs/01-BIG-PICTURE.md`.
- **SQLite `PRAGMA user_version = 2`:** Transactional migrations; future schema versions above 2 fail closed. *Evidence:* `src/SteamSync.Core/Data/SteamSyncDbContext.cs`, `docs/01-BIG-PICTURE.md`.
- **Shared media originals & SHA-256 ownership index:** `MediaService` + `ArtworkIndex` (`media-index.json`) download originals once across profiles and avoid overwriting user-edited or pre-existing Steam artwork. *Evidence:* `src/SteamSync.Core/Artwork/`, `docs/01-BIG-PICTURE.md`.
- **In-process Windows Xbox package enumeration:** Targets `net10.0-windows10.0.17763.0` to use `PackageManager` instead of PowerShell. *Evidence:* `*.csproj`, `src/SteamSync.Core/Detection/XboxDetector.cs`, `docs/01-BIG-PICTURE.md`.
- **Deferred legacy Roslyn executable generators:** Six `*ExecutableGenerator.cs` files remain in `src/SteamSync.Core/Steam/` outside the sync path pending `OQ-001`. *Evidence:* search across `src/` shows no references outside themselves and `*ExecutableGeneratorTests.cs`.

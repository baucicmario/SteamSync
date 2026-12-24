# Project Status

- **Updated:** 2026-12-24 | **Product work:** Stages 1–3 and match review implemented. Stages 4–6 require approval.
- **Session continuity:** [Recovery and handoff](workflows/session.md#recovery) uses a local checkpoint. [Root defaults](../AGENTS.md) govern concise replies and execution.

## Verified State

- **Epic eglv2 support:** [EpicGamesDetector](../src/SteamSync.Core/Detection/EpicGamesDetector.cs) now reads `installations.jsonl` + `cache/prod/catalog-cache.json` (via `HKCU\Software\Epic Games\EpicGamesLauncher\AppDataPath` or `%LOCALAPPDATA%\com.epicgames.eglv2`) alongside legacy `ProgramData` manifests and `catcache.bin`, adds per-user launcher lookup in `GetEpicLauncherPath()`, and fails closed when no inventory exists or lines/paths are invalid. Release build and 190 isolated tests **PASS**. Live eglv2 installs, `installations.jsonl` uninstall/update rows, and `library-cache.json` ownership filtering remain **NOT_VERIFIED**.
- **Match review** ([DEC-009](decisions.md#dec-009--provisional-grid-matches)): Review sort header and `⚠` marker moved to column 3 before `Installed` (`GameListView.axaml`, `RuntimeTests.cs`). Release build and isolated tests **PASS** (190 total including Epic tests). Interactive UI, wrapping/DPI and live SteamGridDB **NOT_VERIFIED**. Run detection to revisit previously unmatched games.
- **ICM overlay:** `AGENTS.md` + 5 thin agent pointers + `_ai/` (state, tasks, decisions, open questions, rules, 3 lean L2 contracts, `verify-context.ps1`) + 3 component `CONTEXT.md` guides + rewritten `README.md` / subdirectory READMEs / `docs/INDEX.md`.
- **Stage 3 verification:** .NET 10 Release build **PASS**, 179 isolated tests **PASS**. Interactive launch, live providers and Steam checks **NOT_VERIFIED**. Stage 2 direct and transitive NuGet audit **PASS** across all projects (12 prior advisories).
- **Artwork:** Old automatic grids stay in place. Repair or manual correction may download a fresh original because legacy cache entries lack provider identity. A concurrent edit detected after replacement remains in a sibling `.displaced` file for manual review. Unrecorded outputs are protected as user-owned.
- **Runtime:** Microsoft .NET 10.0.16 x64 installed and detected. Installer returned 3010 (restart requested). Both application and test runtime configurations require 10.0.16.
- **Warm synthetic workflow:** 100 and 1,000 games × one and two profiles **PASS**. Zero network calls, downloads, variants, cache/grid/VDF writes or media rows saved.
- **Stage 1 owner report** ([manual checks](../docs/MANUAL-TESTS.md)): **PASS** 1–3 and 8–10, no failures reported. **NOT_VERIFIED** 4–7, including warm sync. Warm detection counters reported as zero. Build, scaling and launcher details unspecified.
- **VDF recovery:** Windows replacement allows an external edit in the final gap. An unexpected displaced version remains in `shortcuts.vdf.steamsync.displaced` alongside the pending journal. Sync stops for that profile pending manual review of both versions. Live conflict recovery **NOT_VERIFIED**.
- **ICM verification:** Run `powershell -File _ai/scripts/verify-context.ps1` after doc edits.
- **Cold-start subagent test:** `PASS` (`0 CRITICAL`, `0 MAJOR`; `MINOR` items resolved).

## Pre-Existing Issues (Not Caused by ICM Overlay)

- Stale `publish/` & `SteamSync-v1.0.0-win-x64.zip` (`2026-08-20`).
- Unused `AppSettings.GetUninstalledImagesCacheDirectory()` (`Cache\UninstalledImages`).
- Release warnings remain in deferred `EpicExecutableGenerator.cs:77` (`CS8604`) and `RockstarDetector.cs:351` (`CA2024` flagged under .NET 10). See [tasks.md](tasks.md) for subsequent stages.

## Blockers & Pending Decisions

- **Code changes blocked on approval:** Stages 4–6 in [tasks.md](tasks.md).
- **Decisions (`PENDING`):** `OQ-001`, `OQ-004`, `OQ-008` | **Unknown / unverified:** `OQ-006`, `OQ-007`, `OQ-009` → see [open-questions.md](open-questions.md).

## Ephemeral Note

Temporary reports are owner-managed and ignored under `.local-reports/`. Do not edit, move, or link to them.

## Next Product Gate

Stage 4 launcher detection awaits explicit approval. See [task routing](workflows/CONTEXT.md). The one-time Git authorization ended after the local Stage 2 commit `4e72634`. Further Git commands require fresh approval.

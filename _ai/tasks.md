# Active Task & Remediation Register

> Concise durable index from the `2026-12-23` post-refactor review (`OBSERVED` — re-verify exact lines in code before editing). Independent of local audit files.  
> **Statuses:** `NOT_STARTED` | `READY` | `IN_PROGRESS` | `BLOCKED` | `AWAITING_APPROVAL` | `COMPLETE` | `CANCELLED`

**Contract for Stages 1–5:** [workflows/bug-fix.md](workflows/bug-fix.md). Do not start any stage without explicit owner approval.

## Background operation

- #20–21 COMPLETE in code. Windows sign-in and interactive tray checks NOT_VERIFIED.
- #22 IN_PROGRESS. Session-only local detection preview. Keep default off pending comparative frame times, 1% lows, CPU and disk checks during gameplay and installation bursts. Retain periodic fallback.

## Live artwork follow-up (COMPLETE)

- Absolute Drift on GOG exposed stale source reservations in live artwork lookup. [AutomationTests](../tests/SteamSync.Core.Tests/AutomationTests.cs) verifies the surviving ID receives installed art and two present IDs remain protected.

## Stage 1 — Data Integrity & Ownership (`COMPLETE` | High)
- **Scope:** Approved 1A/1B, Core Steam, Data, `LibraryWorkflow.cs`, isolated tests and ICM.
- **Gate:** Release build and isolated suite passed. See [status](status.md) for limitations.

| ID | Outcome |
|---|---|
| `V2-DATA-001` | Recheck path, verify displaced bytes before backup rotation and retain conflicts for review. |
| `V2-DATA-002` | Require legacy target evidence even on exact IDs and unique journal ownership for orphan hides. |
| `V2-DATA-003` | Clear known pre-commit failures only. Recover interrupted backup rotation and journal promotion. |
| `V2-DATA-004` | Restrict media writes to owned fields. Reject stale detached edits and media batches. Reload before retry. |
| `V2-DATA-005` | Require product evidence for uninstalled legacy matches. |
| `V2-DATA-006` | Check completed custom roots, deduplicate product observations and reject shortcut ID collisions. |
| `V2-DATA-007` | Preserve nonblank legacy titles and first Steam rename. Tolerate missing values and malformed dates. Brief contention passed with existing provider defaults. |
| `V2-DATA-008` | Reserve deleted IDs, require valid actions before unhiding, track generated VR tags and advance LastSynced only for changed shortcuts synced to all selected profiles. |
| `V2-DATA-009` | Guard Steam/settings cleanup, validate roots and reject stale settings revisions. Artwork cleanup stays with Stage 3. |

## Stage 2 — Security, Runtime & Logger (`COMPLETE` | High)
- **Scope:** Approved runtime and dependency changes ([DEC-007](decisions.md)), Core logging and Steam process handling, UI integration and tests. No build target edits.
- **Gate:** Clean NuGet audit, Release build and isolated UI startup passed. Interactive verification remains with the owner.

| ID | Outcome |
|---|---|
| `V2-SEC-002` | .NET 10.0.16 minimum, framework JSON, ImageSharp 4.1.4, YamlDotNet 18.1.2, Microsoft.Data.Sqlite 10.0.16 and transitive SQLitePCLRaw 2.1.14. |
| `V2-UI-001` | Removed unused DataGrid dependency and Fluent style include. App theme, window and views initialize without desktop lifetime. |
| `V2-UI-002` | One ordered UI dispatch path for add/clear. Opt-in file logging batches writes off the caller thread and drains on shutdown. A full 5,000-line queue counts skipped disk lines. |
| `V2-BUG-001` | Verify executable paths via Windows file handles, refuse uncertain writes and report shutdown failures ahead of restart diagnostics. |

## Stage 3 — Artwork, Fallback & Matching (`COMPLETE` | High)
- **Scope:** Core artwork, VR detection, affected persistence and edit paths, isolated tests.
- **Gate:** Release build, isolated suite and warm 100/1,000 game checks **PASS**. See [status](status.md) for results and limitations.

| ID | Outcome |
|---|---|
| `V2-ART-001` | Case-insensitive ownership survives reload. Ambiguous case collisions invalidate the index conservatively. |
| `V2-ART-002` | Require complete artwork across available, synchronized profiles. Failed batches and missing IDs clear stale success. |
| `V2-ART-003` | Separate Steam fallback and Grid cache identities. Manual matches and previews use only verified Grid sources. |
| `V2-ART-004` | Resolve Store identity independently of VR for automatic matching. Store-only row timer, process-local cooldowns per host and Grid key, terminal unavailable AppIDs. |
| `V2-ART-005` | Check displaced fingerprints, lock preview reads, persist stale cache cleanup, deduplicate grid paths and validate sole candidates. |
| `V2-ART-006` | Normalize accents, ampersands and installment numbers while preserving ties and future title years. Recompute VR evidence, accept Grid URLs and clear manual misses on save. |

## Stage 4 — Launcher Detection (`AWAITING_APPROVAL` | Medium–High)
- **Scope:** `src/SteamSync.Core/Detection/`, `tests/SteamSync.Core.Tests/` | **Gate:** Isolated detector fixtures + live scan log check.
| ID | Summary |
|---|---|
| `V2-DET-001` | `UbisoftDetector` dual-key `gamesMap` aliasing & skipped installed-only cache metadata |
| `V2-DET-002` | `BattleNetDetector` cache-fragment substring false positives & dropped multi-product entries |
| `V2-DET-003` | Unresolved EA `.dlf` licenses & stale non-EA registry paths poison `CanReconcile` |
| `V2-DET-004` | `IncludeUninstalledGames=false` drops confirmed EA `IsInstalling=true` state |
| `V2-DET-005` | `CustomFolderScanner` raw substring blacklist, whole-root abort on unreadable subfolder, empty title fallback |
| `V2-DET-006` | Launcher-specific reliability gaps (Rockstar, EA, Epic, GOG, Xbox, `LauncherActions`) |

## Stage 5 — UI, Fix Match & Cleanup (`AWAITING_APPROVAL` | Medium)
- **Deps:** `OQ-001` (`V2-ARCH-001`), `OQ-004` (`V2-SEC-001`) | **Scope:** `src/SteamSync.UI/`, approved `src/SteamSync.Core/` items, `tests/SteamSync.Core.Tests/`
| ID | Summary |
|---|---|
| `V2-UI-003` | `EditGameViewModel` mutates `OriginalGame` before commit, mismatches `PlatformPresets`, stale `IsVR` |
| `V2-UI-004` | `FixMatchViewModel` startup/cancellation races & unguarded `MainWindow.OnClosing` |
| `V2-UI-005` | Avalonia UI/MVVM correctness & usability defects |
| `V2-ARCH-001` | *(Req. `OQ-001`)* Unused Roslyn `*ExecutableGenerator.cs` (`CS8604` at `EpicExecutableGenerator.cs:77`) |
| `V2-ARCH-002` | Core/UI coupling, static OS/AppData deps, dead code, unused `SixLabors.ImageSharp.Drawing` |
| `V2-SEC-001` | *(Req. `OQ-004`)* Plaintext `SteamGridDbApiKey` in `%AppData%\SteamSync\settings.json` |
| `V2-PERF-001` | Remaining hot-path performance inefficiencies |

## Stage 6 — Tests, Docs & Live Verification (`NOT_STARTED` | Medium)
- **Items:** `V2-TEST-001` (detector/race/UI test gaps), `V2-DOC-001` (doc caveats), and manual disposable-profile checklist (startup/Settings, cold/warm detection, Sync refusal & Force Sync relaunch/cancel, manual rename/artwork preservation, `IncludeUninstalledGames`, Fix Match, launcher install prompts, legacy shortcut inspection).

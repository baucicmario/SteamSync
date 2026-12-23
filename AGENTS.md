# AGENTS.md — SteamSync AI Navigation & Rules

> **Single source of truth.** Tool pointers (`CLAUDE.md`, `GEMINI.md`, `.github/copilot-instructions.md`, `.cursorrules`, `.windsurfrules`) redirect here. Do not duplicate rules elsewhere.

**SteamSync** is a Windows desktop app (`net9.0-windows10.0.17763.0`, Avalonia `12.1.1`, SQLite v2) discovering games across 7 launchers (Epic, GOG, Ubisoft, EA, Battle.net, Rockstar, Xbox) + custom folders, fetching Steam Store/SteamGridDB metadata, and syncing Non-Steam shortcuts into **explicitly selected** Steam profiles.

Solution: `SteamSync.sln` → `src/SteamSync.Core` (engine), `src/SteamSync.UI` (Avalonia MVVM), `tests/SteamSync.Core.Tests` (isolated xUnit).

## Hard Rules

1. Preserve behavior & user data — no unrelated edits.
2. **No Git commands** (mutating or read-only) unless explicitly asked.
3. **No live runtime access** — never read/modify/delete `%AppData%\SteamSync\`, real `shortcuts.vdf`, real `grid/`, or running Steam/launcher processes.
4. **No secrets** — never copy `SteamGridDbApiKey`, `settings.json`, or `.bak` contents.
5. Respect protected/excluded paths below.
6. Label facts honestly (`CONFIRMED`/`OBSERVED`/`INFERRED`/`CONFLICTING`/`OUTDATED`/`UNKNOWN`); never invent history or test results.
7. Validate before finishing and report `PASS`/`FAIL`/`NOT_VERIFIED`.
8. Update `_ai/status.md` (and `_ai/tasks.md` / `decisions.md` / `open-questions.md` when affected) after substantial work.

## Routing Map (Load Selectively)

| Need | Read |
|---|---|
| Current state, baseline, next action | `_ai/status.md` |
| Active Stage 1–6 tasks & `V2-*` IDs | `_ai/tasks.md` |
| Pending owner decisions | `_ai/open-questions.md` |
| Architectural decisions | `_ai/decisions.md` |
| Detailed safety/evidence/authority rules | `_ai/rules/working-principles.md` |
| Task execution contracts | `_ai/workflows/CONTEXT.md` |
| Core / UI / Tests local guides | `src/SteamSync.Core/CONTEXT.md`, `src/SteamSync.UI/CONTEXT.md`, `tests/SteamSync.Core.Tests/CONTEXT.md` |
| Deep architecture / launcher limits / perf | `docs/00-README.md`, `docs/01-BIG-PICTURE.md` (target section only), `docs/PERFORMANCE.md` |

**Load order:** `AGENTS.md` → `_ai/status.md` → workflow contract → component `CONTEXT.md` → target source/test files only.

## Protected & Excluded Paths

- **Protected (never move/rename/delete):** `SteamSync.sln`, `Directory.Build.targets`, `.gitignore`, `.gitmodules`, `*.csproj`, `src/SteamSync.Core/Assets/**`, `src/SteamSync.UI/Assets/**`, `src/SteamSync.UI/app.manifest`, `src/SteamSync.UI/Models/` (empty, referenced in `.csproj`), `docs/`, `references/BoilR/`.
- **Excluded from default search/edits:** `references/BoilR/` (318-file Rust submodule), `publish/` & `SteamSync-v1.0.0-win-x64.zip` (stale `2026-08-20`), `bin/`, `obj/`, `.git/`, `project description.txt` (historical Playnite-shim proposal), and local audit files in `.local-reports/` (`CODEBASE_AUDIT.md`, `CODEBASE_REVIEW_V2.md`).

## Commands (Windows PowerShell)

```powershell
dotnet build SteamSync.sln -c Release
dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --nologo  # after Release build
powershell -File _ai/scripts/verify-context.ps1                      # read-only ICM link/secret/budget check
dotnet run --project src/SteamSync.UI/SteamSync.UI.csproj -c Release  # manual only
```

## Approval Gates

**Always ask before:** starting any `V2-*` stage, moving/deleting files, changing `TargetFramework`, changing NuGet packages, deleting deferred `*ExecutableGenerator.cs`, touching live Steam/launcher files, changing `settings.json` format/security, changing DB schema version, or running Git.

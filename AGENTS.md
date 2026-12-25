# AGENTS.md — SteamSync AI Navigation & Rules

> **Single source of truth.** Tool pointers (`CLAUDE.md`, `GEMINI.md`, `.github/copilot-instructions.md`, `.cursorrules`, `.windsurfrules`) redirect here. Do not duplicate rules elsewhere.

## Every session

- **Read this file, then check `_ai/checkpoint.md` immediately.** On “continue” or handoff, match task and actual authorization, verify partial changes against the workspace and resume the last confirmed state. Preserve unrelated work and unfinished checkpoints.
- **Primary only:** For non-trivial tasks follow [session workflow](_ai/workflows/session.md#recovery). Create or refresh the local snapshot once scope is clear, at meaningful milestones and before interruptions. This administrative exception applies even to reviews unless all writes are forbidden. Secondary workers stay within assignment, never update checkpoints or delegate.
- **Use [Antigravity](_ai/workflows/session.md#antigravity) selectively.** Look early for independent work that saves primary context after briefing and verification, or materially improves review quality. Work in parallel and verify returns. No delegation quota or routine skip reports.
- **Execute authorized work through verification and completion.** Never stop at a plan or ask twice. Keep reviews read-only. Ask only the minimum needed for unresolved consequential choices, ambiguity, missing authority, destructive actions or genuine blockers. Continue independent work. All approval gates still apply.
- **Default limits:** Simple answers 1–3 sentences. Implementation completion ≤100 words, technical replies ≤150, reviews/investigations ≤200. Progress only when useful, one short sentence. Exceed only on request, for inherently longer deliverables or essential correctness, safety or material decisions. Never reduce investigation or verification to fit.
- Assume project familiarity. Report changes, exceptions, decisions and relevant checks. No request/history recaps, architecture summaries, repeated findings, step narration, tutorials, introductions, repeated sections, file inventories, large snippets, raw logs, agent dumps, internal reasoning or unsolicited follow-ups. Write requested substantial documentation directly to authorized files.

**SteamSync** is a Windows desktop app (`net10.0-windows10.0.17763.0`, Avalonia `12.1.1`, SQLite v2) discovering games across 7 launchers (Epic, GOG, Ubisoft, EA, Battle.net, Rockstar, Xbox) + custom folders, fetching Steam Store/SteamGridDB metadata, and syncing Non-Steam shortcuts into **explicitly selected** Steam profiles.

Solution: `SteamSync.sln` → `src/SteamSync.Core` (engine), `src/SteamSync.UI` (Avalonia MVVM), `tests/SteamSync.Core.Tests` (isolated xUnit).

## Hard Rules

1. Preserve behavior & user data — no unrelated edits.
2. **No Git commands** (mutating or read-only) unless explicitly asked.
3. **No live runtime access** — never read/modify/delete `%AppData%\SteamSync\`, real `shortcuts.vdf`, real `grid/`, or running Steam/launcher processes.
4. **No secrets** — never copy `SteamGridDbApiKey`, `settings.json`, or `.bak` contents.
5. Respect protected/excluded paths below.
6. Label facts honestly (`CONFIRMED`/`OBSERVED`/`INFERRED`/`CONFLICTING`/`OUTDATED`/`UNKNOWN`); never invent history or test results.
7. Validate before finishing and report `PASS`/`FAIL`/`NOT_VERIFIED`.
8. After substantial implementation update `_ai/status.md` and affected tasks, decisions or open questions within scope. Verify before marking the checkpoint complete.

## Routing Map (Load Selectively)

| Need | Read |
|---|---|
| Recovery, response formats, Antigravity | [Session workflow](_ai/workflows/session.md) (relevant section only) |
| Current state, baseline, next action | `_ai/status.md` |
| Active Stage 1–6 tasks & `V2-*` IDs | `_ai/tasks.md` |
| Pending owner decisions | `_ai/open-questions.md` |
| Architectural decisions | `_ai/decisions.md` |
| Detailed safety/evidence/authority rules | `_ai/rules/working-principles.md` |
| Task execution contracts | `_ai/workflows/CONTEXT.md` |
| Core / UI / Tests local guides | `src/SteamSync.Core/CONTEXT.md`, `src/SteamSync.UI/CONTEXT.md`, `tests/SteamSync.Core.Tests/CONTEXT.md` |
| Deep architecture / launcher limits / perf | `docs/00-README.md`, `docs/01-BIG-PICTURE.md` (target section only), `docs/PERFORMANCE.md` |

**After startup:** `_ai/status.md` → applicable workflow contract → relevant component `CONTEXT.md` → targeted files/callers. Use IDs, focused searches, filtered output and deterministic tools first. Skip generated files, unrelated logs and full reports. Reuse unchanged evidence unless missing, stale or contradictory. Report only review deltas.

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

## Git Push & Releases (When Authorized)

Only run after explicit owner authorization (Hard Rule #2):
1. Check `git status --short` and stage **explicit paths only** (no blind `git add -A`; never stage secrets, `.local-reports/`, `_ai/checkpoint.md`, or unrelated edits).
2. Commit and push `master` **first by itself**: `git push origin master`. Commits to `master` do **not** trigger a release; only `v*` tags trigger [.github/workflows/release.yml](.github/workflows/release.yml).
3. If publishing a release, check `git tag --list` and `git ls-remote --tags origin` first (never overwrite or force-move a published tag such as `v1.0.0`). Create and push an annotated `vMAJOR.MINOR.PATCH` tag in a **separate command after** `master` (`git tag -a vX.Y.Z -m "SteamSync vX.Y.Z"`, then `git push origin vX.Y.Z`); combining branch and tag pushes can make GitHub skip the tag trigger when `release.yml` changes.
4. Check the Actions run and Release (`https://github.com/baucicmario/SteamSync/actions` and `/releases`, or the public GitHub REST API—do not assume `gh` is installed) and report the actual status honestly (`PASS`/`FAIL`/`NOT_VERIFIED`).

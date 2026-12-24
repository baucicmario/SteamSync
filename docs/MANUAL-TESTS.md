# SteamSync manual checks after Stage 1

Start with **1–3**. If you have a disposable Steam profile, **4–7** give the most useful evidence. The remaining checks are optional. Mark each result **PASS**, **FAIL** or **NOT_VERIFIED**. These are expected results, not completed tests.

## Before you start

- Use an isolated Windows test account or VM with its own SteamSync data. For any sync, use a **disposable Steam profile** and a test Steam installation with no valuable shortcuts or artwork. A separate Windows account alone may share Steam's installation. If you cannot isolate Steam, stop after check 3.
- Save work and close games. Never select your everyday profile. Leave **Clear permanently** alone. Do not edit Steam files, delete journals, simulate corruption or interrupt a write by killing either app.
- In PowerShell, from the project root, run the current Release build. Skip the old packaged executable.

```powershell
dotnet run --project src/SteamSync.UI/SteamSync.UI.csproj -c Release --no-build
```

If the Release build is missing, run `dotnet build SteamSync.sln -c Release` first. Use the same command above for each restart.

**Stop on unexpected changes.** If the wrong profile changes, a shortcut disappears, or SteamSync reports a backup, pending journal or displaced-file conflict, stop syncing. Leave the files untouched. Record the check number and redacted message.

## Without syncing

- [ ] **1 · Startup and settings.** Open **Settings**. Leave every Steam profile unchecked. Enable one available launcher or add a test folder containing an installed game. Click **Save Settings**, restart SteamSync and reopen Settings. **Expect** the same source choices and no automatically selected profile. Check that controls are readable and clickable at your usual display scaling.
- [ ] **2 · Detection and saved edits.** Leave **Show owned but uninstalled games** off. Click **Detect Games**. Pick a recognizable installed game A. Note its AppID. Use **Edit** to append `[test]` to its title and click **Save Changes**. Deselect A, restart SteamSync and run **Full rescan**. **Expect** one A with the edited title, same AppID and unchecked selection. Reselect A.
- [ ] **3 · Warm detection.** With sources and selection unchanged, run **Detect Games** twice. Open **Logs** and note the second enrichment summary. **Expect** stable game counts and responsive controls. With valid caches and no pending retries, expect zero Store requests, Grid API requests, downloads and saved rows. Record exceptions without clearing caches.

## With a disposable Steam profile only

Use Steam's normal **Exit** command and wait for it to close before each ordinary sync, except for the deliberate refusal check below. Reopen Steam to inspect results.

- [ ] **4 · Profile selection.** With no profile selected, click **Sync to Steam**. **Expect** a prompt to choose a profile and no changes. In Steam, create an unrelated Non-Steam shortcut named `Keep me` for a trusted test app. In SteamSync select only the disposable profile under **Settings → Steam profiles**, save and restart. Confirm only that profile remains checked.
- [ ] **5 · Running Steam and first write.** Open Steam. In SteamSync clear any filters, click **Deselect All**, then select only A. Confirm A has never been synced to this profile. Click **Sync to Steam**. **Expect** refusal because a write is needed. Steam stays open. Exit Steam, retry and reopen it. **Expect** exactly one A, an unchanged `Keep me` and no additions to any unselected test profile.
- [ ] **6 · Preserve Steam edits.** In Steam rename A to `My Steam name`, add a favorite or category and set custom artwork if available. Exit Steam. In SteamSync change only A's VR checkbox, then sync. Reopen Steam. **Expect** the Steam name, category, artwork and `Keep me` to survive. A should still appear only once. Restore the VR checkbox and sync again with Steam closed.
- [ ] **7 · Repeat unchanged.** Keep Steam closed. Repeat **Sync to Steam** without changing anything. **Expect** zero added, updated and VDF writes. With valid caches and no pending retries, also expect zero Store and Grid API requests, downloads, variants, cache writes, grid writes, failures and saved rows. Deselect A, sync once more and reopen Steam. **Expect** A still exists. Deselecting does not request removal.

## Optional checks

- [ ] **8 · Force Sync and cancellation.** Only with Steam idle and no downloads, cloud sync, games or unsaved work. **Force Sync can forcibly close Steam.** Reselect A and run it with Steam open. **Expect** Steam to close and reopen once. Repeat with Steam initially closed. It should stay closed. If a run lasts long enough, try **Cancel** once. Wait for completion, check the original running state and retry normally with Steam closed. Already committed changes may remain. Expect no duplicate A.
- [ ] **9 · Owned but uninstalled.** Enable **Show owned but uninstalled games** and click **Detect Games**. Clear filters, click **Deselect All** and select only one supported uninstalled game B. Note B's AppID.
  - Sync and inspect Steam. **Expect** only B to be added, with grey artwork when available. If you accept a possible automatic download, open B and note whether the correct launcher and product appear.
  - Turn the option off, sync, then turn it on and sync again. **Expect** B to be hidden and restored with the same AppID. If you later install B normally, detect and sync again. Check for one playable entry and normal artwork. No uninstall is required.
- [ ] **10 · Fix Match.** If SteamGridDB is configured, open **Fix Match** on A. Check that results appear automatically. Cancel and verify the original match and review state remain. Reopen, select the correct edition and choose **Confirm match**. Restart and run **Full rescan**. **Expect** the warning to clear and the choice to persist without changing the shortcut AppID or another edition. If prompted, check that **Show me** sorts flagged games first and **Don't show this again** can be reversed in Settings.

## Send back

Copy this small result block. Omit private paths, profile IDs, keys, settings, backups and full logs.

```text
Build / Windows version / display scaling:
PASS (check numbers):
FAIL (number, action, expected vs actual, redacted error):
NOT_VERIFIED (numbers):
Warm detection and sync counters from checks 3 and 7:
Optional launcher tested and what opened:
```

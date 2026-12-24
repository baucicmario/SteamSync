# SteamSync

[![.NET 10.0](https://img.shields.io/badge/.NET-10.0--windows-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![Avalonia UI](https://img.shields.io/badge/UI-Avalonia%2012.1-8B5CF6?style=flat-square)](https://avaloniaui.net/)
[![C# 13](https://img.shields.io/badge/Language-C%23%2013-239120?style=flat-square&logo=csharp)](https://docs.microsoft.com/en-us/dotnet/csharp/)
[![SQLite](https://img.shields.io/badge/Database-SQLite-003B57?style=flat-square&logo=sqlite)](https://www.sqlite.org/)
[![xUnit](https://img.shields.io/badge/Testing-xUnit-512BD4?style=flat-square)](https://xunit.net/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6?style=flat-square&logo=windows)](https://www.microsoft.com/windows)

**SteamSync** is a Windows desktop application and class library designed to discover installed games and locally recorded ownership across major third-party launchers and custom directories, fetch high-resolution artwork from SteamGridDB, and inject them as Non-Steam shortcuts into your local Steam client.

> **AI coding agents:** Read [AGENTS.md](AGENTS.md) first (single source of truth for rules, navigation, protected paths, and commands).

---

## Table of Contents
- [Overview](#overview)
- [Key Features](#key-features)
- [Architecture & Workflow](#architecture--workflow)
- [Supported Storefronts & Integrations](#supported-storefronts--integrations)
- [Technical Deep Dive](#technical-deep-dive)
  - [AppID Generation Algorithm](#appid-generation-algorithm)
  - [Binary shortcuts.vdf Manipulation](#binary-shortcutsvdf-manipulation)
  - [Artwork Pipeline & Uninstalled Variants](#artwork-pipeline--uninstalled-variants)
  - [Custom Folder Scanner & Title Sanitization](#custom-folder-scanner--title-sanitization)
- [Repository Structure](#repository-structure)
- [Getting Started](#getting-started)
  - [Prerequisites](#prerequisites)
  - [Running the App](#running-the-app)
  - [Building from Source](#building-from-source)
  - [Running Tests](#running-tests)
- [Configuration](#configuration)
- [Documentation & Subdirectory Guides](#documentation--subdirectory-guides)
- [Acknowledgements & References](#acknowledgements--references)

---

## Overview

Modern PC gamers often have their game libraries fragmented across multiple storefronts (Epic Games, GOG Galaxy, Ubisoft Connect, EA App, Battle.net, Rockstar Games, Xbox) as well as standalone, DRM-free, or emulation directories. 

SteamSync provides a unified solution:
1. **Automated Discovery:** Scans system registries, launcher manifests, local databases, and custom folders to locate games without requiring heavy launcher clients to be running.
2. **Artwork Resolution:** Queries the [SteamGridDB API](https://www.steamgriddb.com/) to automatically download vertical cover posters, wide heroes, transparent logos, and square icons.
3. **Steam Shortcut Injection:** Safely parses, updates, and serializes Steam's binary `shortcuts.vdf` files, retaining stable 32-bit shortcut IDs.
4. **State Management & Optional Uninstalled Games:** Tracks installed vs. owned games with a persistent `IncludeUninstalledGames` toggle (default `false`). When enabled, selected uninstalled titles receive locally generated grayscale artwork and launcher install actions; when disabled, previously synced uninstalled entries are reversibly hidden.

---

## Key Features

- **Multi-Storefront Support:** Built-in auto-detectors for Epic Games, GOG Galaxy, Ubisoft Connect, EA App, Battle.net, Rockstar Games Launcher, and Xbox / Windows Store.
- **Smart Custom Folder Scanner:** Heuristic file-system scanner that ignores setup/engine utilities (`unins000.exe`, `UnityCrashHandler.exe`, `dxsetup.exe`), extracts metadata from Windows PE headers (`FileVersionInfo`), and sanitizes release titles.
- **SteamGridDB & Store Integration:** `MediaService` reuses validated Steam Store / SteamGridDB mappings, downloads shared originals once across profiles, and saves vertical grids (`<appId>p.png`), horizontal banners (`<appId>.png`), heroes (`<appId>_hero.png`), logos (`<appId>_logo.png`), and icons (`<appId>_icon.png`) while tracking ownership fingerprints per profile.
- **VR Compatibility Detection:** Uses manual overrides, tokenized local markers/flags, and bounded Steam Store category checks (`53`/`54`) without caching network errors as permanent negatives.
- **Safe Process Management & Force Sync:** Offers explicit Steam-profile selection and Force Sync (only stops/relaunches the targeted Steam installation if it was running, including on cancellation).
- **Non-Destructive, Atomic VDF Updates:** Preserves user-created shortcuts, unknown VDF fields, custom tags, and manual Steam edits; writes atomically with `.bak` backups and pending journals, skipping unchanged files.
- **Modern Avalonia UI:** Responsive dark-mode interface built with Avalonia UI (Fluent theme) and `CommunityToolkit.Mvvm`, featuring real-time logging, sorting, filtering, and selection controls.

---

## Architecture & Workflow

SteamSync is structured into modular components separating detection, data persistence, Steam file I/O, artwork management, and user interface presentation.

```mermaid
flowchart TD
    subgraph Detection["Detection Layer"]
        Epic[Epic Games Manifests]
        GOG[GOG Galaxy SQLite DB]
        Ubi[Ubisoft Registry]
        EA[EA App Manifests]
        BNet[Battle.net Agent DB]
        Rockstar[Rockstar Manifests]
        Xbox[Xbox / MSIX Packages]
        Custom[Custom Folder Scanner]
    end

    subgraph Core["SteamSync.Core Engine"]
        WF[LibraryWorkflow]
        GDS[GameDetectionService]
        Cache[DiscoveryCache]
        VR[VrDetectionUtility]
        DB[(SQLite v2 steamsync.db)]
        Media["MediaService & ArtworkIndex"]
        AppID[AppIdGenerator CRC32]
        Injector[SteamInjectorService / ShortcutProfile]
        VDF[ShortcutsVdfParser / Writer]
    end

    subgraph SteamSystem["Local Steam Client"]
        VDFFile["userdata/<user_id>/config/shortcuts.vdf"]
        GridFolder["userdata/<user_id>/config/grid/"]
        SteamProc[Steam Process Manager]
    end

    subgraph UI["Presentation Layer (SteamSync.UI)"]
        AvaloniaApp[Avalonia UI MVVM Desktop App]
    end

    Epic & GOG & Ubi & EA & BNet & Rockstar & Xbox & Custom --> GDS
    GDS --> Cache
    WF --> GDS & DB & Media & Injector
    Media --> VR
    Media --> GridFolder
    AppID --> DB
    Injector --> VDF --> VDFFile
    Injector --> SteamProc
    WF <--> AvaloniaApp
```

---

## Supported Storefronts & Integrations

See the [launcher capability table](docs/01-BIG-PICTURE.md#launcher-capabilities--install-lifecycle-limits) for local ownership evidence, supported product actions and installation progress. A cached catalog or log can be incomplete or stale. Review your selections before syncing. Xbox discovery covers installed packages, and custom folders are local only.

## Technical Deep Dive

### AppID Generation Algorithm
[AppIdGenerator](src/SteamSync.Core/Steam/AppIdGenerator.cs) derives the initial 32-bit shortcut ID from the UTF-8 executable path and title. The 64-bit form is for launch URLs. The VDF and grid files use the short form. The library stores the initial ID across play/install changes and renames. A collision with another library product uses a salted source key. Sync refuses to take over a user shortcut and remembers adopted legacy IDs per profile.

```csharp
// 1. Calculate CRC32 of exe path + title
uint crc = Crc32.Compute($"{exePath}{appName}");

// 2. Set the top bit (0x80000000)
uint shortAppId = crc | 0x80000000;

// 3. Construct 64-bit Steam ID with Non-Steam type flag (0x02000000)
ulong fullAppId = ((ulong)shortAppId << 32) | 0x02000000;
```

### Binary shortcuts.vdf Manipulation
Steam stores Non-Steam shortcuts in binary KeyValues (VDF) format located at:
`userdata/<user_id>/config/shortcuts.vdf`

SteamSync provides a custom binary parser ([ShortcutsVdfParser.cs](src/SteamSync.Core/Steam/ShortcutsVdfParser.cs)) and atomic writer ([ShortcutsVdfWriter.cs](src/SteamSync.Core/Steam/ShortcutsVdfWriter.cs)) plus [ShortcutProfile.cs](src/SteamSync.Core/Steam/ShortcutProfile.cs) that:
- Preserves user-created shortcuts, unknown VDF keys, sparse indices, custom tags, and manual Steam edits.
- Reversibly hides previously synced uninstalled entries when `IncludeUninstalledGames` is disabled.
- Rejects corrupt/truncated VDF files without overwriting them and replaces changed files atomically with `.bak` backups and journal recovery.
- Skips rewriting identical `shortcuts.vdf` output.

### Artwork Pipeline & Uninstalled Variants
`MediaService` ([MediaService.cs](src/SteamSync.Core/Artwork/MediaService.cs), [MediaService.Artwork.cs](src/SteamSync.Core/Artwork/MediaService.Artwork.cs)) and [ArtworkIndex.cs](src/SteamSync.Core/Artwork/ArtworkIndex.cs) fetch originals once across profiles and duplicate matches:
- **Vertical Covers (Grids):** `<appId>p.png` (600×900)
- **Horizontal Covers:** `<appId>.png` (460×215 or 920×430)
- **Heroes:** `<appId>_hero.png`
- **Logos:** `<appId>_logo.png` (transparent PNG)
- **Icons:** `<appId>_icon.png` (PNG)

For uninstalled and installing titles, grayscale and striped-indicator variants are generated locally with `SixLabors.ImageSharp` from the shared cached original in `%AppData%\SteamSync\Cache\Media\`. An ownership index (`media-index.json`) stores SHA-256 hashes so pre-existing or user-edited Steam artwork is never overwritten.

### Custom Folder Scanner & Title Sanitization
[CustomFolderScanner](src/SteamSync.Core/Detection/CustomFolderScanner.cs) treats each child directory of a configured root as a game candidate. It follows up to four levels below that child, skipping reparse points, common support folders, setup tools and known helper executables. The largest remaining executable wins, with a deterministic path tie-break. Folder names and PE metadata are compared after [title cleanup](src/SteamSync.Core/Utilities/TitleSanitizer.cs). Check unusual layouts in Edit Game.

## Repository Structure

```
SteamSync/
├── AGENTS.md                       # Canonical AI navigation & rules (with thin tool pointers)
├── _ai/                            # Persistent AI status, tasks, decisions, open questions & workflows
├── docs/                           # Architecture, overview, and performance documentation
├── references/                     # External reference implementations & submodules
│   └── BoilR/                      # BoilR Rust reference repository (read-only)
├── src/                            # Solution source code
│   ├── SteamSync.Core/             # Core business logic, detectors, Steam VDF, and media engine
│   │   ├── Artwork/                # MediaService, MediaHttpClient, and ArtworkIndex
│   │   ├── Assets/                 # Platform branding logos
│   │   ├── Data/                   # SQLite v2 DbContext, GameRepository, and SettingsStore
│   │   ├── Detection/              # Multi-storefront detectors, DiscoveryCache, LauncherActions, folder scanner
│   │   ├── Logging/                # Synchronization logger
│   │   ├── Models/                 # Domain and data models
│   │   ├── Steam/                  # ShortcutProfile, VDF parser/writer, AppID generator, process manager
│   │   ├── Utilities/              # CRC32, executable metadata, title sanitization, VR detection
│   │   └── LibraryWorkflow.cs      # End-to-end discovery, enrichment, and sync coordinator
│   └── SteamSync.UI/               # Desktop UI built with Avalonia UI (MVVM)
│       ├── ViewModels/             # Main, GameList, Settings, EditGame, and FixMatch view models
│       ├── Views/                  # Avalonia XAML views and dialogs
│       └── Assets/                 # UI icons and resources
├── tests/                          # Test suites
│   └── SteamSync.Core.Tests/       # Isolated xUnit unit, regression, and integration tests
├── Directory.Build.targets         # Solution-wide build targets
├── SteamSync.sln                   # Visual Studio / .NET Solution
└── README.md                       # Repository documentation
```

*Note:* `publish/` and `SteamSync-v1.0.0-win-x64.zip` are git-ignored release outputs (currently stale pre-refactor builds from `2026-08-20`).

---

## Getting Started

### Prerequisites
- **Operating System:** Windows 10 version 1809 (build 17763) or newer, including Windows 11 (64-bit).
- **Runtime** — Install the [x64 .NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0), version 10.0.16 or a later 10.0 patch. Development also requires the .NET 10 SDK.
- **Steam:** A local installation of the Steam desktop client.
- **SteamGridDB API Key (Optional but Recommended):** Obtain a free API key from [SteamGridDB Preferences](https://www.steamgriddb.com/profile/preferences/api).

### Running the App
1. Build from source below (note: the git-ignored `publish/` folder and `SteamSync-v1.0.0-win-x64.zip` are stale pre-refactor builds from `2026-08-20`), or launch a fresh compatible build of `SteamSync.UI.exe`.
2. Open **Settings**, choose the Steam profiles to update, enable sources, configure custom folders and optionally enter a SteamGridDB API key. Save your changes.
3. In **Games**, enable **Show owned but uninstalled games** if desired, then choose **Detect Games**. Review the saved selections and any match warning icons. Use **Fix Match** to compare editions and preview covers. Use **Edit Game** to change titles, launch commands, VR and numeric IDs.
4. Exit Steam and choose **Sync to Steam**. **Force Sync** can forcibly close Steam and attempts to relaunch a previously running client. Save games first. With automatic sync off, run detection again after launcher changes.
5. Use **Full rescan** to reread local files while retaining preferences. **Clear Database** discards your saved library, including manual choices. Neither command removes Steam shortcuts.

### Automatic sync and Steam ownership

On the first manual launch of `SteamSync.UI.exe`, SteamSync registers this copy to start in the tray at Windows sign-in. Turn it off under **Settings → Background activity** before moving the executable. Windows Startup Apps can also block sign-in launch. Opening the executable again brings the same window forward. Closing the window hides it. Click the tray icon to reopen, or right-click for **Sync Now** (normal sync), **Pause Monitoring** (future checks only), **Resume Monitoring** or **Exit**. Exit ends the session and leaves the sign-in preference unchanged.

Automatic sync remains off until you enable **Check for game changes while SteamSync is open**. The checkbox saves immediately. Save profile, source and interval edits with **Save Settings**. SteamSync checks after about ten seconds, then every 15 minutes by default (2 to 1,440 minutes), even in the tray. Games shows the current operation and the last successful sync in this session. Cancel stops the current operation. Disable the setting to stop future checks.

The optional **Preview for this session** watches Epic manifests and installation journals, GOG and Ubisoft installation registry keys, and top-level file and folder name changes in custom roots. After four quiet seconds it refreshes affected local inventories. The regular check still handles nested changes, unavailable sources, missed events, other launchers, artwork and Steam updates. Preview resets on exit. Gaming impact is unverified.

Review your sources and profiles first. Newly discovered games follow your existing selection and launcher priority rules. Uncheck a game to keep it excluded. Deleting its row allows discovery to add it again. Installation progress depends on [launcher evidence](docs/01-BIG-PICTURE.md#launcher-capabilities--install-lifecycle-limits). The striped band means installing. Short downloads may finish between checks.

Discovery continues while Steam is open. Normal and automatic sync can update artwork files for existing visible shortcuts with verified SteamSync ownership. Custom images stay protected. Steam may keep displaying cached images until restart. With live mode enabled, detection can add new shortcuts immediately. Changes to existing shortcuts, removals and other profiles wait until Steam exits. With automatic sync enabled, SteamSync checks for exit about every ten seconds after a deferred sync, then rescans. Otherwise run Sync again after exit. Steam can [overwrite external shortcut edits](https://github.com/tirish/steam-shortcut-editor) while running. See experimental artwork refresh below. Only **Force Sync** can stop and restart Steam.

To skip games already owned on Steam, [configure a Steam Web API key](docs/Ownership.md) using the `STEAMSYNC_STEAM_WEB_API_KEY` environment variable. SteamSync checks each selected profile independently and hides verified managed shortcuts for native games. Normal disk sync keeps games eligible when ownership is unavailable. Live additions defer if a configured ownership check cannot finish.

### Experimental artwork refresh

This optional [Griddle-style integration](https://dahui.github.io/griddle/internals/how-live-apply-works/) uses Steam's Chromium debugger and undocumented [Steam client shortcut functions](https://github.com/SteamDeckHomebrew/decky-frontend-lib/blob/main/src/globals/steam-client/App.ts) and artwork calls. It is off by default. Steam's debugger can let other local programs control its UI. Use it only on a trusted machine. SteamSync never restarts Steam for this feature.

1. Turn on **Live artwork and new games** in **Games** or **Settings**. Both switches save immediately. This saves the optional `LiveArtworkEnabled` preference and creates an empty `.cef-enable-remote-debugging` marker in the Steam installation directory if absent. Existing markers remain unchanged.
2. Fully exit and reopen Steam once after creating the marker. In SteamSync, select the active Steam profile and save the profile selection.
3. Leave Steam open. **Detect Games**, **Full rescan**, scheduled checks and monitoring preview can now add selected, installed games to the signed-in profile. The profile must be selected. Detection works even with automatic sync off. **Sync to Steam** can also try missing additions. Existing shortcuts and games still downloading wait for normal sync.
4. Sync a changed poster, banner, hero or logo for an existing managed shortcut. SteamSync writes the protected file first and requests a repaint for newly written images up to 8 MiB. The Games status reports requests accepted by Steam. Acceptance does not prove a visible repaint.
5. Turn **Live artwork and new games** off to stop SteamSync using the debugger. SteamSync removes only an empty marker matching its saved file identity (`OwnedDebuggerMarkerId`). Existing markers, including those from older versions, are left in place. Fully exit Steam to close an active debugger. If an untracked marker remains, remove it manually while Steam is closed only if no other tool needs it. The earlier process flag `STEAMSYNC_LIVE_ARTWORK=1` applies only until you explicitly set the preference.

If the debugger is unavailable, the profile differs, or the client rejects an update, the saved files remain available for the next launch. Failed repaint requests retry on the next live sync. For an image that was already stale before updating SteamSync, use **?** next to **Fix Match** in Games. This resends matching, unmodified SteamSync artwork for one game without downloading or rewriting it. Steam client updates may break this experiment. Live client behavior remains unverified.

#### Check live shortcut creation

1. Use a trusted PC and a selected test profile. If live artwork already works, keep Steam open. Disable automatic sync for this check.
2. Install a game from an enabled source that has no existing Steam shortcut. Run **Detect Games**. Confirm the game is checked and the status reports a live addition. Leave **Sync to Steam** and **Force Sync** untouched.
3. Clear Steam Library filters, search for the game and confirm it appears once. Check its target and launch options, then launch it. Repeat **Full rescan** and check for duplicates.
4. To check persistence later, exit Steam normally, run **Sync to Steam** and reopen Steam. Expect one copy with the same shortcut ID. This last step checks persistence only.

If a live add is deferred, hover over the status for the reason. Check the signed-in profile and debugger first. SteamSync keeps a separate `shortcuts.vdf.steamsync.live` record until normal sync can verify what Steam saved. If the reply was lost or the shortcut changed, inspect the entry in Steam. SteamSync leaves uncertain matches alone.

### Artwork setup

On first launch without an artwork key, open [SteamGridDB preferences](https://www.steamgriddb.com/profile/preferences/api) from the setup window, sign in or register for free, generate a key, paste it and choose **Validate and save**. A temporary service failure allows retry. Skip or close to dismiss setup. You can enter or replace the artwork key later in **Settings** under **API Integration**. This key is separate from the Steam Web API key.

### Building from Source

Build from the repository root with the .NET 10 CLI.

```powershell
# Restore dependencies and build the entire solution
dotnet build SteamSync.sln -c Release

# Run the UI application
dotnet run --project src/SteamSync.UI/SteamSync.UI.csproj -c Release
```

### Running Tests

Execute the isolated automated test suite with xUnit (after building Release):

```powershell
dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --nologo
```

---

## Fixing a match

Choose **Show me** in the reminder or click the **Needs match review** column to bring flagged games to the top. SteamSync uses the first available suggestion for uncertain matches and leaves the warning in place. If there are no results, the game stays unmatched. You can turn reminders back on in **Settings → API Integration**.

**Fix Match** searches automatically with your saved SteamGridDB API key. Check the edition and preview, or refine the search by title or `#ID`. Choose **Confirm match** to accept the suggestion or a different result and clear the warning. **Reset to automatic** retries on the next eligible detection or sync. The next sync updates eligible managed artwork. Launch commands, manual VR and user artwork stay independent.

## Configuration

SteamSync stores user configuration and local state in `%AppData%\SteamSync`:

- **Settings File:** `%AppData%\SteamSync\settings.json`
  - Stores selected Steam profile IDs (`SelectedProfiles`), `IncludeUninstalledGames`, SteamGridDB API key, enabled launcher flags, custom scan directories, `AutoSyncEnabled` (default off), `AutoSyncMinutes` and `SteamGridDbSetupDismissed`. Saved atomically with a `.bak` backup via `SettingsStore`. Keep both files private because they contain the key in plaintext.
- **Local Database:** `%AppData%\SteamSync\steamsync.db`
  - SQLite database (`PRAGMA user_version = 2`) storing product identities, display edits, provider IDs, manual overrides, selections, AppIDs, and sync timestamps.
- **Detection Cache:** `%AppData%\SteamSync\Cache\Detection\discovery-v1.json`
  - Cached parsed local manifest/metadata results (bypass with **Full rescan**).
- **Media & Artwork Cache:** `%AppData%\SteamSync\Cache\Media\`
  - Shared downloaded originals, derived uninstalled/installing variants, `media-index.json` ownership fingerprints, and `media.lock`.

---

## Documentation & Subdirectory Guides

- [AGENTS.md](AGENTS.md) — Canonical AI navigation, rules, protected paths, and workflow entry point.
- [Performance measurements](docs/PERFORMANCE.md) — Isolated baselines, results and reproduction commands.
- [docs/INDEX.md](docs/INDEX.md) — Architecture, workflows, launcher capabilities, matching, troubleshooting, and extending SteamSync.
- [tests/README.md](tests/README.md) — Automated testing root.
- [tests/SteamSync.Core.Tests/README.md](tests/SteamSync.Core.Tests/README.md) — Isolated xUnit test suite documentation.
- [references/BoilR/Readme.md](references/BoilR/Readme.md) — Upstream BoilR Rust reference repository.

---

## Acknowledgements & References

- [BoilR](https://github.com/PhilipK/BoilR) by PhilipK — Reference implementation for Steam shortcut injection and AppID calculation.
- [SteamGridDB](https://www.steamgriddb.com/) — Community-driven artwork database and API.
- [Avalonia UI](https://avaloniaui.net/) — Cross-platform XAML UI framework for .NET.
- [ImageSharp](https://sixlabors.com/products/imagesharp/) — High-performance 2D graphics and image processing library.

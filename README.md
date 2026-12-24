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
4. Exit Steam and choose **Sync to Steam**. **Force Sync** can forcibly close Steam and attempts to relaunch a previously running client. Save games first. Run detection again after launcher changes.
5. Use **Full rescan** to reread local files while retaining preferences. **Clear Database** discards your saved library, including manual choices. Neither command removes Steam shortcuts.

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
  - Stores selected Steam profile IDs (`SelectedProfiles`), `IncludeUninstalledGames`, SteamGridDB API key, enabled launcher flags, and custom scan directories. Saved atomically with a `.bak` backup via `SettingsStore`. Keep both files private because they contain the key in plaintext.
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

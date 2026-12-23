# SteamSync — Project Overview

SteamSync is a **Windows desktop application** (`net10.0-windows10.0.17763.0`, Avalonia UI, SQLite) that discovers installed and owned games across third-party PC launchers and custom folders, enriches metadata and artwork via Steam Store and SteamGridDB, and safely synchronizes Non-Steam shortcuts into **explicitly selected** Steam profiles.

## Key Capabilities

1. **Incremental multi-source detection** — native readers for Epic Games, GOG Galaxy, Ubisoft Connect, EA App, Battle.net, Rockstar Games Launcher, Xbox / Windows Store, and custom scan folders, backed by `DiscoveryCache` for supported Epic, EA, Xbox and custom metadata.
2. **Stable product identity & overrides** — separates launcher product identity (`SourcePlatform` + `SourceId`), display title edits, provider IDs (`OfficialSteamAppId`, `SteamGridDbId`, `ManualMatchId`), VR overrides (`ManualVR`), and Steam shortcut IDs (`SteamAppId`).
3. **Shared media & artwork pipeline** — `MediaService` reuses validated mappings across Steam Store VR checks and SteamGridDB artwork, shares downloaded originals across profiles, tracks ownership fingerprints per profile in `media-index.json`, and preserves custom Steam artwork.
4. **Recoverable binary VDF sync** — `ShortcutProfile` + `ShortcutsVdfParser`/`ShortcutsVdfWriter` preserve unknown VDF fields, user-managed shortcut metadata, and manual Steam edits, skipping identical writes and replacing `shortcuts.vdf` atomically with a `.bak` backup and pending journal.
5. **Optional uninstalled owned games** — controlled by one persistent `IncludeUninstalledGames` preference (default `false`). When disabled, previously synced SteamSync-managed uninstalled shortcuts are reversibly hidden without deleting shortcuts, artwork, or selection history.

## Prerequisites

- Windows 10 version 1809 or newer, including Windows 11 x64
- .NET 10 SDK and .NET 10 runtime (10.0.16 or later 10.0 patch)
- Local Steam installation with at least one numeric `userdata/<id>` profile
- SteamGridDB API key (optional; required only for SteamGridDB matching and artwork downloads)

## Quick Start

```powershell
# Build in Release mode
dotnet build SteamSync.sln -c Release

# Run the desktop application
dotnet run --project src/SteamSync.UI/SteamSync.UI.csproj -c Release

# Run the isolated automated test suite
dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release
```

## Runtime Data Locations

Application state lives under `%AppData%\SteamSync\`:

| Path | Purpose |
|---|---|
| `settings.json` | Settings snapshot (`SettingsStore`), including `SelectedProfiles`, `IncludeUninstalledGames`, API key, enabled detectors, and custom folders |
| `steamsync.db` | SQLite library database (`PRAGMA user_version = 2`) |
| `Cache\Detection\discovery-v1.json` | Cached parsed local manifests/metadata (invalidated by file length and UTC timestamp) |
| `Cache\Media\` | Shared downloaded original artwork, derived uninstalled/installing variants, `media-index.json` ownership index, and `media.lock` |
| `steamsync.log` | Session diagnostic log |

Profile-specific VDF files, backups, ownership journals and artwork live in each selected Steam profile’s `userdata/<id>/config` directory. Settings and backups can contain a plaintext API key. Keep them private.

## Next Step

Read [01-BIG-PICTURE.md](01-BIG-PICTURE.md) for architecture diagrams, workflows, launcher capabilities, and troubleshooting.

# SteamSync.UI

> **AI agents:** Read [CONTEXT.md](CONTEXT.md) before editing anything here (MVVM map, `SettingsStore` ownership, Avalonia package caution, and verification commands). Root rules: [../../AGENTS.md](../../AGENTS.md).

Windows desktop application (`WinExe`, `net10.0-windows10.0.17763.0`) built with Avalonia UI `12.1.1` (Fluent theme) and `CommunityToolkit.Mvvm` `8.4.2`.

## Structure

- `Program.cs`, `App.axaml(.cs)`, `ViewLocator.cs`, `app.manifest` — desktop entry point, theme setup, view locator, and Windows manifest
- `ViewModels/` — `MainViewModel`, `GameListViewModel`, `SettingsViewModel`, `EditGameViewModel`, `FixMatchViewModel`, `ViewModelBase`
- `Views/` — `MainWindow`, `GameListView`, `SettingsView`, `EditGameWindow`, `FixMatchWindow` (each `.axaml` + `.axaml.cs`)
- `Assets/avalonia-logo.ico` — embedded app icon (`AvaloniaResource`)
- `Models/` — intentionally empty directory referenced in `SteamSync.UI.csproj` (do not delete)

## Details & Verification

- All heavy discovery, SQLite, HTTP, and Steam sync work is delegated to `src/SteamSync.Core` (`LibraryWorkflow`).
- Agent guide & caveats: [CONTEXT.md](CONTEXT.md)
- Run locally: `dotnet run --project src/SteamSync.UI/SteamSync.UI.csproj -c Release`

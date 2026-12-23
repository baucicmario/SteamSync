# `src/SteamSync.UI` — Component Context

> `net9.0-windows10.0.17763.0` (`WinExe`) | Avalonia `12.1.1` + `CommunityToolkit.Mvvm` `8.4.2` | Uses `SteamSync.Core`. Rules: [../../AGENTS.md](../../AGENTS.md).

| Path | Responsibility | View / Tests |
|---|---|---|
| `Program.cs`, `App.axaml(.cs)`, `ViewLocator.cs`, `app.manifest` | Bootstrap, Fluent theme, locator, manifest | — |
| `ViewModels/MainViewModel.cs` | Wires `SettingsStore`, `SyncLogger`, tabs | `MainWindow.axaml(.cs)` |
| `ViewModels/GameListViewModel.cs` | Grid, filters, Detect/Rescan/Sync/Force Sync/Clear, coalescing save queue | `GameListView.axaml(.cs)`, `WorkflowTests.cs` |
| `ViewModels/SettingsViewModel.cs` | Explicit `SelectedProfiles`, API key, detectors, custom folders | `SettingsView.axaml(.cs)`, `WorkflowTests.cs` |
| `ViewModels/EditGameViewModel.cs` | Single-game title, launch/install, VR, platform, numeric ID overrides | `EditGameWindow.axaml(.cs)`, `EditGameViewModelTests.cs` |
| `ViewModels/FixMatchViewModel.cs` | SteamGridDB search, debounced preview cache, `ChangeMatch` apply/reset | `FixMatchWindow.axaml(.cs)`, `WorkflowTests.cs`/`MediaServiceTests.cs` |
| `ViewModels/ViewModelBase.cs` | Base `ObservableObject` | — |
| `Assets/avalonia-logo.ico`, `Models/` | Protected icon; **empty `Models/` kept** (referenced in `.csproj`) | — |

## Constraints

- Keep DB/scan/HTTP/sync I/O off the UI thread with cancellation.
- Mutate only each view's owned `SettingsStore` fields (no cross-view overwrite).
- **Package caution (`OQ-003`):** `Avalonia.Controls.DataGrid 11.0.6` mismatches `Avalonia 12.1.1` (`V2-UI-001`) — do not change without approval.
- Update paired `.axaml` whenever changing bound ViewModel property names.
- Known pending items (`_ai/tasks.md`): `V2-UI-002` (`SyncLogger.Clear()` thread safety), `V2-UI-003` (`EditGameViewModel` in-place mutation), `V2-UI-004` (`FixMatchViewModel`/`MainWindow.OnClosing`).
- Automated tests are headless — mark live UI/DPI/popup checks `NOT_VERIFIED`.

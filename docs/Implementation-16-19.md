# SteamSync issues 16 to 19

## Implementation

- **#18** - `SteamOwnership`, `SteamInjectorService` and `ShortcutProfile` check native licenses per profile. An official AppID and matching source title are required. Verified managed shortcuts are hidden reversibly so edits and IDs survive. [Ownership setup and limits](Ownership.md) explains the separate Steam Web API key, privacy and cache expiry.
- **#17** - `MainViewModel` and `GameListViewModel.Automation` schedule opt-in checks while the application is open. Periodic discovery handles bursty edits and missed events without per-launcher watchers. `LibraryWorkflow` uses existing detector completion evidence, profile selection, priority and artwork maps. Normal sync shares the manual operation gate. Steam must be closed for shortcut writes. Managed artwork can update on disk while Steam runs. [User settings](../README.md#automatic-sync-and-steam-ownership) cover the interval and startup behavior.
- **#16** - `MediaService.Artwork` reuses verified PNGs, versions derived assets by source fingerprint, reports throttled progress and uses fast lossless encoding. Existing limits on image workers, provider requests and per-asset access remain. Faster compression can increase disk usage. Older variants may remain on disk.
- **#19** - `SteamGridDbSetupWindow`, its view model and `SteamGridDbValidation` offer one-time masked key entry, a preferences link, validation, retry and skip. `SettingsStore` persists validated keys and optional preferences. Later changes in Settings retain direct save. Existing plaintext storage and database schema are unchanged.

## Verification

**PASS** Release build and 271 isolated tests, up from 226. Coverage includes automated custom-folder discovery on a real timer, incomplete scans, lifecycle and path changes, cancellation, overlap, mixed-profile filtering and artwork, manual shortcuts, #15 priority, invalid credentials and network failures. Context verification passed. The baseline compiler warnings in EpicExecutableGenerator (CS8604) and RockstarDetector (CA2024) remain outside scope. No additional unrelated defect was confirmed.

**OBSERVED** On 100 posters, grayscale generation took 3,107 ms versus 10,989 ms, striped generation 2,146 ms versus 9,025 ms and cached restoration 505 ms versus 453 ms. The two-profile 1,000-game unchanged check took 145 ms with no provider requests or grid writes. See [measurements and reproduction](PERFORMANCE.md) for cold results and limitations.

**NOT_VERIFIED** Interactive Avalonia behavior, live APIs, real launchers, Steam client visibility and gameplay were excluded from isolated testing. Experimental repaint attempts require explicit opt-in and an active Steam debugger. Only simulated responses were tested. A future manual check could measure repaint timing and UI responsiveness on a disposable installation. Short-lived installation states can fall between scans.

# Open Questions & Pending Decisions

> Unresolved decisions and uncertainties. Do **not** silently convert any `PENDING` or `UNKNOWN` item below into an assumption.

| ID | Topic | Why It Matters | Blocks | Status |
|---|---|---|---|---|
| `OQ-001` | Remove deferred unused Roslyn `*ExecutableGenerator.cs` classes + `Microsoft.CodeAnalysis.CSharp` (`V2-ARCH-001`)? | Removes unused code, unvalidated C# string interpolation surface, and the `CS8604` warning at `EpicExecutableGenerator.cs:77`. | Stage 5 (`V2-ARCH-001`) | `PENDING` |
| `OQ-002` | Upgrade `TargetFramework` from `net9.0-windows10.0.17763.0` to `net10.0-windows10.0.17763.0` LTS (`V2-SEC-002`)? | `.NET 9.0` reached EOL on `2026-11-10` (per review record). SDK `10.0.401` is already installed locally. | Stage 2 (`V2-SEC-002`) | `PENDING` |
| `OQ-003` | Remove unused `Avalonia.Controls.DataGrid 11.0.6` vs. upgrade it to match `Avalonia 12.1.1` (`V2-UI-001`)? | Major version mismatch risks runtime `MissingMethodException` / rendering failures. | Stage 2 (`V2-UI-001`) | `PENDING` |
| `OQ-004` | Keep plaintext `SteamGridDbApiKey` in `settings.json` (with privacy warning) or add optional Windows DPAPI (`V2-SEC-001`)? | Trades single-user simplicity/portability against at-rest secret protection. | Stage 5 (`V2-SEC-001`) | `PENDING` |
| `OQ-005` | Git branch reconciliation: local history overlaps `origin/master` PR #20 (`docs/00-README.md`, `docs/01-BIG-PICTURE.md`, `docs/INDEX.md`), plus dirty `references/BoilR/Readme.md` submodule. | **Owner-managed only.** AI agents must NOT touch Git, merge, rebase, or alter `references/BoilR/`. | Future Git sync/PR | `PENDING` (owner) |
| `OQ-006` | Historically observed AI mistakes specific to this repo before `2026-12-23`. | Owner is unsure; current rules rely on repository evidence rather than assumed history. Update `_ai/rules/working-principles.md` if repeat mistakes appear. | None | `UNKNOWN` |
| `OQ-007` | Reason behind `Directory.Build.targets` disabling `SixLabors_ValidateLicense` and why `Avalonia.Controls.DataGrid` was pinned at `11.0.6`. | Avoid removing/changing build config blindly during Stage 2 dependency upgrades. | Stage 2 | `UNKNOWN` |
| `OQ-008` | Whether `publish/` and `SteamSync-v1.0.0-win-x64.zip` (`2026-08-20`, pre-refactor) should be rebuilt or left ignored until next release. | Avoids shipping or referencing stale binaries. | Release packaging | `PENDING` |
| `OQ-009` | Live launcher behavior (EA active-download URIs, Epic `catcache.bin` semantics, GOG `openGameView`, Rockstar install URIs, Xbox `PackageManager` titles/timings) and live Steam client refresh/restart. | Cannot be verified purely by isolated unit tests. | Stage 6 live sign-off | `NOT_VERIFIED` |

# Open Questions & Pending Decisions

> Unresolved decisions and uncertainties. Do **not** silently convert any `PENDING` or `UNKNOWN` item below into an assumption.

| ID | Topic | Why It Matters | Blocks | Status |
|---|---|---|---|---|
| `OQ-001` | Remove deferred unused Roslyn `*ExecutableGenerator.cs` classes + `Microsoft.CodeAnalysis.CSharp` (`V2-ARCH-001`)? | Removes unused code, unvalidated C# string interpolation surface, and the `CS8604` warning at `EpicExecutableGenerator.cs:77`. | Stage 5 (`V2-ARCH-001`) | `PENDING` |
| `OQ-002` | Owner approved .NET 10 LTS and runtime 10.0.16 minimum. | [DEC-007](decisions.md) applies to all three projects. | None | `RESOLVED` |
| `OQ-003` | Owner approved removing unused DataGrid and its theme. | No control usage found. Isolated XAML startup passed. | None | `RESOLVED` |
| `OQ-004` | Keep plaintext `SteamGridDbApiKey` in `settings.json` (with privacy warning) or add optional Windows DPAPI (`V2-SEC-001`)? | Trades single-user simplicity/portability against at-rest secret protection. | Stage 5 (`V2-SEC-001`) | `PENDING` |
| `OQ-005` | Branch reconciliation completed per owner handoff (2026-12-23). Local and remote master last reported at `ebe92cc`. | Prior Git authorization ended. `references/BoilR/` remains untouched and owner-managed. | None | `RESOLVED` |
| `OQ-006` | Historically observed AI mistakes specific to this repo before `2026-12-23`. | Owner is unsure; current rules rely on repository evidence rather than assumed history. Update `_ai/rules/working-principles.md` if repeat mistakes appear. | None | `UNKNOWN` |
| `OQ-007` | Original rationale for the `SixLabors_ValidateLicense` override and former DataGrid pin. | Existing `Directory.Build.targets` unchanged. Confirm rationale before changing it. | Future build target changes | `UNKNOWN` |
| `OQ-008` | Whether `publish/` and `SteamSync-v1.0.0-win-x64.zip` (`2026-08-20`, pre-refactor) should be rebuilt or left ignored until next release. | Avoids shipping or referencing stale binaries. | Release packaging | `PENDING` |
| `OQ-009` | Live launcher behavior (EA active-download URIs, Epic `catcache.bin` semantics, Epic eglv2 `installations.jsonl` install/update/uninstall rows and `library-cache.json` ownership filtering, GOG `openGameView`, Rockstar install URIs, Xbox `PackageManager` titles/timings) and live Steam client refresh/restart. | Cannot be verified purely by isolated unit tests. | Stage 6 live sign-off | `NOT_VERIFIED` |

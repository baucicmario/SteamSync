# L2 Contract — Bug Fix / `V2-*` Stage

> Rules & approval gates: [../../AGENTS.md](../../AGENTS.md). Follow strictly — do not expand scope.

| Section | Contract |
|---|---|
| **Inputs** | Approved `V2-*` ID(s) from [../tasks.md](../tasks.md); relevant component `CONTEXT.md`; implicated source file(s) & callers |
| **Allowed Scope** | Only source/XAML files for the approved bug(s), matching test file(s) in `tests/SteamSync.Core.Tests/`, plus `_ai/status.md` & `_ai/tasks.md` |
| **Outputs** | Minimal fix + isolated xUnit regression test(s) + updated status/task rows + exact `PASS`/`FAIL`/`NOT_VERIFIED` results |

## Steps

1. Verify owner approval for the stage/ID and check no blocking `OQ-*` item in [../open-questions.md](../open-questions.md).
2. Read target file(s) **and search callers** of the implicated symbol(s) inside `src/` and `tests/`; verify defect against current code.
3. Add or identify an isolated xUnit test (temp dir, `SyncLogger(false)`, fake HTTP/process handlers).
4. Apply the minimal fix preserving component invariants.
5. Run `dotnet build SteamSync.sln -c Release` and `dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --nologo`. *(Check `docs/PERFORMANCE.md` work counts if touching hot paths.)*
6. Update `_ai/status.md` and `_ai/tasks.md`.

## Stop & Ask (Checkpoint)

Stop if the fix needs: unapproved files, DB schema change, `TargetFramework`/NuGet change, deletion of `*ExecutableGenerator.cs`, live Steam/network access, or resolving a `PENDING` `OQ-*` item.

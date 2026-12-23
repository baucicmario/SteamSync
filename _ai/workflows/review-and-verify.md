# L2 Contract — Read-Only Review & Verification

> Rules & approval gates: [../../AGENTS.md](../../AGENTS.md). **Read-only** — zero edits to code, tests, docs, or configs unless asked.

| Section | Contract |
|---|---|
| **Inputs** | Review scope; relevant component `CONTEXT.md`; target source/config/test files only |
| **Allowed Scope** | Read-only inspection + permitted verification commands (`_ai/status.md` only if asked to record results) |
| **Outputs** | Evidence-backed findings (`CRITICAL`/`MAJOR`/`MINOR`/`SUGGESTION` + evidence label) and exact check results (`PASS`/`FAIL`/`NOT_VERIFIED`) |

## Steps

1. Inspect target files directly; verify every path, symbol, and line citation.
2. Run only permitted checks: `powershell -File _ai/scripts/verify-context.ps1` (docs), `dotnet test ... -c Release --no-build --nologo` (isolated suite), or approved `dotnet build` / benchmarks (`docs/PERFORMANCE.md`).
3. Classify findings and clearly separate what could **not** be verified (live Steam, launchers, Avalonia rendering, network).

## Stop & Ask (Checkpoint)

Stop if verification requires credentials, live Steam files, private endpoints, or Git commands.

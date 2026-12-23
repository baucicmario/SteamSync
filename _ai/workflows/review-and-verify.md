# L2 Contract — Read-Only Review & Verification

> [Root rules](../../AGENTS.md) apply. **Read-only** except primary [checkpoint maintenance](session.md#snapshot) unless all writes are forbidden. No implementation.

| Section | Contract |
|---|---|
| **Inputs** | Review scope; relevant component `CONTEXT.md`; target source/config/test files only |
| **Allowed Scope** | Read-only inspection + permitted verification commands (`_ai/status.md` only if asked to record results) |
| **Outputs** | Evidence-backed findings (`CRITICAL`/`MAJOR`/`MINOR`/`SUGGESTION` + evidence label) and exact check results (`PASS`/`FAIL`/`NOT_VERIFIED`) |

## Steps

1. Inspect target files directly; verify every path, symbol, and line citation.
2. Run only permitted checks: `powershell -File _ai/scripts/verify-context.ps1` (docs), `dotnet test ... -c Release --no-build --nologo` (isolated suite), or approved `dotnet build` / benchmarks (`docs/PERFORMANCE.md`).
3. Use [review deltas](session.md#replies) for existing reports. Distinguish unverified live behavior, rendering or network claims.

## Stop & Ask (Checkpoint)

Stop if verification requires credentials, live Steam files, private endpoints, or Git commands.

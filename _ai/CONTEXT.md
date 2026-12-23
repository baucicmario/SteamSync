# `_ai/` — AI Operating Workspace

> L1/L3/L4 layer for SteamSync. Root rules live in [../AGENTS.md](../AGENTS.md) — load only what the active task needs.

| Path | Layer | Purpose |
|---|---|---|
| `checkpoint.md` (local, optional) | Current task | Check immediately after root rules. See [recovery and handoff](workflows/session.md#recovery) |
| [status.md](status.md) | L4 (live state) | Current state, baseline, blockers, next action |
| [tasks.md](tasks.md) | L4 (work index) | Active Stage 1–6 roadmap & `V2-*` IDs |
| [open-questions.md](open-questions.md) | L4 (open items) | Pending owner decisions & `UNKNOWN` items |
| [decisions.md](decisions.md) | L3 (durable facts) | Confirmed & observed architectural decisions |
| [rules/working-principles.md](rules/working-principles.md) | L3 (rules) | Evidence labels, authority hierarchy, session protocol |
| [workflows/CONTEXT.md](workflows/CONTEXT.md) | L2 (contracts) | Bounded task-type execution contracts |
| [scripts/verify-context.ps1](scripts/verify-context.ps1) | Deterministic | Read-only link, casing, secret, and token-budget check |

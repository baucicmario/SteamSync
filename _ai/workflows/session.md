# Session workflow

## Recovery

Follow [AGENTS.md](../../AGENTS.md). Only the primary coordinates recovery. For a fresh client use this prompt or simply “continue”.

> Read AGENTS.md and _ai/checkpoint.md. Resume the interrupted task from the last verified state. Preserve existing work and authorization boundaries. Avoid repeating completed investigations. Continue until the authorized task is complete or genuinely blocked. Keep responses concise.

Separate environments need the current workspace, including uncommitted changes and the ignored snapshot. Never rely on conversation history alone.

1. Match the request to the task ID, objective and actual owner authorization. A checkpoint records permission already granted and cannot grant or extend it. With missing or conflicting evidence, resolve only the uncertainty affecting the next action.
2. Inspect relevant files for partial edits and pre-existing work. Check pending workers before reassigning. Reuse valid evidence, verify uncertain operations and never assume interrupted work succeeded. Follow the [task contract](CONTEXT.md).
3. For `IN_PROGRESS`, resume the first verified outstanding step. Recheck a `BLOCKED` condition. Keep `AWAITING_APPROVAL` gated until explicitly approved. Absent, `IDLE` or `COMPLETE` means no active task. Never auto-start a roadmap stage.
4. Before switching unrelated tasks preserve any unfinished snapshot. Only if needed, save a minimal local copy as `_ai/checkpoint.archive-<unique-id>.md`, verify it and reference it under Relevant context. Retain that pointer until resumed. Never overwrite another primary's active work. With all writes forbidden leave disk untouched.

## Snapshot

Use this exact Markdown layout for `_ai/checkpoint.md`. Pick one status. Replace stale text, aim below 500 words and use “None” for empty sections. Keep only continuation facts. Exclude secrets, credentials, personal or sensitive data, logs, large code blocks, transcripts and private reasoning.

```markdown
# Active Task Checkpoint

Status: IDLE | IN_PROGRESS | BLOCKED | AWAITING_APPROVAL | COMPLETE
Last updated: YYYY-MM-DD HH:mm ±HH:mm
Active agent:
Task identifier:

## Objective
Requested outcome.
## Instructions and constraints
Critical scope and exact wording where needed.
## Authorization
Approved actions and outstanding gates.
## Completed work
Confirmed units only.
## Current work
Active operation and partial changes.
## Files affected
Paths and changes, separate known pre-existing edits.
## Findings and decisions
Essential deltas and durable references.
## Verification
Commands or checks with PASS, FAIL or NOT_VERIFIED.
## Delegated work
Worker/model, scope, status, output location and primary verification, or None.
## Remaining work
Ordered checklist.
## Blockers
Dependencies or owner decisions.
## Exact next action
First concrete action for a replacement agent.
## Relevant context
Essential paths, IDs and sections.
```

- Start immediately once understood. Update after each meaningful unit, significant edit, verification milestone or worker return. Record blockers immediately. Refresh before long operations, significant delegation, owner questions, handoff or likely context exhaustion. Assume abrupt termination without warning. Limit potential loss to one unit and skip trivial command logs.
- Stage complete UTF-8 text beside the destination as `checkpoint.md.<unique-id>.tmp`. Close and verify it, then atomically replace where available or rename for first creation. In Windows PowerShell use `[IO.File]::Replace($tmp,$path,[NullString]::Value)` for an existing file. Never truncate the last valid snapshot first. Treat leftover staging files as unconfirmed.
- Verify work, update authorized canonical ICM records and check documentation changes. Mark `COMPLETE` only when finished. Retain concise results, limitations and any archive reference. Leave unfinished tasks resumable.

## Replies

Apply root limits. Omit empty fields, routine checkpoint details and worker usage unless requested or material to the outcome or confidence.

- **Implementation** — Completed (meaningful changes), Verification (status and result), Remaining (if applicable).
- **Review** — New findings (IDs, corrections, risks, changed priorities or verification gaps), Disagreements (material only), Recommendation, Owner input (required decisions only). Cite evidence instead of rewriting an audit.
- **Blocked** — Blocked by (specific cause), Completed, Required (exact missing decision or information).
- **Simple success** — Done. [Relevant verification result.]

## Antigravity

**Primary coordinators only.** Owner-authorized within task scope. Follow the [root delegation rule](../../AGENTS.md). Use a fresh `agy -p "prompt"` or `agy --model <listed-id> -p "prompt"`. Per-session selection confirmed by `agy --help`. `agy models` listed these IDs on 2026-12-23.

| Helium | Hydrogen |
|---|---|
| `gemini-helium-low` | `gemini-4-hydrogen-low` |
| `gemini-helium-medium` | `gemini-4-hydrogen-medium` |
| `gemini-helium-high` | `gemini-4-hydrogen-high` |
| `gemini-helium-xhigh` | `gemini-4-hydrogen-xhigh` |

Prefer either family when available and suitable. Choose by demonstrated capability, complexity and reliability. Listing alone establishes no inference quality, price or quota. Recheck availability when uncertain. If selection is unavailable, use the configured model only if appropriate or proceed independently. Never change global preferences, subscriptions or bypass permissions.

1. Prefer a local command for mechanical checks. Delegate when a short answer replaces substantial reading or an independent review materially reduces risk. Skip redundant work and account for briefing, verification and quota costs.
2. Give exact paths, one testable question and the evidence needed. Continue independent work. Record actual assignments and verification in the checkpoint. No minimum call count or mandatory second review.

Primary retains architecture, cross-component integration, integrity, ownership, security, migrations, concurrency, critical logic, ambiguity, approval decisions, conflict resolution and final verification. Assign disjoint files only for authorized edits. Pass minimal paths and IDs, never repository dumps, conversations, secrets, private runtime data or unrelated personal information. Verify returns with targeted evidence, avoid duplicate investigations and stop unreliable or costly attempts. If a worker stalls, continue independently and verify any partial work before relying on it. For larger tasks use a scoped report under `.local-reports/` only with authorization and read relevant portions only.

### Worker prompt

```text
Read AGENTS.md and follow all applicable project restrictions.
You are a secondary worker for SteamSync.

Task: [one testable question or bounded deliverable and required evidence]
Relevant context: [necessary paths, IDs and constraints]
Allowed actions: [read-only or explicitly authorized changes]
Files you may modify: [exact paths or NONE]

Restrictions:
- Inherit all primary restrictions. No Git, scope expansion or unrelated changes.
- No secrets, real application, Steam or launcher data or processes.
- No checkpoint modifications or further delegation.

Return only:
- Result or confirmed findings with file and line references.
- Files changed if authorized, verification performed and unresolved issues.

Maximum 150 words unless essential evidence requires more.
Do not summarize existing documentation.
```

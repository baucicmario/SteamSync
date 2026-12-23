# Workflows — Task-Type Routing

Pick the **one** contract matching your task before modifying files. Do not invent undocumented workflows or expand scope mid-task.

| Task Type | Contract | Default Allowed Scope |
|---|---|---|
| Bug fix / `V2-*` remediation stage | [bug-fix.md](bug-fix.md) | Only files tied to the approved bug ID(s) + matching xUnit test file(s) |
| New feature or new launcher detector | [feature-or-detector.md](feature-or-detector.md) | Only approved feature/detector files + wiring + tests |
| Read-only audit, code review, or baseline check | [review-and-verify.md](review-and-verify.md) | **Read-only** (zero edits to source/tests/config) |
| Docs-only update | Follow [AGENTS.md](../../AGENTS.md) rules | Only specified markdown files; verify links and facts against code |

If a task spans multiple types or hits an unresolved choice in [../open-questions.md](../open-questions.md), stop and confirm scope with the user first.

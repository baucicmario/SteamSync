# Workflows — Task-Type Routing

After [root startup](../../AGENTS.md), use the [session workflow](session.md) for recovery, checkpoint maintenance and concise replies. Apply [Antigravity delegation](session.md#antigravity) across contracts without expanding their scope. The administrative checkpoint exception applies unless all writes are forbidden.

| Task Type | Contract | Default Allowed Scope |
|---|---|---|
| Bug fix / `V2-*` remediation stage | [bug-fix.md](bug-fix.md) | Only files tied to the approved bug ID(s) + matching xUnit test file(s) |
| New feature or new launcher detector | [feature-or-detector.md](feature-or-detector.md) | Only approved feature/detector files + wiring + tests |
| Read-only audit, code review, or baseline check | [review-and-verify.md](review-and-verify.md) | **Read-only** (zero edits to source/tests/config) |
| Docs-only update | Follow [AGENTS.md](../../AGENTS.md) rules | Only specified markdown files; verify links and facts against code |

At any stop condition pause only dependent work. Honor existing approvals and ask only for missing authority or a necessary unresolved [decision](../open-questions.md). Never expand scope.

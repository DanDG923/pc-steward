# PC Steward — Codex repository instructions

## Source of truth

1. `docs/product/PC_STEWARD_PRODUCT_SPEC.md` is authoritative.
2. For normal work, read only `AGENTS.md`, `docs/STATUS.md`, the current task prompt, the current phase brief, and directly relevant ADRs/source files.
3. Open the full product specification only for a cited requirement, ambiguity, or conflict. Do not reread it wholesale on every task.
4. Preserve requirement IDs in tests, review reports, status updates, and commit bodies.
5. Do not silently expand the MVP. Anything marked Later, Optional, Desirable, or Never requires explicit task scope.
6. Under ADR-021, `AC-UX-01–09` accessibility criteria are Optional — best effort: attempt proportionate implementation/evidence, but do not fail a gate solely because they are unproven.

## Product safety boundaries

- Windows 11 x64, local-first, account-free MVP.
- No drivers, firmware, Windows Update, registry cleaning, generic optimisation, arbitrary website search, download portals, mirrors, or unrestricted installer URLs.
- Exception (ADR-038, accepted 2026-12-10; revision 5, owner's choice 2026-12-22): the owner-started AI version check may ask Claude to search the web for an app's latest version with Anthropic's web search tool, under ADR-038 rules 13a, 15a and 19a, and may fetch one page per app that the owner saved, under rules 3-8. PC Steward itself runs no search, never opens a page from a search, a model or an installer, and a finding is never actionable.
- WinGet is the only actionable update provider in the core MVP.
- Never use `Win32_Product`.
- Never execute a command string, executable path, package ID, or arguments obtained blindly from remote metadata or the database.
- Low-confidence, incomparable, architecture-conflicting, or channel-conflicting candidates are not actionable.
- Scanning never requests elevation. Elevation is on demand for an immutable, user-approved update job.
- No always-running elevated service and no unattended installation in the MVP.
- Clear scan data, Clear downloaded files, and Factory reset are separate actions with different deletion semantics.
- File deletion is limited to canonical, internally allowlisted PC Steward roots and must resist junction, symlink, mount-point, and other reparse-point escapes.
- A provider or installer result is not Success until post-update verification proves the expected version or a reliable restart-pending state is returned.

## Engineering workflow

- Use native Windows/PowerShell unless an ADR explicitly changes this.
- Inspect before editing. State a plan of no more than eight bullets, then execute unless there is a genuine blocker.
- At the start of each Codex task, rename the task to its numbered task and concise purpose (for example, `Task 25 — Phase 3 review`) without waiting for a reminder.
- Make the smallest coherent change for the task. Do not refactor unrelated code.
- Keep domain rules, provider adapters, process execution, persistence, privileged code, and UI separated.
- Use deterministic, unit-testable rules. AI must not make trust or execution decisions.
- Prefer cancellation tokens, bounded concurrency, structured arguments, timeouts, transactional writes, and structured logs.
- Add or update tests in the same task as production code.
- Run the narrowest relevant tests first, then the repository build and full test suite before completion.
- Review `git diff` for scope creep, secrets, unsafe paths, command construction, and missing tests.
- Update `docs/STATUS.md` and `docs/requirements/TRACEABILITY.md`.
- Commit only when required tests pass. Never push, merge, tag, publish, sign, install system software, or update real applications without explicit user approval.
- Do not change Git identity or global configuration.

## Canonical local commands

- Restore: `pwsh -NoProfile -File .\scripts\Restore.ps1`
- Build: `pwsh -NoProfile -File .\scripts\Build.ps1`
- Test: `pwsh -NoProfile -File .\scripts\Test.ps1`
- Benchmark harness: `pwsh -NoProfile -File .\scripts\Benchmark.ps1`

## Resource and usage discipline

- Keep output concise. Do not reproduce large source files or long command logs in chat.
- Put durable findings in repository Markdown files; final chat output is at most 12 lines.
- Do not spawn subagents or use parallel worktrees unless the task prompt explicitly permits it, except for the standing consultation authority below.
- Do not browse or enable network access unless required by the task. Prefer official primary documentation.
- Do not install packages merely to make a preferred design work; document the requirement and request approval.
- If blocked after two materially different attempts, stop repeated implementation attempts, write `docs/failures/<task-id>.md` with commands, exact errors, changed files, and the smallest suspected cause, then follow the consultation and escalation rules below before a final blocked handoff.

## When an agent gets stuck

- **Subagents use the same protocol through the main agent.** A stuck subagent reports its scoped objective, requirement IDs, source evidence, attempted approaches and exact failures to the main agent, then pauses the blocked work while continuing safe independent work. The main agent owns the Opus dialogue and any Fable/Astra/Gemini escalation below, returns proposals to the subagent for implementation or validation, and relays the results back to the council. Keep Opus involved throughout escalation. The main agent maintains the shared failure/dialogue record; subagents do not start duplicate councils or make a final blocked handoff before this protocol is exhausted.
- Any agent that gets stuck on an implementation problem, unexplained failure, capability gap or conflicting instructions must consult **Opus 5.5** in an open, back-and-forth dialogue before declaring the task blocked. This is standing owner authorization for that consultation, including a cross-provider delegate; it is the exception to the delegation restriction above and in task prompts. It does not authorize worktrees or unrelated delegation.
- Share the scoped objective, requirement IDs, relevant source/ADR evidence, attempted approaches and exact failures. Work through proposed solutions together: question assumptions, raise objections, inspect evidence and return validation results to Opus. A one-shot review or untested suggestion does not complete the consultation. Continue until there is an evidence-backed solution within the approved scope, or both agents identify the concrete unresolved blocker and smallest owner decision or missing capability.
- If the main agent and Opus 5.5 still cannot find a solution, bring in **a Claude Fable 5.2 agent, a ChatGPT Astra 6.2 agent and a Gemini 4 Neon agent** to discuss the problem with them. This is standing owner authorization for those additional consultations, including cross-provider delegates. Give them the existing evidence, dialogue, rejected approaches and unresolved objections; exchange their proposals and challenges with the main agent and Opus, and return validation results to the discussion. Continue the joint dialogue until there is an evidence-backed solution within scope or a clearly documented unresolved blocker and smallest required owner decision or missing capability. Separate one-shot opinions do not satisfy this escalation.
- **Opus 5.5 remains involved throughout escalation.** Fable 5.2, ChatGPT Astra 6.2 and Gemini 4 Neon join the main agent and Opus; they do not replace Opus. Send their findings, objections, proposed fixes and validation results back to Opus for a response in subsequent dialogue rounds, and share Opus's replies with the other participants. Continue involving all of them until the solution is validated or the unresolved blocker is documented. If Opus becomes unavailable, apply the model-unavailability rule below rather than treating escalation as permission to drop it.
- Implement and validate an agreed solution within existing task authority. Record the dialogue's key reasoning, agreed approach, commands/results and remaining limits in the task report or failure record. Consultation cannot accept ADRs for the owner, waive safety/review gates or grant host-action, publication or spending authority.
- **The council** is the main agent, Opus 5.5, Claude Fable 5.2, ChatGPT Astra 6.2 and Gemini 4 Neon. When the owner asks for the council (for example to review a report or a set of findings), use these models; where a newer Fable, Astra or Gemini version is available, the owner prefers the newest. Each member reads independently and tries to refute what it is given; findings are then exchanged so that each one is checked by a model that did not raise it.
- If any required consultation model is unavailable, record the tool/model failure and report that specific consultation blocker; substitute a model only with owner approval. Preserve the current task, available participants and safe independent work while resolving the blocker.

## Standard completion report

Return only:
1. outcome;
2. requirement IDs addressed;
3. files changed;
4. tests/builds run and result;
5. measured evidence, where applicable;
6. unresolved risks or `None`;
7. commit hash, or why no commit was made.

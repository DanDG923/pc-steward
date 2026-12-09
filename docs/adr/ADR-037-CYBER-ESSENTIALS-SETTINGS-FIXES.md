# ADR-037 — Confirmed Cyber Essentials settings fixes (V3 step 3)

**Status:** Proposed  
**Date:** 2026-12-08  
**Decision owners:** Product owner, implementation reviewer and security reviewer  
**Related requirements:** `FR-CE-05`, `TM-03`, `TM-04`, `TM-13`; brief [V3_CE_PLUS.md](../requirements/V3_CE_PLUS.md)  
**Related decisions:** [ADR-036](ADR-036-CYBER-ESSENTIALS-READINESS.md) (the readiness check), [ADR-018](ADR-018-HELPER-IPC-AND-ELEVATION.md) (helper IPC), [ADR-032](ADR-032-IN-APP-SELF-UPDATE-FROM-GITHUB-RELEASES.md) revision 2 §6 (the self-update session this follows), [ADR-033](ADR-033-NATIVE-AOT-ELEVATED-HELPER.md) (Native AOT helper)

## Context

The owner wants PC Steward to remediate Cyber Essentials findings, not only report them (owner decisions 2026-12-08, plan step 3: "confirmed one-click fixes for settings findings through the existing elevated helper, re-checked afterwards; risky ones guided only"). Several step 1 findings are a single Windows setting that needs administrator rights to change. Today AGENTS.md says elevation is only for an immutable, user-approved update job, so a settings fix is a new use of elevation and needs this decision.

## Decision drivers

- The owner sees exactly what will change, and how to undo it, before anything happens. One Windows prompt per confirmed list.
- A fix never makes a setting weaker. The elevated side reads each setting before it writes and leaves a stricter one alone.
- No general privileged channel: the request names fixes from a closed, compiled list, never a path, value or command.
- The fix counts as done only when a fresh, unelevated check confirms it.
- Reuse the reviewed peer checks; add no service, scheduled task or always-running elevated code.

## Options considered

| Option | Benefits | Costs and risks |
|---|---|---|
| A: guided steps only | No elevation at all. | Doesn't meet the owner's "remediate findings" goal. |
| B: run `netsh`, `net accounts` or PowerShell elevated | Short to write. | Executes a command interpreter or tool with arguments; against AGENTS.md. Rejected. |
| C: a new elevated session in the existing helper, with a closed fix list (chosen) | Reuses the signed helper, the restricted pipe, the held binding set and the peer checks. Each fix is a fixed API call. | Adds an elevated entry point that security review must cover. |
| D: a second elevated executable for fixes | Keeps the update helper unchanged. | A new signed binary, binding-set entry and deployment change. Rejected for the pilot. |

## Decision

Choose C.

**Fixes (closed list, `CeFixId`).** Each fix reads first and writes only through the pure rule in `CeFixRules`:

| Fix | Offered when | What it writes | Left alone when |
|---|---|---|---|
| Turn off AutoPlay | AutoPlay check fails | HKLM `...\Policies\Explorer\NoDriveTypeAutoRun` = current \| 0xFF | All drive types already covered |
| Turn off the Guest account | Guest is enabled | `NetUserSetInfo` level 1008 adds `UF_ACCOUNTDISABLE` to RID 501 | Already disabled |
| Lock accounts after 10 wrong attempts | Threshold is 0 or above 10 | `NetUserModalsSet` level 3 (seconds): threshold 10; a window of 0 becomes 600 s; a timed duration shorter than the window is raised to it; "until an administrator unlocks it" is kept (amendment 1) | Threshold is already 1 to 10 |
| Turn on UAC | UAC check fails | HKLM `...\Policies\System` `EnableLUA` = 1 when 0, `ConsentPromptBehaviorAdmin` = 5 when 0. Needs a restart | Neither is 0 |

Guided only, with reasons shown in the brief: the built-in Administrator (it may be the owner's sign-in), an administrator daily account (needs a second account first), Windows Update paused or disabled, anti-malware, SmartScreen policy, MFA and the firewall. The firewall is guided in the pilot because the helper is a Native AOT image (ADR-033), so the firewall's COM interface would need source-generated COM and unsafe code in the helper; that is a separate decision.

**Session.** A new helper line `--kind pcsteward-ce-settings-fix --protocol 2 --desktop-pid <n> --pipe <name> --nonce <hex>` (ten arguments, exact order). The entry point selects it after the self-update lines and before the probe. The line carries no fix. The bootstrap connects with Identification impersonation and applies the protocol-2 peer checks through a held peer handle (server PID, fixed desktop path beside the helper, session, SID, trusted same signer). The session reads one frame (30 s), `{"nonce":"…","fixes":[…]}`, accepted only in its canonical bytes with one to four distinct fixes in catalog order. An uncorrelated or malformed request gets no response and changes nothing. Each fix is applied once, in order. The response is `{"nonce":"…","results":[{"fix":"…","outcome":"applied|applied-restart-needed|already-set|failed","before":[…]|null,"after":[…]|null}]}` (values added by amendment 1).

**Desktop.** The launch follows ADR-032 revision 2 §6: fixed paths, launch trust, a restricted per-launch pipe, the Desktop-role check of the MSI release install with its binding set held until the helper's exit is observed, the runtime-environment guard, then one `runas` launch. An ADR-022 owner-only install refuses before the prompt, so fixes need the installed, signed PC Steward. The desktop accepts only a response for its own nonce that answers exactly the fixes asked for.

**Confirmation and re-check.** The page offers a Fix button on each failing finding that has a fix, and "Fix N settings" when there are several. A dialog lists each change and how to undo it; Cancel is the default. After the helper answers, PC Steward runs the full readiness check again. `CeFixCatalog.Verify` reports Fixed, Fixed after restart, Still failing (for example, a policy sets it back), Not changed, or Not confirmed (the check couldn't read it). The helper's word alone is never shown as fixed.

## Consequences

- One more elevated entry point in the signed helper, pinned by architecture tests: `CeSettingsFixBoundaryTests` (two fixed HKLM keys, three named values, five netapi32 imports, no process or file access) and the updated launcher, binding and native-port allow-lists.
- On acceptance, AGENTS.md's "Elevation is on demand for an immutable, user-approved update job" gains "or a confirmed Cyber Essentials settings fix (ADR-037)".
- Every fix is saved with the values before and after (amendment 1), and the evidence report (`FR-CE-06`) lists them.

## Limits and open questions

- Not yet run through the signed helper on a real PC. The Windows code runs on a disposable CI runner (amendment 1); the owner's VM run ([runbook](../review/ADR-037_VM_RUNBOOK.md)) covers the rest.
- A managed PC gets no fixes (amendment 1). An unmanaged PC's local policy tool can still set a value back; the fresh check then reports Still failing.
- Should the capability statement list a `Configure/...` operation, so an owner-only install can use fixes too? Left out for the pilot (the self-update session has no operation token either).

## Amendment 1: outside review (8 December 2026)

An outside reviewer recommended accepting option C and the closed fix list after the fixes below. All are built in draft PR #196; item 4 is the owner's VM run.

| # | Review item | What was done |
|---|---|---|
| 1 | Lockout units, "forever", and never weakening "until an administrator unlocks it" | `USER_MODALS_INFO_3` holds seconds; the fix always wrote 600, not 10. Verified on CI: Group Policy's "until an administrator unlocks it" reads back from `NetUserModalsGet` as 4294967295 (`TIMEQ_FOREVER`, 0xFFFFFFFF). `CeLockoutPolicy.UntilAdministratorUnlocks` treats that and 0 as forever, and the fix never changes such a duration. A window of 0 becomes 600 s; a timed duration shorter than the window is raised to it (never the window lowered). A window above Windows' longest timed value leaves the duration alone, so Windows refuses rather than PC Steward choosing forever. |
| 2 | A "never weaker" property test per fix, from every prior state | `CyberEssentialsFixTests`: lockout over a 14 × 14 × 14 grid of seconds including 0, 1, 599, 600, the longest timed value (99,999 minutes) and 0xFFFFFFFF; AutoPlay over 16 values from absent and negative to out of range; Guest over the same 16 as flag sets; UAC over every pair of them. Each proves no part of the setting gets weaker and an already-compliant setting is untouched. |
| 3 | Record every elevated change | The helper returns, per fix, the values it read before writing and read back after (`before`/`after`, each a fixed-length list of numbers or null; anything else is refused). The desktop saves fix, time, outcome, before, after and the fresh check's verdict in `ce_fix_records` (created if missing, not a numbered migration, so V2 can still open the database). The page's "How to undo" banner and the report's "To undo" column quote the saved previous value. |
| 4 | First real run on a disposable VM | Owner's run: [ADR-037_VM_RUNBOOK.md](../review/ADR-037_VM_RUNBOOK.md), written for an outside computer-use agent. Before it, CI job `ce-settings-fix-host` runs the same Windows code as the administrator of a throwaway GitHub-hosted runner, from 2 to 5 starting states per fix set with `reg`, `net user` and `secedit`, and compares the values with `reg query`, `net user` and `net accounts`. All 14 states passed on 8 December 2026. For the VM, the owner allowed signed test MSIs of `v3/ce-plus` (9 December 2026): version suffix `-ce-plus-test`, signed with the release key, never published (publishing still accepts `phase/4-beta` only); see RELEASING.md. |
| 5 | Managed PCs get guided steps only | The readiness reader reads, without elevation: the domain join (`NetGetJoinInformation`), a Microsoft Entra ID join (entries under `CloudDomainJoin\JoinInfo`) and an active device-management enrollment (an `Enrollments\{GUID}` with `EnrollmentState` 1, a provider and a user). Any of them makes `CeFixCatalog.Offered` empty, hides the Fix buttons and shows why. When one couldn't be read, the confirmation says PC Steward couldn't tell. The CI standard-user test requires all three reads. |
| 6 | The check and the fix read the same values | `CeFixValues.Read` (desktop, from the check) and the helper's read give the same list per fix: AutoPlay `[HKLM NoDriveTypeAutoRun]`; Guest `[1 disabled / 0 enabled]` of RID 501; lockout `[duration s, window s, threshold]` from `NetUserModalsGet` level 3; UAC `[EnableLUA, ConsentPromptBehaviorAdmin]`. A test pins the fields the desktop reads; the CI host test checks the helper's values against Windows' own tools. |
| 7 | A partial UAC write is Failed | If the second value fails after the first was written, the outcome is Failed and `after` shows what is there now; the banner says which part changed. |
| 8 | Re-verify "Fixed after restart" | The first check after a restart (boot time later than the fix) checks saved "after restart" fixes again and saves the verdict once. |
| 9 | Lockout warning | The confirmation warns that 10 wrong passwords or PINs lock the account, says so more strongly when there seems to be one account, and reminds the owner to keep another administrator when the lockout lasts until an administrator unlocks it. |
| 10 | Lockout fix offered as optional hardening | `CeFixCatalog.For` offers it for a Review result about a lockout that never triggers too, so a later rule change keeps the button. |
| 11 | Leave out owner-only installs | Agreed; unchanged. |

**Questions answered.** (a) If fix 2 of 4 fails, the helper carries on: each fix is independent and each gets its own result (tested in `CeSettingsFixSessionTests`). (b) The confirmation shows the values the desktop's check read and what the same rules would make them. The helper reads again before writing and acts on what it reads; if that differs, the result says so, and the record keeps the helper's values.


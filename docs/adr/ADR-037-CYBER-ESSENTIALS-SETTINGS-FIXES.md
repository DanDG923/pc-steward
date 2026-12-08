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
| Lock accounts after 10 wrong attempts | Threshold is 0 or above 10 | `NetUserModalsSet` level 3: threshold 10; a duration or window of 0 becomes 10 minutes; the window never exceeds the duration | Threshold is already 1 to 10 |
| Turn on UAC | UAC check fails | HKLM `...\Policies\System` `EnableLUA` = 1 when 0, `ConsentPromptBehaviorAdmin` = 5 when 0. Needs a restart | Neither is 0 |

Guided only, with reasons shown in the brief: the built-in Administrator (it may be the owner's sign-in), an administrator daily account (needs a second account first), Windows Update paused or disabled, anti-malware, SmartScreen policy, MFA and the firewall. The firewall is guided in the pilot because the helper is a Native AOT image (ADR-033), so the firewall's COM interface would need source-generated COM and unsafe code in the helper; that is a separate decision.

**Session.** A new helper line `--kind pcsteward-ce-settings-fix --protocol 2 --desktop-pid <n> --pipe <name> --nonce <hex>` (ten arguments, exact order). The entry point selects it after the self-update lines and before the probe. The line carries no fix. The bootstrap connects with Identification impersonation and applies the protocol-2 peer checks through a held peer handle (server PID, fixed desktop path beside the helper, session, SID, trusted same signer). The session reads one frame (30 s), `{"nonce":"…","fixes":[…]}`, accepted only in its canonical bytes with one to four distinct fixes in catalog order. An uncorrelated or malformed request gets no response and changes nothing. Each fix is applied once, in order. The response is `{"nonce":"…","results":[{"fix":"…","outcome":"applied|applied-restart-needed|already-set|failed"}]}`.

**Desktop.** The launch follows ADR-032 revision 2 §6: fixed paths, launch trust, a restricted per-launch pipe, the Desktop-role check of the MSI release install with its binding set held until the helper's exit is observed, the runtime-environment guard, then one `runas` launch. An ADR-022 owner-only install refuses before the prompt, so fixes need the installed, signed PC Steward. The desktop accepts only a response for its own nonce that answers exactly the fixes asked for.

**Confirmation and re-check.** The page offers a Fix button on each failing finding that has a fix, and "Fix N settings" when there are several. A dialog lists each change and how to undo it; Cancel is the default. After the helper answers, PC Steward runs the full readiness check again. `CeFixCatalog.Verify` reports Fixed, Fixed after restart, Still failing (for example, a policy sets it back), Not changed, or Not confirmed (the check couldn't read it). The helper's word alone is never shown as fixed.

## Consequences

- One more elevated entry point in the signed helper, pinned by architecture tests: `CeSettingsFixBoundaryTests` (two fixed HKLM keys, three named values, five netapi32 imports, no process or file access) and the updated launcher, binding and native-port allow-lists.
- On acceptance, AGENTS.md's "Elevation is on demand for an immutable, user-approved update job" gains "or a confirmed Cyber Essentials settings fix (ADR-037)".
- Fix results aren't saved yet. The evidence report (`FR-CE-06`) will decide whether to record them.

## Limits and open questions

- Not yet run on a real PC. The netapi32 structure offsets and the registry writes are exercised only on Windows CI and the owner's PC.
- A domain or MDM policy can set a value back; the fresh check then reports Still failing.
- Should the capability statement list a `Configure/...` operation, so an owner-only install can use fixes too? Left out for the pilot (the self-update session has no operation token either).

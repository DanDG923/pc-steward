# ADR-036 — Cyber Essentials readiness check (V3 step 1)

**Status:** Proposed  
**Date:** 2026-12-08  
**Decision owners:** Product owner and implementation reviewer  
**Related requirements:** `FR-CE-01`, `FR-CE-02`, `FR-CE-03`; brief [V3_CE_PLUS.md](../requirements/V3_CE_PLUS.md)

## Context

The owner wants PC Steward V3 to help prove and remediate Cyber Essentials / CE+ compliance on a Windows 11 PC (owner decisions 2026-12-08). Step 1 must show where the PC stands against the five controls before anything is changed. The product safety boundaries still hold: scanning never requests elevation, PC Steward never installs Windows updates, and AI makes no trust decision.

## Decision drivers

- Read-only and unelevated: checking must be safe to run at any time.
- An unreadable setting must never count as a pass.
- Deterministic, unit-testable rules separate from Windows access and from the UI.
- No new packages, services or network use.

## Options considered

### Option A: run PowerShell cmdlets (`Get-NetFirewallProfile`, `Get-MpComputerStatus`, `Get-LocalUser`)

Simple to write, but it executes a command interpreter (against the AGENTS.md rule on command strings), is slow to start, and depends on module availability. Rejected.

### Option B: native reads in a separate read-only project (chosen)

The firewall's effective policy comes from `INetFwPolicy2` get-properties. Two fixed WMI queries read Security Center products and local accounts. `NetUserModalsGet` reads the lockout threshold, and the registry is opened read-only. Each group is read on its own, under a 20-second limit for the whole read.

## Decision

1. Rules live in `PCSteward.Domain` (`CeReadinessRules`, `CeWindowsLifecycle`). They're pure functions of `CeDeviceFacts` and the current time. Outcomes are Pass, Fail, Review and Unknown. Missing facts give Unknown, never Pass.
2. Windows reads live in a new project, `PCSteward.Readiness.Windows`, which references only Application. `ReadinessReaderBoundaryTests` restricts it to two P/Invokes (`NetUserModalsGet`, `NetApiBufferFree`), two ProgIDs (`HNetCfg.FwPolicy2`, `WbemScripting.SWbemLocator`), get-property late binding, one `ExecQuery` call site with two fixed queries, and read-only registry opens. No writes, processes, files or network. The scheduled host, elevated helper and execution layer never reference it.
3. The Desktop shows a **Cyber Essentials** navigation item straight after Home. The page reads settings when first opened and when the owner presses "Check again". Results stay in memory only, and step 1 adds no schema change.
4. The page gives Windows' own steps for each fix. Changing settings is step 3 (`FR-CE-05`), which will need its own ADR because it uses the elevated helper.
5. "App updates are installed" uses the ready-update count from the latest saved check, as Home counts it, and is Unknown when update checks are off or have never run. Waiting updates are Review until the 14-day clock (`FR-CE-04`) can tell their age.

## Consequences

### Positive

- The owner can see the PC's readiness at a glance, and nothing can be changed by looking.
- The rules are covered by unit tests, and a CI smoke test proves Windows accepts every read as a standard user.

### Negative / trade-offs

- Security Center `productState` decoding isn't documented by Microsoft. Windows Server and machines without Security Center show the malware checks as Unknown.
- SmartScreen's per-user Edge setting isn't read, so web protection is Review unless a policy turns it off.
- The Windows lifecycle table is compiled in and must be updated for each feature update.
- The navigation pane has nine items.

## Amendment 1 — 14-day update clock and end-of-support list (2026-12-08, `FR-CE-04`)

**Status:** Proposed

1. A new table, `ce_update_first_seen(source_id, package_id, first_seen_at, first_seen_version)`, holds when PC Steward first saw an update offered for each package. `SaveSourceSnapshotAsync` maintains it in the same transaction as the cache, using `CePatchClock.IsOutstanding`. The previous check's date is used if that check already offered an update. Rows are removed when a check no longer offers one. Clear source metadata deletes the table's rows.
2. The table is created with `CREATE TABLE IF NOT EXISTS` and is **not** a numbered migration. `MaximumSchemaVersion` stays 18. A V2 build refuses any database newer than its own schema, so numbering this table would stop the owner going back to V2 on the same PC. V2 ignores the table, and the reader falls back to the source's last check for any waiting update without a row.
3. Every waiting update is held to 14 days, because WinGet gives no severity and the scheme counts a missing severity as critical. Past 14 days fails the "App updates are installed" check. The scheduled check's notification counts updates past the limit and in its last 3 days, and past the limit makes the result "Attention required". The scheduled host only reads the table, and a read failure never fails the check.
4. Unsupported software is matched against `CeEndOfLifeCatalog`, a compiled, dated list. A match fails. No match is Review, never Pass.

**Trade-off:** the clock counts from first seen, not from release. The page says so, and scheduled checks keep the gap small.

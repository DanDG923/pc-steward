# Read-only CE+ evidence pilot: intake and decision contract

Design proposal only. Use the invented examples below for tabletop testing. The existing spike accepts synthetic normalized JSON, not these source exports. Do not send it production exports. This pilot assesses evidence quality for a subset of Windows application patching, not the CE+ assessment or any other control.

## 1. Approve the scope before requesting exports

| Owner | Provides or confirms |
|---|---|
| Assessment scope owner | Dated, approved roster of all endpoints in the pilot cohort, plus inclusion rules and documented exceptions. Record separate scope for the overall assessment. |
| Endpoint/inventory owner | Device crosswalk, enrolled policy and collection coverage; exact software observations and the limits of each detector. |
| Vulnerability management owner | Qualys coverage and exact QID mapping, filters, authentication or agent health, independent proof and gaps. |
| Patch owner | Vendor advisory, edition/channel/architecture applicability, release dates, approved verification method, and any supersedence. |
| Independent evidence reviewer | Verifies sample decisions and omissions against originals; records disputes without silently rewriting source observations. |

Keep non-reporting and offline devices in the denominator. Report excluded devices with owner, reason and effective date; do not exclude failures retroactively. The scope owner assigns a stable pseudonymous ID and keeps a time-bounded, one-to-one crosswalk to each source ID. Never match by hostname, IP, display name, or a best guess. Preserve distinct installations (machine, per-user and bundled/portable where applicable); use a pseudonymous installation key, not a user's name or path. Stop and reconcile ambiguous joins, duplicate IDs, or a detected installation outside the declared roster. Treat a replacement device as a different identity. Until scope churn is supported, split cohorts or report explicit gaps rather than carrying history over.

## 2. Require a manifest and explicit source limits

Every export declares schema version, source/report type, owner/approver, scope and version, collection UTC window, export UTC time, filters and pagination, expected and actual row counts, snapshot ID and exact-file SHA-256. Record authentication/visibility/assignment gaps and which installation classes are not observable. Verify page completeness; matching a claimed row count alone does not prove coverage. Hashes identify bytes, not origin or truth. [Intune App inventory](https://learn.microsoft.com/en-us/intune/app-management/deployment/enhanced-app-inventory) depends on assigned collection policy and observes specified app/registry sources. [Discovered apps](https://learn.microsoft.com/en-us/intune/app-management/discovered-apps) has its own refresh cadence. Do not equate an app assignment, successful update job, latest device sync or inventory export time with an observed fixed installation. Set and document per-source freshness limits with the owners before the pilot; the spike's seven-day cap is a demo assumption, not CE+ policy or an endorsement of relying on week-old evidence.

| Dataset | Minimum row-level evidence |
|---|---|
| Scope roster and crosswalk | Pseudonymous device and installation keys; signed-off in-scope dates; valid-from/to source-alias mapping; publisher, product, edition/channel, architecture and install context. |
| Inventory | Source device and install key; exact version and observation UTC time; detector and provenance; completeness/visibility status for that class of installs. A verified removal needs an explicit post-removal check that covers the specific copy, not a missing app row. |
| Scanner | Source host, observation UTC time and precise check-to-advisory mapping; coverage and authentication/agent status; raw QID, lifecycle and detection outcome kept separate; copy attribution only if supported by check evidence. A host-level result stays host-level. |
| Vendor catalogue | Traceable advisory and revisions; identifiers and supported versions; vendor severity and CVSS v3 base score if published; first applicable vendor-approved fix release and minimal fixed version/condition; current approved fix and documented supersedence; source URL and review date. |
| Decisions | Scope, advisory and installation keys; time of assessment, rule/schema version, source manifest and evidence references; current exposure, deadline status, unresolved owner and next review. |

Qualys [Host Detection List](https://docs.qualys.com/en/vm/qweb-all-api/mergedProjects/qapi-assets/host_lists/host_detection.htm) omits Fixed by default. Specify status filters and record them, but neither including Fixed nor returning zero rows proves the exact installation was checked. Qualys also [documents visibility-dependent Fixed/Reopened transitions](https://docs.qualys.com/en/vm/10.38.2.0/knowledgebase/qids_created.htm). Review the check logic/mapping with the scanner owner and preserve unassigned scanner findings separately; a positive plausibly affecting the device blocks device closure until attributed or resolved. Keep the source snapshots separate. If they derive from the same underlying detector, do not call them independent.

## 3. Make the decision reproducible

1. Classify qualifying fixes under the [NCSC v3.3 rules](https://www.ncsc.gov.uk/files/cyber-essentials-requirements-for-it-infrastructure-v3-3.pdf#page=18): high/critical vendor rating, CVSS v3 base score at least 7, or vendor fixes with no severity details. Record first applicable vendor availability and compute the 14-day deadline; deployment rings, scan dates, and superseding fixes do not reset it. Where public release scope or precision is unclear, record the source precision and seek a reviewer decision rather than inventing a timestamp or marking a pass. Handle unsupported software and no-available-fix cases separately; record owner/action, do not treat either as verified.
2. Evaluate current status separately from timeliness. **Open**: trusted exact current vulnerable-version/detection evidence. **Verified**: fresh exact independently corroborated fixed version plus at-or-after corroboration for the specific advisory/copy. An explicitly verified removal is a future proof method, not implemented in this spike. **Unknown**: stale, missing, incomplete, non-attributable or inconsistent evidence not sufficient for either definitive status. Keep contradictions visible; a reliable positive keeps the applicable target open even if other coverage is lacking.
3. Roll up by device only after reviewing every applicable installation: any open is open, otherwise any unknown is unknown, otherwise verified. Report separate counts for devices, installations, unmapped findings and scope gaps. An out-of-scope or not-applicable disposition needs a reason and evidence. Report verified by deadline, exposure observed at/after deadline, and timing unproven separately. Later clean evidence cannot prove an earlier install date, and later exposure does not erase prior verification.
4. Each open/unknown row gets an owner, evidence request and next review date. Use [IASME assessment change guidance](https://iasme.co.uk/articles/important-update-changes-to-cyber-essentials-for-april-2026) for the separate sampled-assessment/retest workflow. Do not market this as an assessment result.

## 4. Run a two-source tabletop with intentionally bad evidence

Fictitious map: LAB-1…LAB-6; separately invented source aliases. Product Example Reader 8.4 x64 stable, advisory EXAMPLE-01, check DEMO-100, first applicable 8.4.3 on 1 Oct 09:00 UTC, superseded by 8.4.4 on 20 Oct 09:00 UTC. Use 15 Oct 09:00 UTC as the demo deadline and 22 Oct 12:00 UTC as the current snapshot. All exact checks below are after the inventory observation unless indicated.

| Device | Example evidence | Expected decision |
|---|---|---|
| LAB-1 | Machine 8.4.4 at 22 Oct 09:00; exact independent complete check clear at 10:00; no earlier evidence. | Verified now; timely outcome unproven. |
| LAB-2 | Same machine evidence as LAB-1, but a per-user copy is 8.4.2. | Machine verified; per-user and device open. |
| LAB-3 | Scanner Fixed after losing registry visibility; earlier inventory observation stale. | Unknown now; raw Fixed retained but not accepted. |
| LAB-4 | Offline, included in roster, absent from both exports. | Unknown; not removed from denominator. |
| LAB-5 | Both sources verified 8.4.3 on 10 Oct; exact vulnerable copy independently re-observed on 22 Oct. | Open now, verified by deadline historically; later exposure recorded. |
| LAB-6 | Inventory 8.4.4; host-level clear check cannot distinguish two copies. | Unknown until correct installation-level proof. |

Expected current device summary: **6 scoped / 1 verified / 2 open / 3 unknown**. Inject a conflicting alias, a missing export page, a missing observation timestamp and a late/newly enrolled device. No mutation may turn an unknown/open item into verified: reject the batch for identity conflicts; for incomplete evidence, suppress affected closure and preserve reliable positives; for enrolment changes, preserve the applicable scope snapshot and review separately.

## Before handling any non-synthetic data

Obtain explicit permission and a named scope/data owner; use an approved location, minimal pseudonymous fields, local read-only offline processing and bounded retention. Do not pull tokens or credentials, send data outside the approved location, or run scans or fixes. Avoid including names, serials, customer labels, raw paths or process payloads in examples or the repo. Require the reviewer to reproduce all six dispositions plus refusal cases independently. A production pilot is only ready when both source owners can prove coverage and attribution for the proposed sample and agree how to handle unknowns. If they cannot, narrow the claim or add an approved independent evidence source rather than lowering the threshold.

### Standalone fictional package preflight

Run `pwsh -NoProfile -File ./Get-PilotIntakePreflight.ps1 -PackagePath <local-directory> -ScopeId scope-01` from this directory. The package contains exactly one manifest and four JSON snapshots named for their roles (roster, inventory, scanner and vendor). The companion `Test-PilotIntakePreflight.ps1` builds a complete fictional example in a disposable directory. Each snapshot declares its role, scope, observation UTC and rows. The roster contains unique pseudonymous device IDs. The manifest binds each file's exact bytes and row count to its role and declares the common UTC window, coverage and known gaps.

READY (exit 0) means the declared package passed structural checks. INCOMPLETE (2) identifies roles with declared coverage gaps. BLOCKED (1) identifies an invalid or missing input. Hashes do not prove provenance or completeness. This preflight checks snapshot metadata and roster identity only; application observations and patch decisions require separate review.

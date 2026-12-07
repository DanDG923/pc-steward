# CE+ patch evidence prototype

Synthetic, read-only spike, separate from the packaged PC Steward app. It reconciles one fictitious high-risk advisory and one application channel against mock inventory and scanner observations for declared device/installation pairs. It does not scan, remediate, read a real Qualys export, call services, elevate, write a report file, or certify anything. Do not supply employer data.

## Start with the offline reviewer walkthrough

```powershell
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Show-CEPlusWalkthrough.ps1
```

This requires no input files beyond the shipped fictional fixture, no network or credentials, and no live scanner or installations. It prepares temporary synthetic snapshots and deletes only its own temporary directory. See [what to look for and what the demo cannot validate](./REVIEW.md).

## Run

PowerShell 7.5+, no modules required. From the repository root:

```powershell
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Get-PatchEvidence.ps1 -FixturePath ./spikes/ce-plus-patch-evidence/ten-devices.json
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-PatchEvidence.ps1
```

Expected summary: **10 scoped, 8 verified, 1 unknown, 1 open**. Device 09 lacks evidence; on device 10 the fixed machine installation does not clear the vulnerable per-user copy. Output is JSON on standard output. The fixture digest identifies exactly which bytes were evaluated, not who supplied them or whether they are genuine.

## Evidence contract

- **CE-POC-01:** The declared fixture roster is the denominator, not the set of successful scans. Each listed installation must have its own observations. Schema errors, device rows declared without instances, and duplicate IDs/properties fail the entire import; no partial green report. An unseen device not declared in the fixture cannot be inferred.
- **CE-POC-02:** A current positive scanner result for the exact check, or a current known vulnerable version with complete inventory coverage, keeps the instance open. To verify it, both a fixed version and a subsequent or simultaneous complete, same-instance scanner result explicitly reporting no detection for that exact check must be within the seven-day demo freshness window. Missing, stale, incomplete or incomparable evidence cannot clear it. An open instance takes priority over an unknown one in the device summary; instance rows remain visible.
- **CE-POC-03:** The prototype computes a deadline 14 days after the fixed release timestamp. Current verification is separate from timeliness: a verified result observed after the deadline does not prove a late installation or an on-time one. The prototype shows affirmative on-time evidence only when qualification is observed by the deadline, and flags exposure actually observed at or after the deadline from either complete source, even when that observation is too old to establish current status. This single-snapshot command does not read historical scans, handle supersedence, or evaluate unsupported products or real vendor severity.

The fixture uses invented IDs, versions and observations in a deliberately small JSON schema, not a scanner-native export. No claims are made about evidence authenticity, complete estate discovery, another CE+ control, or actual audit results. A later real-data pilot would need authoritative scope/identity, trusted source mapping, advisory and supersedence rules, independent scan coverage, review by the control owner, and approved handling of the evidence. See the [NCSC security update requirements](https://www.ncsc.gov.uk/files/cyber-essentials-requirements-for-it-infrastructure-v3-3.pdf#page=18) and [IASME assessment changes](https://iasme.co.uk/articles/important-update-changes-to-cyber-essentials-for-april-2026).

## Reconcile separate synthetic sources

The second fixture tests an explicit crosswalk for a roster, **separate** inventory and detection streams, and a small vendor catalogue. It is a fabricated normalized contract, not a parser for real Intune or Qualys exports and not a statement that they supply these fields.

```powershell
$spike = './spikes/ce-plus-patch-evidence'
$joined = & "$spike/ConvertTo-PatchEvidenceFixture.ps1" -SourcePath "$spike/ten-device-sources.json" |
    ConvertFrom-Json -DateKind String
$joined.sourceSha256 # Source bytes, not proof of provenance or authenticity
$joined.diagnostics
$joined.currentFix
& "$spike/Get-PatchEvidence.ps1" -FixtureJson (ConvertTo-Json -InputObject $joined.fixture -Compress -Depth 12)
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-SourceReconciliation.ps1
```

- **CE-POC-04:** Join only through the roster's explicit scanner and inventory IDs and exact installation, architecture and channel. No hostname/IP or version guess. Preserve offline and unmatched scope. Refuse the report when an in-scope source observation reveals an exact target installation missing from a known device’s roster, rather than dropping the row and clearing that device. A missing record, partial export or Fixed-excluding batch never becomes a negative scanner observation. An exact positive result from a complete individual check still blocks closure in a partial export. An unreliable individual check is flagged for review and cannot clear the installation. `observedAt` is the actual time the scoped check ran, not the export or processing time.
- **CE-POC-05:** The first applicable fix controls the deadline and minimum fixed version. Declare `catalogue.currentFix: null` only when the first applicable fix remains the available action and no successor is declared; do not omit the property. The normalized `currentFix` then refers to the first fix with `supersedes: null`. A declared successor needs an explicit supersedence link and must already be published at the report time. Missing precision or invalid links are refused, not inferred. This fixture uses trusted *synthetic* catalogue assertions, not live vendor attestation.
- **CE-POC-06:** Feed normalized data to the existing evidence evaluator without a temporary intermediate file. Check the original and normalization fixtures independently in the spike workflow, without touching the app CI configuration or publishing artefacts.

[Qualys documents](https://docs.qualys.com/en/vm/qweb-all-api/mergedProjects/qapi-assets/host_lists/host_detection.htm) that Host Detection List omits Fixed by default. [Intune documents](https://learn.microsoft.com/en-us/intune/app-management/deployment/enhanced-app-inventory) its collection policy and inventory sources. Treat the real product's timestamps, coverage and support for exact installation identity as a future validation problem. A native host-level Fixed row alone would not justify clearing an individual user or machine copy.

## Replay synthetic observations over time

```powershell
& "$spike/Get-PatchEvidenceHistory.ps1" -SourcePaths @('./snapshot-1.json', './snapshot-2.json')
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-PatchEvidenceHistory.ps1
```

The test constructs fictitious snapshots from the supplied fixture. The command takes 2–16 normalized source snapshots in strictly increasing report order, each using the same installation roster, source aliases and first applicable fix. Exact observation replays are accepted without pretending their timestamps changed. Older source observations and conflicting data at one observation timestamp fail the complete report. The window does not reconstruct unobserved intervals or support changes in scope.

- **CE-POC-07:** Preserve scanner-reported status, coverage, and timestamp separately from verification. A reported `Fixed` without a qualifying pair is flagged, not promoted. `ReOpened` is only a *verified* reopening if independent evidence previously established verified closure and exposure is now observed. An intervening unknown does not erase that history.
- **CE-POC-08:** Keep the latest summary separate from earlier observations and the last definitive status. Never fill a current gap with a previous pass. Historical on-time verification and later exposure may both be true. Snapshot hashes bind the exact inputs, not authenticity. No writes, ingestion from real scanners, or actual compliance determination.

See [Qualys’s note on detection status changing when registry access is lost or restored](https://docs.qualys.com/en/vm/10.38.2.0/knowledgebase/qids_created.htm). A scanner lifecycle label is not evidence that a patch was installed, removed or rolled back.

## Plan a read-only evidence pilot

See the [pilot intake and decision contract](./PILOT-INTAKE.md) for proposed scope ownership, export requirements, and a fictitious tabletop. Do not supply production data to this spike.

## Review scope changes without merging patch histories

```powershell
& "$spike/Get-PatchScopeLedger.ps1" -SourcePaths @('./snapshot-1.json', './snapshot-2.json') -Transitions @(
    'demo-device-01|exit|2026-11-19T09:00:00Z|retired|DEMO-APP-0001|demo-scope-owner'
    'demo-device-03|enter|2026-11-19T09:00:00Z|enrolled|DEMO-APP-0002|demo-scope-owner'
)
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-PatchScopeLedger.ps1
```

- **CE-POC-09:** Every roster difference requires exactly one typed synthetic assertion effective after the preceding snapshot and no later than the current one. The earlier roster, statuses and input digest remain unchanged. The fixture can assert who approved a change but neither authenticates that person nor verifies real permission. The first snapshot is a declared baseline, not proof of its enrollment history.
- **CE-POC-10:** A re-enrolled device starts a separate episode and cannot use an observation predating that entry. A continuing device must keep the same declared installation keys and aliases; an alias cannot move between devices, even after an exit. Missing evidence leaves in-scope endpoints unknown. Unknown aliases, unsupported changes within an interval, contradictions and unused assertions refuse the ledger.
- This report keeps per-snapshot and per-episode evidence; it does not merge histories, infer changes between observations, or reset an advisory deadline. An exit is never a patch, and an empty current roster or installation-level scope edits are not supported. The existing fixed-scope history command is unchanged.

## Review next patch actions without executing anything

```powershell
& "$spike/Get-PatchReviewQueue.ps1" -SourcePath "$spike/ten-device-sources.json"
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-PatchReviewQueue.ps1
```

**CE-POC-11.** Order one fictitious advisory's exact installation rows by current open exposure, missing evidence, then already verified. Propose the exact first fix or documented successor only on fresh independently evaluated affected-version evidence for a machine copy; emit an applicability-review item for per-user context or an open scanner finding without an affected version. The original deadline and observations remain separate from the proposed action. The queue includes no package, deployment instruction, approval or executable plan. The synthetic catalogue assumes a supported application and a known fix; it cannot ingest unsupported products, production advisories or arbitrary package sources. A real plan would require separate vendor and change-control verification.

## Reconcile evidence after an asserted change

```powershell
& "$spike/Get-PostPatchProof.ps1" -BeforePath './before.json' -AfterPath './after.json' `
    -Device 'demo-device-01' -AssertedChangeAt '2026-11-23T09:00:00Z'
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-PostPatchProof.ps1
```

**CE-POC-12.** Compare two fictional fixed-roster snapshots around an asserted change time. Rebuild the selected machine's proposal from the before snapshot; bind both inputs by hash and retain the first-fix deadline. The proof requires a comparable complete version observation strictly after the asserted time, at least the version proposed, and a fresh same-advisory check at or after that observation. Post-change evidence of exposure overrides closure. A version meeting the advisory's first fix but below the proposal may clear the advisory without verifying the proposed result. A claim or installer report, a filtered Fixed row, a pre-change scan, and a source identity change cannot verify a result. This is observation, not proof that a particular job caused the install, or that no unseen re-enrolment occurred between snapshots; only use the fixed-scope comparison when identity continuity is independently established.

## Compare declared advisories for one demo product

```powershell
& "$spike/Get-PatchAdvisoryPortfolio.ps1" -SourcePaths @('./check-a.json', './check-b.json')
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-PatchAdvisoryPortfolio.ps1
```

**CE-POC-13.** Compare 1–8 fictitious advisories (`DEMO-001` through `DEMO-008`) for the same demo browser, at one assessment time, using the same declared installations and source aliases. Count devices once and retain a separate row per advisory and installation. Order open exposure before unknown coverage, then by each original deadline. Report the earliest unresolved deadline separately. Never use a clean check from one advisory to clear another, or use another snapshot to fill missing inventory. Reject contradictory inventory, duplicate advisory IDs, alias drift and conflicting fix IDs; keep proposed actions separate. This is evidence for only the supplied advisory set, not proof that the set is exhaustive or that the estate is fully patched.

## Require the planned advisory set before reporting totals

```powershell
$expected = @{
    AssessmentId = 'DEMO-ASSESS-001'
    ExpectedAsOf = '2026-11-22T12:00:00Z'
    ExpectedScopeSha256 = '695510fcfcc3ce454ca2475f959f6516d2836fdd41335842178bc7a3cd5323f1'
    ExpectedAdvisoryIds = @('DEMO-001', 'DEMO-002')
    SourcePaths = @('./check-a.json', './check-b.json')
}
& "$spike/Get-PatchAssessmentEnvelope.ps1" @expected
pwsh -NoProfile -File ./spikes/ce-plus-patch-evidence/Test-PatchAssessmentEnvelope.ps1
```

**CE-POC-14.** Commit to the expected advisory IDs, assessment timestamp and approved roster before reviewing evidence. Derive the scope fingerprint from an independently reviewed demo roster, not from whatever subset arrived: ordinal-sort the exact `device/installation/scan-alias/inventory-alias/architecture/channel` strings, join with `|` without a terminal newline, and hash the UTF-8 bytes with SHA-256. The example digest identifies the existing ten-device roster. When any expected advisory source is missing, withhold aggregate totals and show the missing IDs, source fingerprints and known open rows from the supplied sources. Reject extra or duplicate IDs and unmatched date or scope. “All expected sources supplied” is a check of the caller's declaration, not proof of scanner coverage or of a complete fleet/advisory universe. This does not authenticate an approver.

## Explicit single-application pilot profile (fictional inputs)

From this directory, with PowerShell 7.5 or later:

```powershell
./Get-PatchEvidence.ps1 -ProfilePath ./example-pilot-profile.json -SourcePath ./example-pilot-sources.json
```

The independent profile selects one publisher, product, channel and architecture. Each catalogue entry, declared copy and observation must state that identity exactly. The source roster declares the device/copy obligations, including non-reporting devices. The fictional example expects one verified machine copy and one unknown device. This entry point supports a single normalised snapshot with the existing synthetic ID, version and copy formats. It does not import native exports or establish source authenticity.

# CE+ patch evidence prototype

Synthetic, read-only spike, separate from the packaged PC Steward app. It reconciles one fictitious high-risk advisory and one application channel against mock inventory and scanner observations for declared device/installation pairs. It does not scan, remediate, read a real Qualys export, call services, elevate, write a report file, or certify anything. Do not supply employer data.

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
- **CE-POC-03:** The prototype computes a deadline 14 days after the fixed release timestamp. Current verification is separate from timeliness: a verified result observed after the deadline does not prove a late installation or an on-time one. The prototype shows affirmative on-time evidence only when qualification is observed by the deadline, and flags exposure actually observed at or after the deadline from either complete source, even when that observation is too old to establish current status. It does not preserve historical scans or handle supersedence, unsupported products, or vendor severity real-world mapping.

The fixture uses invented IDs, versions and observations in a deliberately small JSON schema, not a scanner-native export. No claims are made about evidence authenticity, complete estate discovery, another CE+ control, or actual audit results. A later real-data pilot would need authoritative scope/identity, trusted source mapping, advisory and supersedence rules, independent scan coverage, review by the control owner, and approved handling of the evidence. See the [NCSC security update requirements](https://www.ncsc.gov.uk/files/cyber-essentials-requirements-for-it-infrastructure-v3-3.pdf#page=18) and [IASME assessment changes](https://iasme.co.uk/articles/important-update-changes-to-cyber-essentials-for-april-2026).

# CE+ patch-evidence walkthrough for reviewers

From the repository root, run the README's first PowerShell command on Windows or Linux. It uses fictional data only and prints JSON; it doesn't communicate with endpoints, apply updates or change PC Steward.

| Output | Expected result | What to challenge |
|---|---|---|
| `changeExample` | A fresh version of the exact machine copy and a later advisory check agree. The 15 November deadline and earlier exposure after that deadline are retained. | Would your independent check actually observe that copy? An update job claiming success is not proof. |
| `missingAdvisoryExample` | `DEMO-002` missing; totals are withheld and the known open row is retained. | Could a missing, filtered or itself incomplete report be mistaken for a clean check? |
| `allSourcesExample` | Ten devices: eight verified, one unknown and one open; 22 independent obligations. The open device still has an affected user copy. | Are all device and installation classes enumerated, including offline devices, unmanaged copies and bundled software? |

Read the frozen scope rules in the [README](./README.md) first, then the [pilot intake proposal](./PILOT-INTAKE.md). Use the suite tests to see results under bad inputs (stale observations, changed aliases, missing reports and contradictory versions). The demonstration covers one known demo product and a declared set of advisories. It does not establish comprehensive coverage, real-world patch provenance or any CE+ outcome.

## Threshold for the first real pilot

1. Before obtaining or moving data, secure explicit permission from the data and scope owners and agree the assessor-facing evidence boundary. Nominate an independent reviewer. Keep any approved evidence in its authorised environment.
2. Start with one Windows app; select sample devices with a standard machine install, per-user or bundled copy where applicable, and one non-reporting device. Agree each source's observations, coverage and release-date authority before ingesting anything.
3. Ask the reviewer to reproduce the decision for each exact installation and to confirm missing coverage stays unknown. Stop the pilot if scope, source attribution, data lineage or version/fix evidence cannot be verified. Do not change endpoints based on the demo. Any later installation/deployment would be a separate owner-approved effort.

This is a suggested review sequence, not a merge sequence, assessor endorsement, or approval to begin.

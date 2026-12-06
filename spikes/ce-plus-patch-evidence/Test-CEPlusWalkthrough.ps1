#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$walkthrough = Join-Path $PSScriptRoot 'Show-CEPlusWalkthrough.ps1'
$result = & $walkthrough | ConvertFrom-Json -DateKind String

function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}

Assert-Equal $result.scope 'shipped-fictional-fixtures-only' 'Explicit fictional scope'
Assert-Equal $result.changeExample.selectedFix 'DEMO-FIX-002' 'Chosen successor identity'
Assert-Equal $result.changeExample.firstFixDueAt '2026-11-15T10:00:00Z' 'Unchanged original deadline'
Assert-Equal $result.changeExample.proof 'post-change-version-and-check-verified' 'Independent post-change observations'
Assert-Equal $result.changeExample.earlierExposureAfterDeadline $true 'Later verification does not erase the overdue exposure'
Assert-Equal $result.changeExample.causalAttribution 'not-established' 'No installer attribution'
Assert-Equal $result.missingAdvisoryExample.coverage 'withheld-missing-expected-sources' 'Withhold incomplete totals'
Assert-Equal $result.missingAdvisoryExample.missingAdvisoryIds[0] 'DEMO-002' 'Name withheld source'
Assert-Equal $result.missingAdvisoryExample.deviceSummary $null 'No green count on omission'
Assert-Equal $result.missingAdvisoryExample.retainedOpenRows 1 'Keep supplied open evidence'
Assert-Equal $result.allSourcesExample.deviceSummary.scoped 10 'Do not double-count devices'
Assert-Equal $result.allSourcesExample.deviceSummary.verified 8 'Quieter device status does not mean full coverage'
Assert-Equal $result.allSourcesExample.deviceSummary.unknown 1 'Source missing for one device'
Assert-Equal $result.allSourcesExample.deviceSummary.open 1 'Per-user copy is still affected'
Assert-Equal $result.allSourcesExample.obligationSummary.total 22 'Keep both advisory obligations per installation'

'CE+ reviewer walkthrough: complete, incomplete and post-change scenarios passed.'

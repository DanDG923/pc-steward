#Requires -Version 7.5
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-ce-demo-')

function Read-DemoSnapshot {
    ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
}
function Write-DemoSnapshot($Data, [string] $Name) {
    $path = Join-Path $temp.FullName $Name
    [IO.File]::WriteAllText($path, (ConvertTo-Json -InputObject $Data -Depth 14 -Compress))
    $path
}
function Find-ExactRow($Rows, [string] $Key, [string] $Alias) {
    $selected = @($Rows | Where-Object { $_[$Key] -ceq $Alias -and $_.instanceId -ceq 'machine' })
    if ($selected.Count -ne 1) { throw 'Demo fixture must contain one exact example row.' }
    $selected[0]
}

try {
    $device = 'demo-device-01'
    $before = Read-DemoSnapshot
    (Find-ExactRow $before.inventory 'inventoryId' 'demo-inv-01').version = '1.9.0.0'
    (Find-ExactRow $before.detections 'scanId' 'demo-scan-01').status = 'Active'
    $beforePath = Write-DemoSnapshot $before 'before.json'

    $after = Read-DemoSnapshot
    $after.asOf = '2026-11-23T12:00:00Z'
    $inv = Find-ExactRow $after.inventory 'inventoryId' 'demo-inv-01'
    $inv.version = $after.catalogue.currentFix.fixedVersion
    $inv.observedAt = '2026-11-23T10:00:00Z'
    $scan = Find-ExactRow $after.detections 'scanId' 'demo-scan-01'
    $scan.status = 'Fixed'
    $scan.observedAt = '2026-11-23T11:00:00Z'
    $afterPath = Write-DemoSnapshot $after 'after.json'

    $proofArgs = @{ BeforePath = $beforePath; AfterPath = $afterPath; Device = $device
        AssertedChangeAt = '2026-11-23T09:00:00Z' }
    $proof = & (Join-Path $PSScriptRoot 'Get-PostPatchProof.ps1') @proofArgs |
        ConvertFrom-Json -AsHashtable -DateKind String

    # Deliberately withhold a second independent advisory source, then supply the fictional file.
    $assess = Join-Path $PSScriptRoot 'Get-PatchAssessmentEnvelope.ps1'
    $assessArgs = @{
        AssessmentId = 'DEMO-ASSESS-001'
        ExpectedAsOf = '2026-11-23T12:00:00Z'
        ExpectedScopeSha256 = '695510fcfcc3ce454ca2475f959f6516d2836fdd41335842178bc7a3cd5323f1'
        ExpectedAdvisoryIds = @('DEMO-001', 'DEMO-002')
        SourcePaths = @($afterPath)
    }
    $withheld = & $assess @assessArgs | ConvertFrom-Json -AsHashtable -DateKind String
    $after.catalogue.id = 'DEMO-002'
    foreach ($row in $after.detections) { $row.checkId = 'DEMO-002' }
    $assessArgs.SourcePaths = @($afterPath, (Write-DemoSnapshot $after 'second-advisory.json'))
    $complete = & $assess @assessArgs | ConvertFrom-Json -AsHashtable -DateKind String

    [ordered]@{
        schema = 'pcst-synthetic-review-walkthrough-v1'; scope = 'shipped-fictional-fixtures-only'
        changeExample = [ordered]@{
            device = $device; installation = $proof.installation
            selectedFix = $proof.proposedFix.id; selectedVersion = $proof.proposedFix.version
            firstFixDueAt = $proof.firstFixDueAt; proof = $proof.disposition
            earlierExposureAfterDeadline = $proof.historicallyObservedAffectedAtOrAfterDeadline
            causalAttribution = $proof.causalAttribution
        }
        missingAdvisoryExample = [ordered]@{
            coverage = $withheld.coverage; missingAdvisoryIds = $withheld.missingAdvisoryIds
            deviceSummary = $withheld.deviceSummary; retainedOpenRows = $withheld.openEvidenceFromSuppliedSources.Count
        }
        allSourcesExample = [ordered]@{
            coverage = $complete.coverage; deviceSummary = $complete.deviceSummary
            obligationSummary = $complete.obligationSummary
        }
    } | ConvertTo-Json -Depth 10
} finally {
    $temp.Delete($true)
}


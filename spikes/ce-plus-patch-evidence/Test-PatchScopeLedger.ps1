#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$ledger = Join-Path $PSScriptRoot 'Get-PatchScopeLedger.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-scope-test-')

function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}
function New-Snapshot([string] $Day, [int[]] $Roster, [switch] $WithEvidence, [switch] $Affected) {
    $data = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
    $data.roster = @($data.roster[$Roster])
    $data.asOf = "2026-11-${Day}T12:00:00Z"
    $data.catalogue.currentFix.releasedAt = '2026-11-07T10:00:00Z'
    $data.inventory = @()
    $data.detections = @()
    if ($WithEvidence) {
        foreach ($r in $data.roster) {
            $data.inventory += [ordered]@{ inventoryId = $r.inventoryId; instanceId = 'machine'; architecture = 'x64'
                channel = 'stable'; observedAt = "2026-11-${Day}T10:00:00Z"; coverage = 'complete'
                version = if ($Affected) { '1.9.0.0' } else { '2.0.0.0' } }
            $data.detections += [ordered]@{ scanId = $r.scanId; instanceId = 'machine'; architecture = 'x64'
                channel = 'stable'; observedAt = "2026-11-${Day}T11:00:00Z"; coverage = 'complete'
                checkId = $data.catalogue.id; status = if ($Affected) { 'Active' } else { 'Fixed' } }
        }
    }
    $data
}
function Invoke-Ledger($Snapshots, [string[]] $Changes = @()) {
    $paths = @(
        for ($i = 0; $i -lt $Snapshots.Count; $i++) {
            $path = Join-Path $temp.FullName "$i.json"
            [IO.File]::WriteAllText($path, (ConvertTo-Json -InputObject $Snapshots[$i] -Depth 14))
            $path
        }
    )
    & $ledger -SourcePaths $paths -Transitions $Changes | ConvertFrom-Json -DateKind String
}
function Assert-Rejected($Snapshots, [string[]] $Changes, [string] $Reason) {
    try { Invoke-Ledger $Snapshots $Changes | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason."
}

try {
    $initial = New-Snapshot '18' @(0, 1) -WithEvidence -Affected
    $later = New-Snapshot '19' @(1, 2)
    $return = New-Snapshot '20' @(0, 1, 2)
    $out = 'demo-device-01|exit|2026-11-19T09:00:00Z|retired|DEMO-APP-0001|demo-scope-owner'
    $enrol = 'demo-device-03|enter|2026-11-19T09:00:00Z|enrolled|DEMO-APP-0002|demo-scope-owner'
    $reenter = 'demo-device-01|enter|2026-11-20T09:00:00Z|re-enrolled|DEMO-APP-0003|demo-scope-owner'
    $report = Invoke-Ledger @($initial, $later, $return) @($out, $enrol, $reenter)
    Assert-Equal $report.snapshots[0].summary.open 2 'Past exposure is preserved'
    Assert-Equal $report.snapshots[1].summary.scoped 2 'Exit only changes subsequent scope'
    Assert-Equal $report.currentSummary.unknown 3 'Offline, new and re-enrolled devices stay unknown without proof'
    Assert-Equal $report.episodes.Count 4 'Re-enrolment creates a new episode'
    $deviceOne = @($report.episodes | Where-Object { $_.device -ceq 'demo-device-01' })
    Assert-Equal $deviceOne[0].exit.approvalId 'DEMO-APP-0001' 'Exit proof retained'
    Assert-Equal $deviceOne[1].observations[0].status 'unknown' 'Historical episode is not carried'
    Assert-Equal $report.snapshots[0].sourceSha256 (Get-FileHash -LiteralPath (Join-Path $temp.FullName '0.json')).Hash.ToLowerInvariant() 'Input fingerprint matches bytes'

    $initialFixed = New-Snapshot '18' @(0, 1) -WithEvidence
    $separate = Invoke-Ledger @($initialFixed, $later, $return) @($out, $enrol, $reenter)
    Assert-Equal $separate.snapshots[0].summary.verified 2 'Earlier proof is retained'
    Assert-Equal $separate.currentSummary.verified 0 'A previous pass never clears a new episode'

    $fresh = New-Snapshot '20' @(0, 1, 2) -WithEvidence
    $result = Invoke-Ledger @($initial, $later, $fresh) @($out, $enrol, $reenter)
    Assert-Equal $result.currentSummary.verified 3 'New evidence can verify a new episode'
    $fresh.inventory[0].observedAt = '2026-11-20T08:00:00Z'
    Assert-Rejected @($initial, $later, $fresh) @($out, $enrol, $reenter) 'predates'

    Assert-Rejected @($initial, $later) @($out) 'exactly one'
    Assert-Rejected @($initial, $later) @($enrol) 'exactly one'
    Assert-Rejected @($initial, $later) @($out.Replace('19T09', '18T12'), $enrol) 'exactly one'
    Assert-Rejected @($initial, $later) @($out, $enrol, $reenter) 'Unused'
    Assert-Rejected @($initial, $later) @($out, $enrol.Replace('0002', '0001')) 'Duplicate'
    Assert-Rejected @($initial, $later) @($out.Replace('retired', 'enrolled'), $enrol) 'inconsistent'
    Assert-Rejected @($initial, $later) @($out.Replace('11-19', '11-31'), $enrol) 'timestamp'
    Assert-Rejected @($initial, $later, $return) @($out, $enrol, $reenter.Replace('re-enrolled', 'enrolled')) 'entry reason'
    Assert-Rejected @($initial, $initial) @() 'strictly increase'

    $recycled = New-Snapshot '19' @(1, 2)
    $recycled.roster[1].scanId = 'demo-scan-01'
    Assert-Rejected @($initial, $recycled) @($out, $enrol) 'reassigned'
    $swapped = New-Snapshot '19' @(0, 1)
    $swapped.roster[0].scanId = 'demo-scan-97'
    Assert-Rejected @($initial, $swapped) @() 'scope or aliases'
    $stale = New-Snapshot '19' @(0, 1) -WithEvidence
    $stale.inventory[0].observedAt = '2026-11-18T09:00:00Z'
    Assert-Rejected @($initial, $stale) @() 'regressed'
    $stale.inventory[0].observedAt = $initial.inventory[0].observedAt
    Assert-Rejected @($initial, $stale) @() 'Conflicting'
    $stray = New-Snapshot '19' @(0, 1) -WithEvidence
    $stray.inventory[0].inventoryId = 'demo-inv-98'
    Assert-Rejected @($initial, $stray) @() 'unmatched alias'

    'Scope ledger: enrollment, exit, re-enrollment, and 15 refusal cases passed.'
} finally {
    $temp.Delete($true)
}

#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$portfolio = Join-Path $PSScriptRoot 'Get-PatchAdvisoryPortfolio.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-portfolio-')
$paths = @((Join-Path $temp.FullName 'a.json'), (Join-Path $temp.FullName 'b.json'))

function New-Batch([switch] $Second) {
    $d = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
    if ($Second) {
        $d.catalogue.id = 'DEMO-002'
        $d.catalogue.firstFix.id = 'DEMO-FIX-003'
        $d.catalogue.firstFix.releasedAt = '2026-10-29T10:00:00Z'
        $d.catalogue.currentFix.id = 'DEMO-FIX-004'
        $d.catalogue.currentFix.supersedes = 'DEMO-FIX-003'
        foreach ($row in $d.detections) { $row.checkId = 'DEMO-002' }
    }
    $d
}
function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}
function Invoke-Portfolio($A, $B) {
    [IO.File]::WriteAllText($paths[0], (ConvertTo-Json -InputObject $A -Depth 14))
    [IO.File]::WriteAllText($paths[1], (ConvertTo-Json -InputObject $B -Depth 14))
    & $portfolio -SourcePaths $paths | ConvertFrom-Json -DateKind String
}
function Assert-Rejected($A, $B, [string] $Reason) {
    try { Invoke-Portfolio $A $B | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason."
}

try {
    $a = New-Batch
    $b = New-Batch -Second
    $report = Invoke-Portfolio $a $b
    Assert-Equal $report.deviceSummary.scoped 10 'Device denominator not doubled'
    Assert-Equal $report.deviceSummary.open 1 'One exposed device across two advisories'
    Assert-Equal $report.obligationSummary.total 22 'Eleven installations across two advisories'
    Assert-Equal $report.obligationSummary.open 2 'Keep both confirmed obligations'
    Assert-Equal $report.obligationSummary.unknown 2 'Keep missing proof for both advisories'
    Assert-Equal $report.obligations[0].advisoryId 'DEMO-002' 'Oldest first-fix deadline breaks exposure ties'
    Assert-Equal $report.earliestUnresolvedDueAt '2026-11-12T10:00:00Z' 'Superseding fix never resets earliest deadline'
    Assert-Equal $report.mergesFixActions $false 'Fix actions are not consolidated'
    Assert-Equal $report.advisories[0].sourceSha256 (Get-FileHash -LiteralPath $paths[0]).Hash.ToLowerInvariant() 'Bind first advisory snapshot'
    Assert-Equal ((Invoke-Portfolio $b $a).obligations.advisoryId -join ',') ($report.obligations.advisoryId -join ',') 'Deterministic ordering'

    $b.detections = @($b.detections | Where-Object { $_.scanId -cne 'demo-scan-02' })
    $report = Invoke-Portfolio $a $b
    Assert-Equal $report.deviceSummary.unknown 2 'Unknown advisory cannot inherit a pass from another'
    $rows = @($report.obligations | Where-Object { $_.device -ceq 'demo-device-02' })
    Assert-Equal ($rows.evidenceStatus -join ',') 'unknown,verified' 'Proof kept per advisory'

    Assert-Rejected $a $a 'Duplicate advisory'
    $b = New-Batch -Second
    $b.asOf = '2026-11-23T12:00:00Z'
    Assert-Rejected $a $b 'same assessment time'
    $b = New-Batch -Second
    $b.roster[0].inventoryId = 'demo-inv-98'
    $b.inventory[0].inventoryId = 'demo-inv-98'
    Assert-Rejected $a $b 'same declared'
    $b = New-Batch -Second
    $b.inventory[0].version = '1.9.0.0'
    Assert-Rejected $a $b 'Conflicting inventory'
    $b = New-Batch -Second
    $b.catalogue.firstFix.id = 'DEMO-FIX-001'
    $b.catalogue.currentFix.supersedes = 'DEMO-FIX-001'
    Assert-Rejected $a $b 'Conflicting version or release'
    'Advisory portfolio: denominator, deadlines, coverage and conflicting input tests passed.'
} finally {
    $temp.Delete($true)
}

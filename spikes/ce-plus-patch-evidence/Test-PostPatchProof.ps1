#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$proof = Join-Path $PSScriptRoot 'Get-PostPatchProof.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-post-patch-test-')
$beforePath = Join-Path $temp.FullName 'before.json'
$afterPath = Join-Path $temp.FullName 'after.json'
function New-Snapshot([switch] $After) {
    $d = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
    $d.roster = @($d.roster[0])
    $d.inventory = @($d.inventory[0])
    $d.detections = @($d.detections[0])
    if ($After) {
        $d.asOf = '2026-11-23T12:00:00Z'
        $d.inventory[0].version = '2.1.0.0'
        $d.inventory[0].observedAt = '2026-11-23T10:00:00Z'
        $d.detections[0].status = 'Fixed'
        $d.detections[0].observedAt = '2026-11-23T11:00:00Z'
    } else {
        $d.inventory[0].version = '1.9.0.0'
        $d.detections[0].status = 'Active'
    }
    $d
}
function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}
function Invoke-Proof($A, $B, [string] $When = '2026-11-23T09:00:00Z') {
    [IO.File]::WriteAllText($beforePath, (ConvertTo-Json -InputObject $A -Depth 14))
    [IO.File]::WriteAllText($afterPath, (ConvertTo-Json -InputObject $B -Depth 14))
    & $proof -BeforePath $beforePath -AfterPath $afterPath -Device 'demo-device-01' -AssertedChangeAt $When |
        ConvertFrom-Json -DateKind String
}
function Assert-Rejected($A, $B, [string] $Reason, [string] $When = '2026-11-23T09:00:00Z') {
    try { Invoke-Proof $A $B $When | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason."
}

try {
    $before = New-Snapshot
    $after = New-Snapshot -After
    $result = Invoke-Proof $before $after
    Assert-Equal $result.disposition 'post-change-version-and-check-verified' 'Exact fix plus later check'
    Assert-Equal $result.causalAttribution 'not-established' 'No inference about what installed it'
    Assert-Equal $result.firstFixDueAt '2026-11-15T10:00:00Z' 'Keep first-fix deadline'
    Assert-Equal $result.beforeSourceSha256 (Get-FileHash -LiteralPath $beforePath).Hash.ToLowerInvariant() 'Bind before input'
    Assert-Equal $result.afterSourceSha256 (Get-FileHash -LiteralPath $afterPath).Hash.ToLowerInvariant() 'Bind after input'

    $after.detections[0].observedAt = '2026-11-23T08:00:00Z'
    Assert-Equal (Invoke-Proof $before $after).disposition 'version-observed-verification-missing' 'Pre-change scan cannot close'
    $after = New-Snapshot -After
    $after.detections[0].observedAt = '2026-11-23T09:30:00Z'
    Assert-Equal (Invoke-Proof $before $after).disposition 'version-observed-verification-missing' 'Scan before version observation cannot close'
    $after = New-Snapshot -After
    $after.scannerBatch.complete = $false
    Assert-Equal (Invoke-Proof $before $after).disposition 'version-observed-verification-missing' 'Partial scanner Fixed is not proof'
    $after = New-Snapshot -After
    $after.inventory[0].version = '2.0.0.0'
    $result = Invoke-Proof $before $after
    Assert-Equal $result.disposition 'requested-version-not-observed' 'Earlier fixed version does not prove proposed version'
    Assert-Equal $result.currentAdvisoryStatus 'verified' 'Advisory closure and proposed version stay separate'
    $after.detections[0].status = 'Active'
    Assert-Equal (Invoke-Proof $before $after).disposition 'exposure-observed-after-change' 'Positive scan takes priority'
    $after = New-Snapshot -After
    $after.inventory = @()
    $after.detections = @()
    Assert-Equal (Invoke-Proof $before $after).disposition 'no-post-change-version-proof' 'Claimed installation alone is not proof'
    $after = New-Snapshot -After
    $after.inventory[0].observedAt = '2026-11-23T09:00:00Z'
    Assert-Equal (Invoke-Proof $before $after).disposition 'no-post-change-version-proof' 'Same-second relation is not strictly later'
    $after = New-Snapshot -After
    $after.asOf = '2026-12-05T12:00:00Z'
    $result = Invoke-Proof $before $after
    Assert-Equal $result.currentAdvisoryStatus 'unknown' 'Stale proof is not current verification'
    Assert-Equal $result.disposition 'version-observed-verification-missing' 'Historical version is not current closure'
    $after = New-Snapshot -After
    $after.detections[0].checkId = 'DEMO-999'
    Assert-Equal (Invoke-Proof $before $after).disposition 'version-observed-verification-missing' 'Other checks do not verify this advisory'
    $after = New-Snapshot -After
    $after.roster[0].scanId = 'demo-scan-98'
    $after.detections[0].scanId = 'demo-scan-98'
    Assert-Rejected $before $after 'scope'
    $after = New-Snapshot -After
    Assert-Rejected $before $after 'strictly between' '2026-11-22T12:00:00Z'
    Assert-Rejected $before $after 'strictly between' '2026-11-23T12:00:00Z'
    $before.inventory[0].version = '2.0.0.0'
    Assert-Rejected $before $after 'No exact'
    'Post-patch proof: evidence timing, version, contradiction and identity tests passed.'
} finally {
    $temp.Delete($true)
}

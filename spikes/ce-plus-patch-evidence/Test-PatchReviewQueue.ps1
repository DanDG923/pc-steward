#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$queue = Join-Path $PSScriptRoot 'Get-PatchReviewQueue.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-review-test-')
$path = Join-Path $temp.FullName 'input.json'

function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}
function Invoke-Queue($Data) {
    [IO.File]::WriteAllText($path, (ConvertTo-Json -InputObject $Data -Depth 14))
    & $queue -SourcePath $path | ConvertFrom-Json -DateKind String
}
function Get-Item($Output, [string] $Device, [string] $Installation) {
    $result = @($Output.items | Where-Object { $_.device -ceq $Device -and $_.installation -ceq $Installation })
    Assert-Equal $result.Count 1 'Exactly one item for the device and installation'
    $result[0]
}
function Assert-Rejected($Data, [string] $Reason) {
    try { Invoke-Queue $Data | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason."
}

try {
    $data = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
    $report = Invoke-Queue $data
    Assert-Equal $report.executionSupported $false 'Queue never executes'
    Assert-Equal $report.deviceSummary.scoped 10 'Keep the original roster denominator'
    Assert-Equal $report.items[0].evidenceStatus 'open' 'Confirmed exposure comes before investigation'
    Assert-Equal (Get-Item $report 'demo-device-09' 'machine').disposition 'investigate-evidence' 'No inventory and scan remains investigation'
    $extra = @($report.items | Where-Object { $_.device -ceq 'demo-device-10' -and $_.evidenceStatus -ceq 'open' })[0]
    Assert-Equal $extra.disposition 'review-applicability' 'Per-user fix applicability is not assumed'
    Assert-Equal $extra.proposedFix $null 'No speculative per-user fix'
    Assert-Equal (Get-Item $report 'demo-device-10' 'machine').disposition 'already-verified' 'Machine in the same device is already fixed'

    $data.inventory[0].version = '1.9.0.0'
    $data.detections[0].status = 'Active'
    $report = Invoke-Queue $data
    $item = Get-Item $report 'demo-device-01' 'machine'
    Assert-Equal $item.disposition 'review-proposed-fix' 'Exact affected machine installation supports a proposal'
    Assert-Equal $item.proposedFix.id $data.catalogue.currentFix.id 'Use exact successor identity'
    Assert-Equal $item.proposedFix.version $data.catalogue.currentFix.fixedVersion 'Use exact successor version'
    Assert-Equal $item.proposedFix.approvalRequired $true 'No automatic approval'
    Assert-Equal $item.originalDueAt '2026-11-15T10:00:00Z' 'Superseding fix cannot reset deadline'
    Assert-Equal $item.urgency 'deadline-reached' 'Current overdue priority has its own field'
    Assert-Equal $item.observedTimeliness 'observedAffectedAtOrAfterDeadline' 'Historical timing remains explicit'
    Assert-Equal $item.evidenceNeeded.Count 3 'Require separate post-change proof'
    Assert-Equal $report.sourceSha256 (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() 'Bind exact source input'

    $successor = $data.catalogue.currentFix
    $data.catalogue.currentFix = $null
    $firstItem = Get-Item (Invoke-Queue $data) 'demo-device-01' 'machine'
    Assert-Equal $firstItem.proposedFix.id $data.catalogue.firstFix.id 'Propose the available first fix'
    Assert-Equal $firstItem.proposedFix.version $data.catalogue.firstFix.fixedVersion 'Use exact first-fix version'
    Assert-Equal $firstItem.proposedFix.releasedAt $data.catalogue.firstFix.releasedAt 'Keep exact publication time'
    Assert-Equal $firstItem.proposedFix.supersedes $null 'No invented supersedence'
    Assert-Equal $firstItem.proposedFix.approvalRequired $true 'First-fix proposal still requires approval'
    Assert-Equal $firstItem.originalDueAt $item.originalDueAt 'Same deadline with or without a successor'

    $firstAt = $data.catalogue.firstFix.releasedAt
    $data.catalogue.firstFix.releasedAt = $data.asOf
    $available = Get-Item (Invoke-Queue $data) 'demo-device-01' 'machine'
    Assert-Equal $available.proposedFix.id $data.catalogue.firstFix.id 'First fix is available exactly at asOf'
    $data.catalogue.firstFix.releasedAt = '2026-11-22T12:00:01Z'
    Assert-Rejected $data 'first applicable fix is not yet available'
    $data.catalogue.firstFix.releasedAt = $firstAt
    foreach ($malformed in @(@{}, @(), $false, '')) {
        $data.catalogue.currentFix = $malformed
        Assert-Rejected $data 'Expected an object'
    }
    $data.catalogue.currentFix = $successor
    $successorId = $successor.id
    $successor.id = $data.catalogue.firstFix.id
    Assert-Rejected $data 'available successor'
    $successor.id = $successorId

    $data.inventory[0].observedAt = '2026-11-12T10:00:00Z'
    Assert-Equal (Get-Item (Invoke-Queue $data) 'demo-device-01' 'machine').disposition 'review-applicability' 'Scanner-only finding cannot select a fix'
    $data.inventory[0].observedAt = '2026-11-22T10:00:00Z'
    $data.inventory[0].version = '2.0.0.0'
    $item = Get-Item (Invoke-Queue $data) 'demo-device-01' 'machine'
    Assert-Equal $item.proposedFix $null 'Conflicting fixed version and active scan must be investigated'
    Assert-Equal $item.evidenceStatus 'open' 'Conflict cannot be silently cleared'
    $data.detections[0].status = 'Fixed'
    $data.scannerBatch.complete = $false
    Assert-Equal (Get-Item (Invoke-Queue $data) 'demo-device-01' 'machine').disposition 'investigate-evidence' 'Incomplete Fixed result cannot clear or select a fix'
    $data.inventory[0].inventoryId = 'demo-inv-98'
    Assert-Rejected $data 'Unmatched'
    $data.inventory[0].inventoryId = 'demo-inv-01'
    $data.catalogue.currentFix.supersedes = 'DEMO-FIX-999'
    Assert-Rejected $data 'successor'
    'Patch review queue: ordering, evidence, deadlines, applicability and rejection tests passed.'
} finally {
    $temp.Delete($true)
}

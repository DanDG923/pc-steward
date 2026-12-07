#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$historyScript = Join-Path $PSScriptRoot 'Get-PatchEvidenceHistory.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-history-test-')

function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}
function New-Snapshot([string] $Day, [string] $ScannerStatus, [string] $ScannerCoverage, [string] $Version) {
    $data = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
    $data.roster = @($data.roster[0])
    $data.inventory = @($data.inventory[0])
    $data.detections = @($data.detections[0])
    $data.asOf = "2026-11-${Day}T12:00:00Z"
    $data.catalogue.currentFix.releasedAt = '2026-11-07T10:00:00Z'
    $data.inventory[0].observedAt = "2026-11-${Day}T10:00:00Z"
    $data.inventory[0].coverage = 'complete'
    $data.inventory[0].version = $Version
    $data.detections[0].observedAt = "2026-11-${Day}T11:00:00Z"
    $data.detections[0].coverage = $ScannerCoverage
    $data.detections[0].status = $ScannerStatus
    $data
}
function Invoke-History($Inputs) {
    $paths = @(
        for ($i = 0; $i -lt $Inputs.Count; $i++) {
            $path = Join-Path $temp.FullName "$i.json"
            [IO.File]::WriteAllText($path, (ConvertTo-Json -InputObject $Inputs[$i] -Depth 14))
            $path
        }
    )
    & $historyScript -SourcePaths $paths | ConvertFrom-Json -DateKind String
}
function Assert-Rejected($Inputs, [string] $Reason) {
    try { Invoke-History $Inputs | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason."
}

try {
    $active = New-Snapshot '12' 'Active' 'complete' '1.9.0.0'
    $falseFixed = New-Snapshot '13' 'Fixed' 'incomplete' '1.9.0.0'
    $reopened = New-Snapshot '16' 'ReOpened' 'complete' '1.9.0.0'
    $result = Invoke-History @($active, $falseFixed, $reopened)
    $item = $result.installations[0]
    Assert-Equal ($item.history.status -join ',') 'open,open,open' 'Loss of coverage never clears exposure'
    Assert-Equal $item.history[1].transition 'reportedFixedNotVerified' 'False Fixed is visible'
    Assert-Equal ($item.history.rawScannerStatus -join ',') 'Active,Fixed,ReOpened' 'Keep scanner lifecycle distinct'
    Assert-Equal $item.history[2].transition $null 'Vendor ReOpened is not reopening after verification'
    Assert-Equal $item.verifiedByDeadline $false 'False Fixed is not on-time evidence'
    Assert-Equal $item.observedAffectedAtOrAfterDeadline $true 'Exposure was observed after the deadline'
    Assert-Equal $result.currentSummary.open 1 'Latest summary uses latest snapshot'
    Assert-Equal $result.snapshots[0].sourceSha256 (Get-FileHash -LiteralPath (Join-Path $temp.FullName '0.json')).Hash.ToLowerInvariant() 'Source bytes are bound'

    $fixed = New-Snapshot '14' 'Fixed' 'complete' '2.0.0.0'
    $gap = New-Snapshot '15' 'Fixed' 'incomplete' '2.0.0.0'
    $result = Invoke-History @($active, $fixed, $gap, $reopened)
    $item = $result.installations[0]
    Assert-Equal ($item.history.status -join ',') 'open,verified,unknown,open' 'Unknown is not carried as a current pass'
    Assert-Equal $item.history[3].transition 'reopenedAfterVerified' 'Genuine closure can later reopen'
    Assert-Equal $item.verifiedByDeadline $true 'Reopen does not erase on-time evidence'
    Assert-Equal $item.observedAffectedAtOrAfterDeadline $true 'On-time evidence does not hide later exposure'
    $unknown = Invoke-History @($active, $fixed, $gap)
    Assert-Equal $unknown.currentSummary.unknown 1 'Latest missing coverage remains unknown'
    Assert-Equal $unknown.installations[0].lastDefinitiveStatus 'verified' 'Historical status separately labeled'

    # Before a successor is available, the first applicable fix is also the current one.
    $firstOnly = New-Snapshot '14' 'Fixed' 'complete' '2.0.0.0'
    $firstOnly.catalogue.currentFix = $null
    $later = New-Snapshot '22' 'Fixed' 'incomplete' '2.0.0.0'
    $later.catalogue.currentFix.releasedAt = '2026-11-19T10:00:00Z'
    $firstHistory = Invoke-History @($firstOnly, $later)
    Assert-Equal $firstHistory.dueAt '2026-11-15T10:00:00Z' 'A successor never moves the first-fix deadline'
    Assert-Equal $firstHistory.snapshots[0].currentFix.id 'DEMO-FIX-001' 'Use first fix before a successor exists'
    Assert-Equal $firstHistory.snapshots[0].currentFix.supersedes $null 'First fix is not its own predecessor'
    Assert-Equal $firstHistory.snapshots[1].currentFix.id 'DEMO-FIX-002' 'Use successor once available'
    Assert-Equal $firstHistory.currentSummary.unknown 1 'Historical fix cannot clear missing current proof'
    Assert-Equal $firstHistory.installations[0].verifiedByDeadline $true 'Timely closure survives missing current proof'
    $missing = New-Snapshot '14' 'Fixed' 'complete' '2.0.0.0'
    $missing.catalogue.Remove('currentFix')
    Assert-Rejected @($missing, $later) 'currentFix'
    $futureFirst = New-Snapshot '14' 'Fixed' 'complete' '2.0.0.0'
    $futureFirst.catalogue.currentFix = $null
    $futureFirst.catalogue.firstFix.releasedAt = '2026-11-15T10:00:00Z'
    Assert-Rejected @($futureFirst, $later) 'first applicable fix is not yet available'
    $futureSuccessor = New-Snapshot '14' 'Fixed' 'complete' '2.0.0.0'
    $futureSuccessor.catalogue.currentFix.releasedAt = '2026-11-19T10:00:00Z'
    Assert-Rejected @($futureSuccessor, $later) 'available successor'

    Assert-Rejected @($reopened, $active) 'strictly increasing'
    Assert-Rejected @($active, $active) 'strictly increasing'
    $regressed = New-Snapshot '16' 'ReOpened' 'complete' '1.9.0.0'
    $regressed.detections[0].observedAt = '2026-11-11T11:00:00Z'
    Assert-Rejected @($active, $regressed) 'regressed'
    $conflict = New-Snapshot '16' 'ReOpened' 'complete' '1.9.0.0'
    $conflict.detections[0].observedAt = $active.detections[0].observedAt
    Assert-Rejected @($active, $conflict) 'same observation time'
    $changedAlias = New-Snapshot '16' 'ReOpened' 'complete' '1.9.0.0'
    $changedAlias.roster[0].scanId = 'demo-scan-88'
    $changedAlias.detections[0].scanId = 'demo-scan-88'
    Assert-Rejected @($active, $changedAlias) 'aliases'
    $changedFix = New-Snapshot '16' 'ReOpened' 'complete' '1.9.0.0'
    $changedFix.catalogue.firstFix.releasedAt = '2026-11-02T10:00:00Z'
    Assert-Rejected @($active, $changedFix) 'first applicable fix'

    'Patch-evidence history tests passed.'
} finally {
    $temp.Delete($true)
}

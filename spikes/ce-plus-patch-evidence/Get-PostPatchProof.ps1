#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $BeforePath,
    [Parameter(Mandatory)][string] $AfterPath,
    [Parameter(Mandatory)][ValidatePattern('\Ademo-device-[0-9]{2,3}\z', Options = 'None')][string] $Device,
    [Parameter(Mandatory)][string] $AssertedChangeAt
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$changeAt = [datetimeoffset]::MinValue
if (-not [datetimeoffset]::TryParseExact($AssertedChangeAt, "yyyy-MM-dd'T'HH:mm:ss'Z'",
    [cultureinfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$changeAt) -or
    $changeAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [cultureinfo]::InvariantCulture) -cne $AssertedChangeAt) {
    throw 'Supply the asserted change time in UTC with second precision.'
}

$history = & (Join-Path $PSScriptRoot 'Get-PatchEvidenceHistory.ps1') -SourcePaths @($BeforePath, $AfterPath) |
    ConvertFrom-Json -AsHashtable -DateKind String
if ($changeAt -le [datetimeoffset]$history.snapshots[0].asOf -or $changeAt -ge [datetimeoffset]$history.asOf) {
    throw 'The asserted change must occur strictly between the snapshots.'
}
$queue = & (Join-Path $PSScriptRoot 'Get-PatchReviewQueue.ps1') -SourcePath $BeforePath |
    ConvertFrom-Json -AsHashtable -DateKind String
$after = & (Join-Path $PSScriptRoot 'ConvertTo-PatchEvidenceFixture.ps1') -SourcePath $AfterPath |
    ConvertFrom-Json -AsHashtable -DateKind String
if ($queue.sourceSha256 -cne $history.snapshots[0].sourceSha256 -or
    $after.sourceSha256 -cne $history.snapshots[1].sourceSha256) {
    throw 'A snapshot changed while building the proof.'
}
if (@($after.diagnostics | Where-Object { $_.reason -ceq 'unmatched-alias' }).Count -gt 0) {
    throw 'Unmatched source alias; reconcile scope before assessing proof.'
}

$planned = @($queue.items | Where-Object { $_.device -ceq $Device -and $_.installation -ceq 'machine' })
if ($planned.Count -ne 1 -or $planned[0].disposition -cne 'review-proposed-fix') {
    throw 'No exact synthetic fix proposal for this machine installation.'
}
$planned = $planned[0]
$trail = @($history.installations | Where-Object { $_.device -ceq $Device -and $_.instance -ceq 'machine' })[0]
$latest = $trail.history[1]
$fixtureDevice = @($after.fixture.devices | Where-Object { $_.id -ceq $Device })[0]
$instance = @($fixtureDevice.instances | Where-Object { $_.id -ceq 'machine' })[0]
$inv = $instance.inventory
$scan = $instance.scanner
$hasPostVersion = $null -ne $inv -and $inv.coverage -ceq 'complete' -and $null -ne $inv.version -and
    [datetimeoffset]$inv.observedAt -gt $changeAt
$minimumProposedVersionObserved = $hasPostVersion -and [version]$inv.version -ge [version]$planned.proposedFix.version
$hasPostScan = $null -ne $scan -and $scan.coverage -ceq 'complete' -and [datetimeoffset]$scan.observedAt -gt $changeAt
$postChangeExposure = ($hasPostVersion -and [version]$inv.version -lt [version]$queue.advisory.fixedVersion) -or
    ($hasPostScan -and $scan.outcome -ceq 'affected')
$independentEvidenceAgrees = $minimumProposedVersionObserved -and $hasPostScan -and
    $scan.outcome -ceq 'notDetected' -and [datetimeoffset]$scan.observedAt -ge [datetimeoffset]$inv.observedAt -and
    $latest.status -ceq 'verified'
$disposition = if ($postChangeExposure) { 'exposure-observed-after-change' }
    elseif ($independentEvidenceAgrees) { 'post-change-version-and-check-verified' }
    elseif ($minimumProposedVersionObserved) { 'version-observed-verification-missing' }
    elseif ($hasPostVersion) { 'requested-version-not-observed' }
    else { 'no-post-change-version-proof' }

[ordered]@{
    schema = 'pcst-synthetic-post-patch-proof-v1'
    device = $Device
    installation = 'machine'
    advisory = $queue.advisory.id
    claimedChangeAt = $AssertedChangeAt
    proposedFix = $planned.proposedFix
    firstFixDueAt = $history.dueAt
    asOf = $history.asOf
    currentAdvisoryStatus = $latest.status
    observedTimeliness = $latest.timeliness
    historicallyObservedAffectedAtOrAfterDeadline = $trail.observedAffectedAtOrAfterDeadline
    disposition = $disposition
    minimumProposedVersionObserved = $minimumProposedVersionObserved
    inventoryObservedAt = $latest.inventoryObservedAt
    inventoryVersion = $latest.inventoryVersion
    scannerObservedAt = $latest.rawScannerObservedAt
    scannerReportedStatus = $latest.rawScannerStatus
    beforeSourceSha256 = $history.snapshots[0].sourceSha256
    afterSourceSha256 = $history.snapshots[1].sourceSha256
    causalAttribution = 'not-established'
} | ConvertTo-Json -Depth 10

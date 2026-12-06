#Requires -Version 7.5
[CmdletBinding()]
param([Parameter(Mandatory)][string] $SourcePath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$normalize = Join-Path $PSScriptRoot 'ConvertTo-PatchEvidenceFixture.ps1'
$evaluate = Join-Path $PSScriptRoot 'Get-PatchEvidence.ps1'
$normalized = & $normalize -SourcePath $SourcePath | ConvertFrom-Json -AsHashtable -DateKind String
$report = & $evaluate -FixtureJson (ConvertTo-Json -InputObject $normalized.fixture -Depth 12 -Compress) |
    ConvertFrom-Json -AsHashtable -DateKind String
if (@($normalized.diagnostics | Where-Object { $_.reason -ceq 'unmatched-alias' }).Count -gt 0) {
    throw 'Unmatched source alias; reconcile scope before producing a patch queue.'
}

$asOf = [datetimeoffset]$report.asOf
$dueAt = [datetimeoffset]$report.dueAt
$minimumVersion = [version]$report.advisory.fixedVersion
$earliestFresh = $asOf.AddDays(-7) # Same synthetic freshness assumption as the evaluator.
$items = [Collections.Generic.List[object]]::new()
foreach ($device in $report.devices) {
    foreach ($instance in $device.instances) {
        $disposition = 'investigate-evidence'
        $reason = $instance.reason
        $proposal = $null
        $proof = @('Obtain a fresh same-copy version observation and covered independent advisory check.')
        if ($instance.status -ceq 'verified') {
            $disposition = 'already-verified'
            $proof = @()
        } elseif ($instance.status -ceq 'open') {
            $disposition = 'review-applicability'
            $versionConfirmedAffected = $instance.inventoryCoverage -ceq 'complete' -and
                $null -ne $instance.inventoryVersion -and $null -ne $instance.inventoryObservedAt -and
                [datetimeoffset]$instance.inventoryObservedAt -ge $earliestFresh -and
                [version]$instance.inventoryVersion -lt $minimumVersion
            # This toy catalogue supports proposing an identity for machine copies only.
            # A proposal is not a package, executable command, approval or permission to patch.
            if ($instance.instance -cne 'machine') {
                $reason = 'The synthetic catalogue does not establish fix applicability to this installation context.'
            } elseif (-not $versionConfirmedAffected) {
                $reason = 'Reported exposure needs a fresh affected-version observation before suggesting a specific fix.'
            } else {
                $disposition = 'review-proposed-fix'
                $proposal = [ordered]@{
                    id = $normalized.currentFix.id
                    version = $normalized.currentFix.fixedVersion
                    releasedAt = $normalized.currentFix.releasedAt
                    supersedes = $normalized.currentFix.supersedes
                    approvalRequired = $true
                }
                $proof = @(
                    'After the authorised change, collect a fresh observation for the exact installation and applied version.'
                    'Obtain a subsequent independent covered check for the same copy and advisory.'
                    'Record when each observation was made; do not close on installer success alone.'
                )
            }
        }
        $urgency = if ($instance.status -ceq 'verified') { 'not-queued' }
            elseif ($asOf -ge $dueAt) { 'deadline-reached' }
            elseif ($asOf.AddDays(3) -ge $dueAt) { 'due-within-three-days' }
            else { 'before-deadline' }
        $rank = if ($instance.status -ceq 'open') { 0 }
            elseif ($instance.status -ceq 'unknown') { 1 } else { 2 }
        $items.Add([pscustomobject][ordered]@{
            rank = $rank; device = $device.device; installation = $instance.instance
            evidenceStatus = $instance.status; disposition = $disposition; rationale = $reason
            urgency = $urgency; originalDueAt = $report.dueAt; observedTimeliness = $instance.timeliness
            inventoryVersion = $instance.inventoryVersion; inventoryObservedAt = $instance.inventoryObservedAt
            scannerObservedAt = $instance.scannerObservedAt; scannerOutcome = $instance.scannerOutcome
            proposedFix = $proposal; evidenceNeeded = $proof
        })
    }
}
[ordered]@{
    schema = 'pcst-synthetic-patch-review-queue-v1'
    executionSupported = $false
    asOf = $report.asOf
    advisory = $report.advisory
    sourceSha256 = $normalized.sourceSha256
    evidenceFixtureSha256 = $report.fixtureSha256
    deviceSummary = $report.summary
    items = @($items | Sort-Object -Property rank, device, installation | Select-Object -ExcludeProperty rank)
} | ConvertTo-Json -Depth 12

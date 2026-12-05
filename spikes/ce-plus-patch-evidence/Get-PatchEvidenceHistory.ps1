#Requires -Version 7.5
[CmdletBinding()]
param([Parameter(Mandatory)][string[]] $SourcePaths)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($SourcePaths.Count -notin (2..16)) { throw 'Provide 2 to 16 synthetic snapshots, oldest first.' }
$normalize = Join-Path $PSScriptRoot 'ConvertTo-PatchEvidenceFixture.ps1'
$evaluate = Join-Path $PSScriptRoot 'Get-PatchEvidence.ps1'
$snapshots = [Collections.Generic.List[object]]::new()
$timeline = [ordered]@{}
$lastObservations = @{}
$baseline = $null
$lastAsOf = ''
$latest = $null
foreach ($path in $SourcePaths) {
    $normalized = & $normalize -SourcePath $path -IncludeHistoryMetadata |
        ConvertFrom-Json -AsHashtable -DateKind String
    $report = & $evaluate -FixtureJson (ConvertTo-Json -InputObject $normalized.fixture -Compress -Depth 12) |
        ConvertFrom-Json -AsHashtable -DateKind String
    if ([string]::CompareOrdinal($report.asOf, $lastAsOf) -le 0) {
        throw 'Snapshots must have strictly increasing report times.'
    }
    $lastAsOf = $report.asOf
    $identity = ConvertTo-Json -InputObject @($normalized.history.scope, $normalized.history.firstFixId, $report.advisory) -Depth 10 -Compress
    if ($null -ne $baseline -and $identity -cne $baseline) {
        throw 'Scope, source aliases and first applicable fix must remain the same in a history.'
    }
    $baseline = $identity

    $raw = @{}
    foreach ($observation in $normalized.history.observations) {
        $key = "$($observation.device)/$($observation.instance)"
        foreach ($source in @('inventory', 'detections')) {
            if (-not $observation.Contains($source)) { continue }
            $row = $observation[$source]
            $obsKey = "$key/$source"
            if ($lastObservations.ContainsKey($obsKey)) {
                $prior = $lastObservations[$obsKey]
                $ordering = [string]::CompareOrdinal($row.observedAt, $prior.observedAt)
                if ($ordering -lt 0) { throw 'Observation time regressed for a scoped installation.' }
                if ($ordering -eq 0 -and (ConvertTo-Json -InputObject $row -Compress) -cne
                    (ConvertTo-Json -InputObject $prior -Compress)) {
                    throw 'Conflicting evidence at the same observation time.'
                }
            }
            $lastObservations[$obsKey] = $row
            $raw[$obsKey] = $row
        }
    }

    foreach ($device in $report.devices) {
        foreach ($instance in $device.instances) {
            $key = "$($device.device)/$($instance.instance)"
            if (-not $timeline.Contains($key)) {
                $timeline[$key] = [ordered]@{
                    device = $device.device
                    instance = $instance.instance
                    lastDefinitiveStatus = $null
                    verifiedByDeadline = $false
                    observedAffectedAtOrAfterDeadline = $false
                    history = [Collections.Generic.List[object]]::new()
                }
            }
            $item = $timeline[$key]
            $scan = $raw["$key/detections"]
            $transition = if ($instance.status -ceq 'open' -and $item.lastDefinitiveStatus -ceq 'verified') {
                'reopenedAfterVerified'
            } elseif ($instance.status -ceq 'verified' -and $item.lastDefinitiveStatus -cne 'verified') {
                'verified'
            } elseif ($instance.status -cne 'verified' -and $null -ne $scan -and $scan.status -ceq 'Fixed') {
                'reportedFixedNotVerified'
            } else { $null }
            if ($instance.status -cne 'unknown') { $item.lastDefinitiveStatus = $instance.status }
            if ($instance.timeliness -ceq 'verifiedByDeadline') { $item.verifiedByDeadline = $true }
            if ($instance.timeliness -ceq 'observedAffectedAtOrAfterDeadline') {
                $item.observedAffectedAtOrAfterDeadline = $true
            }
            $item.history.Add([ordered]@{
                asOf = $report.asOf
                status = $instance.status
                reason = $instance.reason
                transition = $transition
                rawScannerStatus = if ($null -ne $scan) { $scan.status }
                rawScannerCoverage = if ($null -ne $scan) { $scan.coverage }
                rawScannerObservedAt = if ($null -ne $scan) { $scan.observedAt }
                inventoryObservedAt = $instance.inventoryObservedAt
                inventoryVersion = $instance.inventoryVersion
                timeliness = $instance.timeliness
            })
        }
    }

    $snapshots.Add([ordered]@{
        asOf = $report.asOf
        sourceSha256 = $normalized.sourceSha256
        normalizedFixtureSha256 = $report.fixtureSha256
        currentFix = $normalized.currentFix
        summary = $report.summary
    })
    $latest = $report.summary
}

[ordered]@{
    schema = 'pcst-synthetic-patch-history-v1'
    asOf = $lastAsOf
    dueAt = $report.dueAt
    currentSummary = $latest
    snapshots = $snapshots
    installations = @($timeline.Values)
} | ConvertTo-Json -Depth 14

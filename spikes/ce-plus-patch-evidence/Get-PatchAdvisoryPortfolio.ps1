#Requires -Version 7.5
[CmdletBinding()]
param([Parameter(Mandatory)][string[]] $SourcePaths)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($SourcePaths.Count -notin (1..8)) { throw 'Provide 1 to 8 synthetic advisory snapshots.' }

$assemble = Join-Path $PSScriptRoot 'Get-PatchReviewQueue.ps1'
$normalize = Join-Path $PSScriptRoot 'ConvertTo-PatchEvidenceFixture.ps1'
$advisories = @{}
$fixIdentities = @{}
$inventoryRows = @{}
$obligations = [Collections.Generic.List[object]]::new()
$deviceStates = @{}
$expectedScope = $null
$asOf = $null
foreach ($path in $SourcePaths) {
    $source = & $normalize -SourcePath $path -IncludeHistoryMetadata | ConvertFrom-Json -AsHashtable -DateKind String
    $queue = & $assemble -SourcePath $path | ConvertFrom-Json -AsHashtable -DateKind String
    if ($source.sourceSha256 -cne $queue.sourceSha256) { throw 'An input snapshot changed while being evaluated.' }

    $keys = [string[]]$source.history.scope
    [Array]::Sort($keys, [StringComparer]::Ordinal)
    $scope = $keys -join '|'
    if ($null -ne $expectedScope -and $expectedScope -cne $scope) {
        throw 'Advisories must use the same declared installations and source aliases.'
    }
    if ($null -ne $asOf -and $asOf -cne $queue.asOf) { throw 'Advisories must use the same assessment time.' }
    $expectedScope = $scope
    $asOf = $queue.asOf
    $advisoryId = $queue.advisory.id
    if ($advisories.ContainsKey($advisoryId)) { throw 'Duplicate advisory is ambiguous.' }

    foreach ($fix in @(
        @{ id = $source.history.firstFixId; version = $queue.advisory.fixedVersion; releasedAt = $queue.advisory.releasedAt }
        @{ id = $source.currentFix.id; version = $source.currentFix.fixedVersion; releasedAt = $source.currentFix.releasedAt }
    )) {
        $identity = "$($fix.version)|$($fix.releasedAt)"
        if ($fixIdentities.ContainsKey($fix.id) -and $fixIdentities[$fix.id] -cne $identity) {
            throw 'Conflicting version or release time for the same synthetic fix ID.'
        }
        $fixIdentities[$fix.id] = $identity
    }

    foreach ($device in $source.fixture.devices) {
        if (-not $deviceStates.ContainsKey($device.id)) { $deviceStates[$device.id] = 0 }
        foreach ($instance in $device.instances) {
            if ($null -eq $instance.inventory) { continue }
            $key = "$($device.id)/$($instance.id)"
            $row = ConvertTo-Json -InputObject $instance.inventory -Compress
            if ($inventoryRows.ContainsKey($key) -and $inventoryRows[$key] -cne $row) {
                throw 'Conflicting inventory across advisory snapshots; reconcile observations before aggregating.'
            }
            $inventoryRows[$key] = $row
        }
    }

    $advisories[$advisoryId] = [ordered]@{
        advisory = $queue.advisory; currentFix = $source.currentFix
        sourceSha256 = $queue.sourceSha256; evidenceFixtureSha256 = $queue.evidenceFixtureSha256
    }
    foreach ($row in $queue.items) {
        $state = switch -CaseSensitive ($row.evidenceStatus) {
            'verified' { 0 }
            'unknown' { 1 }
            'open' { 2 }
            default { throw 'Unsupported evidence status.' }
        }
        $deviceStates[$row.device] = [Math]::Max($deviceStates[$row.device], $state)
        $row.advisoryId = $advisoryId
        $row.priorityRank = 2 - $state
        $obligations.Add([pscustomobject]$row)
    }
}
$scopeBytes = [Text.Encoding]::UTF8.GetBytes($expectedScope)
$scopeDigest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($scopeBytes)).ToLowerInvariant()
$active = @($obligations | Where-Object { $_.evidenceStatus -cne 'verified' })
[ordered]@{
    schema = 'pcst-synthetic-advisory-portfolio-v1'; asOf = $asOf
    declaredScopeSha256 = $scopeDigest
    scopeClaim = 'declared-advisories-and-installations-only'
    deviceSummary = [ordered]@{
        scoped = $deviceStates.Count
        verified = @($deviceStates.Values | Where-Object { $_ -eq 0 }).Count
        unknown = @($deviceStates.Values | Where-Object { $_ -eq 1 }).Count
        open = @($deviceStates.Values | Where-Object { $_ -eq 2 }).Count
    }
    obligationSummary = [ordered]@{
        total = $obligations.Count
        open = @($active | Where-Object { $_.evidenceStatus -ceq 'open' }).Count
        unknown = @($active | Where-Object { $_.evidenceStatus -ceq 'unknown' }).Count
        verified = $obligations.Count - $active.Count
    }
    earliestUnresolvedDueAt = ($active | Sort-Object originalDueAt | Select-Object -First 1 -ExpandProperty originalDueAt)
    advisories = @($advisories.Keys | Sort-Object -CaseSensitive | ForEach-Object { $advisories[$_] })
    obligations = @($obligations | Sort-Object priorityRank, originalDueAt, advisoryId, device, installation |
        Select-Object -ExcludeProperty priorityRank)
    mergesFixActions = $false
} | ConvertTo-Json -Depth 14


#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]] $SourcePaths,
    [string[]] $Transitions = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($SourcePaths.Count -notin (2..16) -or $Transitions.Count -gt 200) {
    throw 'Provide 2 to 16 synthetic snapshots and at most 200 scope records.'
}

# Typed synthetic assertion, not permission, authentication or a production approval mechanism.
$syntax = '\A(?<device>demo-device-[0-9]{2,3})\|(?<action>enter|exit)\|(?<time>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z)\|(?<reason>enrolled|re-enrolled|retired|scope-correction)\|(?<approval>DEMO-APP-[0-9]{4})\|demo-scope-owner\z'
$changes = [Collections.Generic.List[object]]::new()
$usedApprovals = @{}
foreach ($entry in $Transitions) {
    if ($entry.Length -gt 120 -or $entry -cnotmatch $syntax) { throw 'Invalid typed synthetic scope record.' }
    $approval = $Matches.approval
    $time = $Matches.time
    $action = $Matches.action
    $reason = $Matches.reason
    $device = $Matches.device
    $parsed = [datetimeoffset]::MinValue
    if (-not [datetimeoffset]::TryParseExact($time, "yyyy-MM-dd'T'HH:mm:ss'Z'",
        [cultureinfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$parsed)) {
        throw 'Invalid effective UTC timestamp.'
    }
    if ($usedApprovals.ContainsKey($approval) -or
        ($action -ceq 'enter' -and $reason -cnotin @('enrolled', 're-enrolled')) -or
        ($action -ceq 'exit' -and $reason -cnotin @('retired', 'scope-correction'))) {
        throw 'Duplicate approval ID or inconsistent scope action and reason.'
    }
    $usedApprovals[$approval] = $true
    $changes.Add([ordered]@{ device = $device; action = $action; effectiveAt = $time
        reason = $reason; approvalId = $approval; assertedBy = 'demo-scope-owner' })
}

$normalize = Join-Path $PSScriptRoot 'ConvertTo-PatchEvidenceFixture.ps1'
$evaluate = Join-Path $PSScriptRoot 'Get-PatchEvidence.ps1'
$prior = @{}
$known = @{}
$aliasOwners = @{}
$episodes = [Collections.Generic.List[object]]::new()
$snapshots = [Collections.Generic.List[object]]::new()
$consumed = @{}
$previousAsOf = ''
$advisory = $null

function Require-Transition([string] $Device, [string] $Action, [string] $AsOf) {
    $matching = @($changes | Where-Object {
        $_.device -ceq $Device -and $_.action -ceq $Action -and
        [string]::CompareOrdinal($_.effectiveAt, $previousAsOf) -gt 0 -and
        [string]::CompareOrdinal($_.effectiveAt, $AsOf) -le 0
    })
    if ($matching.Count -ne 1) { throw 'A roster difference requires exactly one effective scope approval.' }
    $consumed[$matching[0].approvalId] = $true
    $matching[0]
}

foreach ($path in $SourcePaths) {
    $normalized = & $normalize -SourcePath $path -IncludeHistoryMetadata | ConvertFrom-Json -AsHashtable -DateKind String
    $report = & $evaluate -FixtureJson (ConvertTo-Json -InputObject $normalized.fixture -Compress -Depth 12) |
        ConvertFrom-Json -AsHashtable -DateKind String
    if ([string]::CompareOrdinal($report.asOf, $previousAsOf) -le 0) { throw 'Snapshot times must strictly increase.' }
    if (@($normalized.diagnostics | Where-Object { $_.reason -ceq 'unmatched-alias' }).Count -gt 0) {
        throw 'Source contains an unmatched alias; reconcile scope before reporting.'
    }
    $identity = ConvertTo-Json -InputObject @($normalized.history.firstFixId, $report.advisory) -Compress
    if ($null -ne $advisory -and $identity -cne $advisory) { throw 'First applicable fix or advisory changed.' }
    $advisory = $identity

    $current = @{}
    $scope = @{}
    foreach ($row in $normalized.history.scope) {
        $device, $instance, $scanAlias, $invAlias, $architecture, $channel = $row -csplit '/'
        foreach ($alias in @($scanAlias, $invAlias)) {
            if ($aliasOwners.ContainsKey($alias) -and $aliasOwners[$alias] -cne $device) {
                throw 'Source alias reassigned to a different device.'
            }
            $aliasOwners[$alias] = $device
        }
        if (-not $scope.ContainsKey($device)) { $scope[$device] = [Collections.Generic.List[string]]::new() }
        $scope[$device].Add($row)
    }
    foreach ($entry in $report.devices) {
        $device = $entry.device
        $fingerprint = $scope[$device] -join '|'
        if ($prior.ContainsKey($device)) {
            $state = $prior[$device]
            if ($state.scope -cne $fingerprint) { throw 'Continuing device installation scope or aliases changed.' }
        } else {
            $join = $null
            if ($previousAsOf -ne '') {
                $join = Require-Transition $device 'enter' $report.asOf
                $required = if ($known.ContainsKey($device)) { 're-enrolled' } else { 'enrolled' }
                if ($join.reason -cne $required) { throw 'Scope entry reason does not match the prior device history.' }
            }
            $state = @{
                scope = $fingerprint; lastRows = @{}
                record = [ordered]@{
                    device = $device; declaredInstallations = @($scope[$device])
                    firstSnapshotAt = $report.asOf; entry = $join; exit = $null
                    observations = [Collections.Generic.List[object]]::new()
                }
            }
            $known[$device] = $true
            $episodes.Add($state.record)
        }
        $current[$device] = $state
        $state.record.observations.Add([ordered]@{ asOf = $report.asOf; status = $entry.status; instances = $entry.instances })
    }
    foreach ($device in $prior.Keys) {
        if (-not $current.ContainsKey($device)) {
            $prior[$device].record.exit = Require-Transition $device 'exit' $report.asOf
        }
    }
    foreach ($observation in $normalized.history.observations) {
        $state = $current[$observation.device]
        foreach ($source in @('inventory', 'detections')) {
            if (-not $observation.Contains($source)) { continue }
            $row = $observation[$source]
            if ($null -ne $state.record.entry -and
                [string]::CompareOrdinal($row.observedAt, $state.record.entry.effectiveAt) -lt 0) {
                throw 'Observation predates this enrollment episode.'
            }
            $key = "$($observation.instance)/$source"
            if ($state.lastRows.ContainsKey($key)) {
                $last = $state.lastRows[$key]
                $ordering = [string]::CompareOrdinal($row.observedAt, $last.observedAt)
                if ($ordering -lt 0) { throw 'Observation regressed within an enrollment episode.' }
                if ($ordering -eq 0 -and (ConvertTo-Json -InputObject $row -Compress) -cne
                    (ConvertTo-Json -InputObject $last -Compress)) { throw 'Conflicting same-time observation.' }
            }
            $state.lastRows[$key] = $row
        }
    }
    $snapshots.Add([ordered]@{
        asOf = $report.asOf; scope = @($normalized.history.scope); summary = $report.summary
        sourceSha256 = $normalized.sourceSha256; fixtureSha256 = $report.fixtureSha256
    })
    $previousAsOf = $report.asOf
    $prior = $current
}
if ($consumed.Count -ne $changes.Count) { throw 'Unused scope record; no matching roster difference in its effective interval.' }

[ordered]@{
    schema = 'pcst-synthetic-scope-ledger-v1'; advisory = $report.advisory; dueAt = $report.dueAt
    currentAsOf = $report.asOf; currentSummary = $report.summary
    snapshots = $snapshots; episodes = $episodes
} | ConvertTo-Json -Depth 16

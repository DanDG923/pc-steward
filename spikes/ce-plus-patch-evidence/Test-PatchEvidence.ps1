#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$reportScript = Join-Path $PSScriptRoot 'Get-PatchEvidence.ps1'
$fixture = Join-Path $PSScriptRoot 'ten-devices.json'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-evidence-test-')
$testPath = Join-Path $temp.FullName 'test.json'

function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}

function New-Case {
    ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
}

function Invoke-Case($Case) {
    [IO.File]::WriteAllText($testPath, (ConvertTo-Json -InputObject $Case -Depth 12))
    & $reportScript -FixturePath $testPath | ConvertFrom-Json
}

function Assert-Refused([scriptblock] $Action, [string] $ExpectedMessage) {
    try { & $Action | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$ExpectedMessage*") { throw }
        return
    }
    throw "Expected rejection: $ExpectedMessage"
}

try {
    $report = & $reportScript -FixturePath $fixture | ConvertFrom-Json -DateKind String
    Assert-Equal $report.fixtureSha256 (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash.ToLowerInvariant() 'Digest binds the original input'
    Assert-Equal $report.summary.scoped 10 'Explicit scope'
    Assert-Equal $report.summary.verified 8 'Verified devices'
    Assert-Equal $report.summary.unknown 1 'Offline device is not cleared'
    Assert-Equal $report.summary.open 1 'Open devices'
    Assert-Equal $report.devices[9].instances[0].status 'verified' 'Machine copy is verified'
    Assert-Equal $report.devices[9].instances[1].status 'open' 'Separate user copy remains open'
    Assert-Equal $report.devices[9].status 'open' 'Open copy blocks device closure'
    Assert-Equal $report.devices[0].instances[0].timeliness 'unknown' 'Clean today is not proof of on-time or late install'
    Assert-Equal $report.devices[9].instances[1].timeliness 'observedAffectedAtOrAfterDeadline' 'Observed overdue exposure'
    Assert-Equal $report.dueAt '2026-11-15T10:00:00Z' 'Deadline starts at fix release'

    $case = New-Case
    $case.devices[0].instances[0].inventory.coverage = 'incomplete'
    Assert-Equal (Invoke-Case $case).devices[0].status 'unknown' 'Provider failure blocks closure'

    $case = New-Case
    $case.devices[0].instances[0].inventory.observedAt = '2026-11-14T08:00:00Z'
    Assert-Equal (Invoke-Case $case).devices[0].status 'unknown' 'Old evidence stays stale on a new export'

    $case = New-Case
    $case.devices[0].instances[0].scanner.observedAt = '2026-11-21T07:59:59Z'
    Assert-Equal (Invoke-Case $case).devices[0].status 'unknown' 'Scan predates fixed-version observation'

    $case = New-Case
    $case.devices[0].instances[0].scanner.coverage = 'incomplete'
    Assert-Equal (Invoke-Case $case).devices[0].status 'unknown' 'Missing scanner coverage'

    $case = New-Case
    $case.devices[0].instances[0].scanner.checkId = 'DEMO-002'
    Assert-Equal (Invoke-Case $case).devices[0].status 'unknown' 'Non-comparable scanner check'

    $case = New-Case
    $case.devices[0].instances[0].scanner.outcome = 'affected'
    Assert-Equal (Invoke-Case $case).devices[0].status 'open' 'Positive scan prevents local-only closure'

    $case = New-Case
    $case.devices[0].instances[0].inventory.version = '1.9.0.0'
    Assert-Equal (Invoke-Case $case).devices[0].status 'open' 'Observed regression reopens the finding'

    $case = New-Case
    $case.devices = @($case.devices[9])
    $case.asOf = '2026-11-16T10:00:00Z'
    $case.devices[0].instances = @($case.devices[0].instances[1])
    $case.devices[0].instances[0].inventory.observedAt = '2026-11-16T08:00:00Z'
    $case.devices[0].instances[0].scanner.observedAt = '2026-11-14T09:00:00Z'
    $mixed = (Invoke-Case $case).devices[0].instances[0]
    Assert-Equal $mixed.status 'open' 'Positive scanner still keeps current status open'
    Assert-Equal $mixed.timeliness 'observedAffectedAtOrAfterDeadline' 'Older positive scan does not mask later inventory evidence'

    $case.devices[0].instances[0].inventory.observedAt = '2026-11-15T09:59:59Z'
    Assert-Equal (Invoke-Case $case).devices[0].instances[0].timeliness 'unknown' 'Pre-deadline observations do not prove a miss'

    $case.devices[0].instances[0].inventory.observedAt = '2026-11-16T08:00:00Z'
    $case.asOf = '2026-11-30T10:00:00Z'
    $historical = (Invoke-Case $case).devices[0].instances[0]
    Assert-Equal $historical.status 'unknown' 'Old observations do not prove current exposure'
    Assert-Equal $historical.timeliness 'observedAffectedAtOrAfterDeadline' 'Old observations can still prove past exposure'

    $case = New-Case
    $case.devices[0].instances[0].inventory.version = $null
    Assert-Equal (Invoke-Case $case).devices[0].status 'unknown' 'Unknown installation version'

    $case = New-Case
    $case.devices = @($case.devices[0])
    $case.asOf = '2026-11-15T10:00:00Z'
    $case.devices[0].instances[0].inventory.observedAt = '2026-11-15T09:55:00Z'
    $case.devices[0].instances[0].scanner.observedAt = '2026-11-15T10:00:00Z'
    Assert-Equal (Invoke-Case $case).devices[0].instances[0].timeliness 'verifiedByDeadline' 'At deadline counts as timely'

    $case = New-Case
    $case.devices[0].instances[0].scanner.observedAt = '2026-11-23T10:00:00Z'
    Assert-Refused { Invoke-Case $case } 'Invalid scanner evidence'

    $case = New-Case
    $case.devices[1].id = $case.devices[0].id
    Assert-Refused { Invoke-Case $case } 'duplicate synthetic device ID'

    $case = New-Case
    $case.devices[9].instances[1].id = 'machine'
    Assert-Refused { Invoke-Case $case } 'duplicate application instance ID'

    $case = New-Case
    $case.devices[0].instances[0].inventory.observedAt = '2026-11-21T08:00:00+00:00'
    Assert-Refused { Invoke-Case $case } 'Timestamps must be UTC'

    $case = New-Case
    $case.devices[0].instances[0].inventory.version = 'latest'
    Assert-Refused { Invoke-Case $case } 'four-part numeric'

    [IO.File]::WriteAllText($testPath, '{"schema":"first","schema":"duplicate"}')
    Assert-Refused { & $reportScript -FixturePath $testPath } 'Duplicate JSON property'

    [IO.File]::WriteAllText($testPath, '[' + [IO.File]::ReadAllText($fixture) + ']')
    Assert-Refused { & $reportScript -FixturePath $testPath } 'Expected an object'

    [IO.File]::WriteAllText($testPath, (' ' * (256KB + 1)))
    Assert-Refused { & $reportScript -FixturePath $testPath } 'exceeds the 256 KiB limit'

    'Passed: ten-device fixture and 20 evidence or input scenarios.'
} finally {
    if ([IO.File]::Exists($testPath)) { [IO.File]::Delete($testPath) }
    $temp.Delete()
}

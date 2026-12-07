#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$normalize = Join-Path $PSScriptRoot 'ConvertTo-PatchEvidenceFixture.ps1'
$report = Join-Path $PSScriptRoot 'Get-PatchEvidence.ps1'
$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-source-test-')
$testPath = Join-Path $temp.FullName 'sources.json'

function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}

function New-Case {
    ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
}

function Get-Report($Normalized) {
    & $report -FixtureJson (ConvertTo-Json -InputObject $Normalized.fixture -Compress -Depth 12) |
        ConvertFrom-Json -DateKind String
}

function Invoke-Case($Data) {
    [IO.File]::WriteAllText($testPath, (ConvertTo-Json -InputObject $Data -Depth 14))
    $normalized = & $normalize -SourcePath $testPath | ConvertFrom-Json -DateKind String
    [pscustomobject]@{ sources = $normalized; report = Get-Report $normalized }
}

function Assert-Rejected($Data, [string] $Scenario, [string] $ExpectedMessage) {
    [IO.File]::WriteAllText($testPath, (ConvertTo-Json -InputObject $Data -Depth 14))
    try { & $normalize -SourcePath $testPath | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$ExpectedMessage*") { throw }
        return
    }
    throw "Expected the source adapter to refuse $Scenario."
}

try {
    $baseline = Invoke-Case (New-Case)
    Assert-Equal $baseline.sources.sourceSha256 (Get-FileHash -LiteralPath $testPath -Algorithm SHA256).Hash.ToLowerInvariant() 'Digest binds the unnormalized input'
    Assert-Equal $baseline.report.summary.scoped 10 'All declared devices are counted'
    Assert-Equal $baseline.report.summary.verified 8 'Covered exact fixed observations'
    Assert-Equal $baseline.report.summary.unknown 1 'Missing coverage stays unknown'
    Assert-Equal $baseline.report.summary.open 1 'Vulnerable user copy still open'
    Assert-Equal $baseline.report.devices[9].instances[1].instance 'user-demo-01' 'Keep separate user copy'
    Assert-Equal $baseline.report.dueAt '2026-11-15T10:00:00Z' 'First applicable fix anchors deadline'
    Assert-Equal $baseline.sources.currentFix.id 'DEMO-FIX-002' 'Later approved action is kept separately'
    Assert-Equal $baseline.report.advisory.fixedVersion '2.0.0.0' 'Current action does not redefine minimum fixed version'
    $again = Invoke-Case (New-Case)
    Assert-Equal $again.report.fixtureSha256 $baseline.report.fixtureSha256 'Deterministic normalized replay'

    $case = New-Case
    [array]::Reverse($case.inventory)
    [array]::Reverse($case.detections)
    $shuffled = Invoke-Case $case
    Assert-Equal $shuffled.report.fixtureSha256 $baseline.report.fixtureSha256 'Source order does not affect how identities join'
    if ($shuffled.sources.sourceSha256 -ceq $baseline.sources.sourceSha256) { throw 'Source digests must distinguish reordered input bytes.' }

    $case = New-Case
    $case.scannerBatch.includesFixed = $false
    $case.detections = @($case.detections | Where-Object status -ne 'Fixed')
    $filtered = Invoke-Case $case
    Assert-Equal $filtered.report.summary.verified 0 'Default scanner export cannot prove closure'
    Assert-Equal $filtered.report.summary.open 1 'Positive evidence survives default filtering'

    $case = New-Case
    $case.scannerBatch.complete = $false
    $partial = Invoke-Case $case
    Assert-Equal $partial.report.summary.verified 0 'Partial batch cannot clear any device'
    Assert-Equal $partial.report.summary.open 1 'Partial batch retains exact positive exposure'
    if (@($partial.sources.diagnostics).Count -eq 0) { throw 'Partial evidence needs a diagnostic.' }

    $case = New-Case
    $case.detections = @($case.detections | Where-Object scanId -ne 'demo-scan-01')
    Assert-Equal (Invoke-Case $case).report.devices[0].status 'unknown' 'Complete batch without a matching row is not clear'

    $case = New-Case
    $case.detections[0].architecture = 'x86'
    $arch = Invoke-Case $case
    Assert-Equal $arch.report.devices[0].status 'unknown' 'Fixed observation belongs to another architecture'
    if (@($arch.sources.diagnostics).Count -eq 0) { throw 'Unmatched evidence needs a diagnostic.' }

    $case = New-Case
    $case.inventory[0].channel = 'beta'
    Assert-Equal (Invoke-Case $case).report.devices[0].status 'unknown' 'Inventory for another channel is not joined'

    $case = New-Case
    $case.detections[0].scanId = 'demo-scan-99'
    Assert-Equal (Invoke-Case $case).report.devices[0].status 'unknown' 'No matching by roster position or display name'

    $case = New-Case
    $case.detections[0].status = 'ReOpened'
    Assert-Equal (Invoke-Case $case).report.devices[0].status 'open' 'Reopened scanner observation overrides fixed local version'

    $case = New-Case
    $case.inventory[0].observedAt = '2026-11-10T08:00:00Z'
    Assert-Equal (Invoke-Case $case).report.devices[0].status 'unknown' 'Fresh export does not freshen observation'

    $case = New-Case
    $case.detections[0].coverage = 'incomplete'
    Assert-Equal (Invoke-Case $case).report.devices[0].status 'unknown' 'A partial check cannot prove closure'

    $case = New-Case
    $case.detections[0].status = 'Active'
    $case.detections[0].coverage = 'incomplete'
    $incomplete = Invoke-Case $case
    Assert-Equal $incomplete.report.devices[0].status 'unknown' 'Unreliable positive check is not a clearance'
    if ('positive-check-incomplete' -cnotin $incomplete.sources.diagnostics.reason) {
        throw 'Unreliable positive observation must be called out for review.'
    }

    $case = New-Case
    $case.roster[1].scanId = $case.roster[0].scanId
    Assert-Rejected $case 'an ambiguous device crosswalk' 'Ambiguous device alias'

    $case = New-Case
    $case.detections += (New-Case).detections[0]
    $case.detections[-1].status = 'Active'
    Assert-Rejected $case 'conflicting records for a single installation and check' 'Duplicate detections observation'

    $case = New-Case
    $case.detections[0].instanceId = $null
    Assert-Rejected $case 'using a host-level Fixed row to clear a specific installation' 'Unsupported source value'

    $case = New-Case
    $extra = (New-Case).detections[0]
    $extra.instanceId = 'user-demo-99'
    $extra.status = 'Active'
    $case.detections += $extra
    Assert-Rejected $case 'dropping an affected installation discovered on a known scoped device' 'undeclared in-scope installation'

    $case = New-Case
    $extra = (New-Case).inventory[0]
    $extra.instanceId = 'user-demo-99'
    $extra.version = '1.9.0.0'
    $case.inventory += $extra
    Assert-Rejected $case 'ignoring an extra inventory installation on a known scoped device' 'undeclared in-scope installation'

    $case = New-Case
    $case.catalogue.currentFix.supersedes = 'DEMO-FIX-009'
    Assert-Rejected $case 'an unproven supersedence link' 'later, available successor'

    $case = New-Case
    $case.catalogue.firstFix.releasedAt = '2026-11-01'
    Assert-Rejected $case 'inventing a time for a date-only vendor record' 'UTC timestamp with second precision'

    $case = New-Case
    $case.catalogue.currentFix.releasedAt = '2026-11-24T10:00:00Z'
    Assert-Rejected $case 'a current action not available as of the report' 'later, available successor'

    $profilePath = Join-Path $PSScriptRoot 'example-pilot-profile.json'
    $samplePath = Join-Path $PSScriptRoot 'example-pilot-sources.json'
    $pilot = & $report -SourcePath $samplePath -ProfilePath $profilePath | ConvertFrom-Json -DateKind String
    Assert-Equal $pilot.advisory.publisher 'Linden Studio' 'Pilot publisher'
    Assert-Equal $pilot.advisory.product 'Pebble Reader' 'Pilot product'
    Assert-Equal $pilot.advisory.channel 'beta' 'Pilot channel'
    Assert-Equal $pilot.advisory.architecture 'arm64' 'Pilot architecture'
    Assert-Equal $pilot.summary.scoped 2 'Frozen pilot roster'
    Assert-Equal $pilot.devices[0].status 'verified' 'Exact independent copy observations'
    Assert-Equal $pilot.devices[1].status 'unknown' 'Non-reporting pilot device retained'

    foreach ($scenario in 'channel','architecture','publisher','product','missing scope','ambiguous copy','missing profile','ambiguous profile') {
        $data = ConvertFrom-Json ([IO.File]::ReadAllText($samplePath)) -AsHashtable -DateKind String
        $params = @{ SourcePath = $testPath; ProfilePath = $profilePath }
        switch ($scenario) {
            'channel' { $data.inventory[0].channel = 'stable' }
            'architecture' { $data.detections[0].architecture = 'x64' }
            'publisher' { $data.inventory[0].publisher = 'Another Studio' }
            'product' { $data.catalogue.product = 'Another Reader' }
            'missing scope' { $data.roster[0].instances = @() }
            'ambiguous copy' { $data.roster[0].instances += $data.roster[0].instances[0] }
            'missing profile' { $params.ProfilePath = Join-Path $temp.FullName 'absent.json' }
            'ambiguous profile' {
                $params.SourcePath = $samplePath
                $params.ProfilePath = $testPath
            }
        }
        $json = if ($scenario -eq 'ambiguous profile') {
            [IO.File]::ReadAllText($profilePath).Replace('"product":', '"product":"Another Reader","product":')
        } else { ConvertTo-Json $data -Depth 12 }
        [IO.File]::WriteAllText($testPath, $json)
        try { & $report @params | Out-Null } catch { continue }
        throw "Expected pilot entry point to reject $scenario."
    }

    'Passed: ten-device source reconciliation and negative cases, including explicit pilot profile checks.'
} finally {
    if ([IO.File]::Exists($testPath)) { [IO.File]::Delete($testPath) }
    $temp.Delete()
}

#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$fixture = Join-Path $PSScriptRoot 'ten-device-sources.json'
$assess = Join-Path $PSScriptRoot 'Get-PatchAssessmentEnvelope.ps1'
$temp = [IO.Directory]::CreateTempSubdirectory('pcst-assessment-')
$paths = @((Join-Path $temp.FullName 'a.json'), (Join-Path $temp.FullName 'b.json'))
# Reviewed demo roster fingerprint is pinned independently of the assessed inputs.
$scopeHash = '695510fcfcc3ce454ca2475f959f6516d2836fdd41335842178bc7a3cd5323f1'
$asOf = '2026-11-22T12:00:00Z'
$expected = @('DEMO-001', 'DEMO-002')

function Assert-Equal($Actual, $Expected, [string] $Case) {
    if ($Actual -cne $Expected) { throw "${Case}: expected $Expected, got $Actual." }
}
function Write-Snapshot($InputData, [string] $Path) {
    [IO.File]::WriteAllText($Path, (ConvertTo-Json -InputObject $InputData -Depth 14))
}
function Invoke-Assessment([string[]] $Supplied, [string[]] $Advisories = $expected, [string] $Scope = $scopeHash, [string] $Time = $asOf) {
    $argsMap = @{ AssessmentId = 'DEMO-ASSESS-001'; ExpectedAsOf = $Time; ExpectedScopeSha256 = $Scope
        ExpectedAdvisoryIds = $Advisories; SourcePaths = $Supplied }
    & $assess @argsMap | ConvertFrom-Json -DateKind String
}
function Assert-Rejected($Supplied, [string] $Reason, [string[]] $Advisories = $expected, [string] $Scope = $scopeHash, [string] $Time = $asOf) {
    try { Invoke-Assessment $Supplied $Advisories $Scope $Time | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason."
}

try {
    $a = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
    $b = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fixture)) -AsHashtable -DateKind String
    $b.catalogue.id = 'DEMO-002'
    foreach ($row in $b.detections) { $row.checkId = 'DEMO-002' }
    Write-Snapshot $a $paths[0]
    Write-Snapshot $b $paths[1]
    $result = Invoke-Assessment $paths
    Assert-Equal $result.coverage 'all-expected-sources-supplied' 'Exact expected set'
    Assert-Equal $result.deviceSummary.scoped 10 'Keep approved denominator'
    Assert-Equal $result.deviceSummary.unknown 1 'Coverage of files is not verification of endpoints'
    Assert-Equal $result.obligationSummary.total 22 'Preserve independent advisory obligations'
    Assert-Equal $result.reviewedScopeSha256 $scopeHash 'Bind independent roster fingerprint'

    $partial = Invoke-Assessment @($paths[0])
    Assert-Equal $partial.coverage 'withheld-missing-expected-sources' 'Missing file makes coverage incomplete'
    Assert-Equal ($partial.missingAdvisoryIds -join ',') 'DEMO-002' 'Identify missing expected advisory'
    Assert-Equal $partial.deviceSummary $null 'No device pass count on partial input'
    Assert-Equal $partial.obligationSummary $null 'No obligation pass count on partial input'
    Assert-Equal $partial.openEvidenceFromSuppliedSources.Count 1 'Do not discard known open row'
    Assert-Equal $partial.evidenceFromSuppliedSources.Count 1 'Keep supplied source fingerprint'
    $empty = Invoke-Assessment @()
    Assert-Equal ($empty.missingAdvisoryIds -join ',') 'DEMO-001,DEMO-002' 'No source does not mean no findings'
    Assert-Equal $empty.deviceSummary $null 'Empty input cannot render a green denominator'
    Assert-Equal $empty.evidenceFromSuppliedSources.Count 0 'No source evidence in empty input'

    Assert-Rejected $paths 'Unexpected advisory' @('DEMO-001')
    Assert-Rejected $paths 'duplicate expected' @('DEMO-001', 'DEMO-001')
    Assert-Rejected $paths 'scope does not match' $expected ('0' * 64)
    Assert-Rejected $paths 'Assessment time or' $expected $scopeHash '2026-11-23T12:00:00Z'
    Assert-Rejected $paths 'UTC' $expected $scopeHash '2026-11-31T12:00:00Z'
    Assert-Rejected @($paths[0], $paths[0]) 'Duplicate advisory'
    $b.detections = @()
    Write-Snapshot $b $paths[1]
    $filtered = Invoke-Assessment $paths
    Assert-Equal $filtered.coverage 'all-expected-sources-supplied' 'Both reports present'
    Assert-Equal $filtered.deviceSummary.verified 0 'Presence does not establish scanner coverage'

    'Assessment envelope: omissions, extra reports, scope fingerprint and partial coverage tests passed.'
} finally {
    $temp.Delete($true)
}

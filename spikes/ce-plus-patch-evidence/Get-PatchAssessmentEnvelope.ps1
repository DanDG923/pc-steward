#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\ADEMO-ASSESS-[0-9]{3}\z', Options = 'None')][string] $AssessmentId,
    [Parameter(Mandatory)][string] $ExpectedAsOf,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z', Options = 'None')][string] $ExpectedScopeSha256,
    [Parameter(Mandatory)][string[]] $ExpectedAdvisoryIds,
    [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $SourcePaths
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$asOf = [datetimeoffset]::MinValue
if (-not [datetimeoffset]::TryParseExact($ExpectedAsOf, "yyyy-MM-dd'T'HH:mm:ss'Z'",
    [cultureinfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$asOf) -or
    $asOf.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [cultureinfo]::InvariantCulture) -cne $ExpectedAsOf) {
    throw 'Expected assessment time must be UTC with second precision.'
}
$expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
if ($ExpectedAdvisoryIds.Count -notin (1..8) -or $SourcePaths.Count -gt 8) {
    throw 'Provide 1 to 8 expected synthetic advisories and at most 8 sources.'
}
foreach ($id in $ExpectedAdvisoryIds) {
    if ($id -cnotmatch '\ADEMO-00[1-8]\z' -or -not $expected.Add($id)) {
        throw 'Invalid or duplicate expected advisory ID.'
    }
}

$report = $null
$received = @()
if ($SourcePaths.Count -gt 0) {
    $report = & (Join-Path $PSScriptRoot 'Get-PatchAdvisoryPortfolio.ps1') -SourcePaths $SourcePaths |
        ConvertFrom-Json -AsHashtable -DateKind String
    if ($report.asOf -cne $ExpectedAsOf -or $report.declaredScopeSha256 -cne $ExpectedScopeSha256) {
        throw 'Assessment time or reviewed scope does not match the source evidence.'
    }
    $received = @($report.advisories | ForEach-Object { $_.advisory.id })
    foreach ($id in $received) {
        if (-not $expected.Contains($id)) { throw 'Unexpected advisory outside the expected set.' }
    }
}
$missing = @($expected | Where-Object { $_ -cnotin $received } | Sort-Object -CaseSensitive)
$complete = $missing.Count -eq 0
$openEvidence = @()
$evidence = @()
if ($null -ne $report) {
    $evidence = @($report.advisories)
    $openEvidence = @($report.obligations | Where-Object { $_.evidenceStatus -ceq 'open' })
}
[ordered]@{
    schema = 'pcst-synthetic-assessment-envelope-v1'
    assessmentId = $AssessmentId; asOf = $ExpectedAsOf; reviewedScopeSha256 = $ExpectedScopeSha256
    coverage = if ($complete) { 'all-expected-sources-supplied' } else { 'withheld-missing-expected-sources' }
    expectedAdvisoryIds = @($expected | Sort-Object -CaseSensitive)
    suppliedAdvisoryIds = $received; missingAdvisoryIds = $missing
    deviceSummary = if ($complete) { $report.deviceSummary } else { $null }
    obligationSummary = if ($complete) { $report.obligationSummary } else { $null }
    evidenceFromSuppliedSources = $evidence
    openEvidenceFromSuppliedSources = $openEvidence
    scopeClaim = 'caller-declared-synthetic-assessment-only'
} | ConvertTo-Json -Depth 14


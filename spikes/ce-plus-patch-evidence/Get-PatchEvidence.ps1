#Requires -Version 7.5
[CmdletBinding(DefaultParameterSetName = 'File')]
param(
    [Parameter(Mandatory, ParameterSetName = 'File')][string] $FixturePath,
    [Parameter(Mandatory, ParameterSetName = 'Json')][string] $FixtureJson,
    [Parameter(Mandatory, ParameterSetName = 'Pilot')][string] $SourcePath,
    [Parameter(Mandatory, ParameterSetName = 'Pilot')][string] $ProfilePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Shape($Value, [string[]] $Keys) {
    if ($Value -isnot [System.Collections.IDictionary] -or $Value.Count -ne $Keys.Count) {
        throw "Expected an object with fields: $($Keys -join ', ')."
    }
    foreach ($key in $Value.Keys) {
        if ($key -cnotin $Keys) { throw 'Unexpected or incorrectly cased JSON field.' }
    }
}

function Read-Utc($Value) {
    $parsed = [datetimeoffset]::MinValue
    if ($Value -isnot [string] -or -not [datetimeoffset]::TryParseExact(
        $Value, "yyyy-MM-dd'T'HH:mm:ss'Z'", [cultureinfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AssumeUniversal, [ref] $parsed)) {
        throw 'Timestamps must be UTC with second precision (YYYY-MM-DDTHH:mm:ssZ).'
    }
    $parsed
}

function Read-Version($Value) {
    $parsed = [version]::new()
    if ($Value -isnot [string] -or $Value -cnotmatch '^\d{1,9}(\.\d{1,9}){3}$' -or
        -not [version]::TryParse($Value, [ref] $parsed)) {
        throw 'Expected a four-part numeric application version.'
    }
    $parsed
}

function Assert-UniqueJsonProperties([System.Text.Json.JsonElement] $Node) {
    if ($Node.ValueKind -eq 'Object') {
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $Node.EnumerateObject()) {
            if (-not $seen.Add($property.Name)) { throw 'Duplicate JSON property.' }
            Assert-UniqueJsonProperties $property.Value
        }
    } elseif ($Node.ValueKind -eq 'Array') {
        foreach ($child in $Node.EnumerateArray()) { Assert-UniqueJsonProperties $child }
    }
}

$maximum = 256KB
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$pilot = $PSCmdlet.ParameterSetName -eq 'Pilot'
if ($pilot) {
    $converted = & "$PSScriptRoot/ConvertTo-PatchEvidenceFixture.ps1" -SourcePath $SourcePath -ProfilePath $ProfilePath |
        ConvertFrom-Json -AsHashtable -DateKind String
    $FixtureJson = ConvertTo-Json -InputObject $converted.fixture -Depth 12 -Compress
}
if ($pilot -or $PSCmdlet.ParameterSetName -eq 'Json') {
    if ($utf8.GetByteCount($FixtureJson) -gt $maximum) { throw 'Fixture exceeds the 256 KiB limit.' }
    $bytes = $utf8.GetBytes($FixtureJson)
    $count = $bytes.Length
} else {
    # Read a bounded, local file only. Do not resolve PowerShell providers, wildcard paths,
    # UNC paths, device paths, or a symlink/junction that could redirect the read.
    $fullPath = [IO.Path]::GetFullPath($FixturePath)
    if ($fullPath.StartsWith('\\') -or $fullPath.StartsWith('//') -or
        [IO.Path]::GetExtension($fullPath) -cne '.json') {
        throw 'Use a local .json fixture file.'
    }
    $entry = [IO.FileInfo]::new($fullPath)
    $entryToCheck = $entry
    while ($null -ne $entryToCheck) {
        if (($entryToCheck.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Fixture file and parents must not be links or reparse points.'
        }
        $entryToCheck = if ($entryToCheck -is [IO.FileInfo]) { $entryToCheck.Directory } else { $entryToCheck.Parent }
    }
    $stream = [IO.File]::OpenRead($fullPath)
    try {
        $bytes = [byte[]]::new($maximum + 1)
        $count = $stream.ReadAtLeast($bytes, $bytes.Length, $false)
        if ($count -gt $maximum) { throw 'Fixture exceeds the 256 KiB limit.' }
    } finally { $stream.Dispose() }
}
$hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
try {
    $hash.AppendData($bytes, 0, $count)
    $inputHash = [Convert]::ToHexString($hash.GetHashAndReset()).ToLowerInvariant()
} finally { $hash.Dispose() }
$json = $utf8.GetString($bytes, 0, $count)
$document = [System.Text.Json.JsonDocument]::Parse($json)
try { Assert-UniqueJsonProperties $document.RootElement } finally { $document.Dispose() }
$inputData = ConvertFrom-Json -InputObject $json -AsHashtable -DateKind String -Depth 16 -NoEnumerate

Assert-Shape $inputData @('schema', 'asOf', 'advisory', 'devices')
$expectedSchema = if ($pilot) { 'pcst-synthetic-pilot-evidence-v1' } else { 'pcst-synthetic-patch-evidence-v1' }
if ($inputData.schema -isnot [string] -or $inputData.schema -cne $expectedSchema) {
    throw 'Only the synthetic prototype schema is supported.'
}
$asOf = Read-Utc $inputData.asOf
$earliestFresh = $asOf.AddDays(-7)
$advisory = $inputData.advisory
$advisoryFields = @('id', 'product', 'channel', 'releasedAt', 'fixedVersion')
if ($pilot) { $advisoryFields += 'publisher','architecture' }
Assert-Shape $advisory $advisoryFields
if ($advisory.id -isnot [string] -or $advisory.id -cnotmatch '\ADEMO-00[1-8]\z' -or
    (-not $pilot -and ($advisory.product -isnot [string] -or $advisory.product -cne 'Demo Browser' -or
    $advisory.channel -isnot [string] -or $advisory.channel -cne 'stable'))) {
    throw 'This prototype covers one synthetic high-risk advisory and product channel.'
}
$releasedAt = Read-Utc $advisory.releasedAt
$fixedVersion = Read-Version $advisory.fixedVersion
if ($releasedAt -gt $asOf) { throw 'Release time is later than the report time.' }
$dueAt = $releasedAt.AddDays(14)
if ($inputData.devices -isnot [array] -or $inputData.devices.Count -notin (1..100)) {
    throw 'Expected 1 to 100 explicitly scoped synthetic devices.'
}
$deviceIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

function Get-Evidence($Instance) {
    $inventoryTime = $null
    $version = $null
    $scannerTime = $null
    $hasComparableScan = $false
    $outcome = $null
    if ($null -ne $Instance.inventory) {
        Assert-Shape $Instance.inventory @('observedAt', 'coverage', 'version')
        $inventoryTime = Read-Utc $Instance.inventory.observedAt
        if ($inventoryTime -gt $asOf -or $Instance.inventory.coverage -isnot [string] -or
            $Instance.inventory.coverage -cnotin @('complete', 'incomplete')) { throw 'Invalid inventory evidence.' }
        if ($null -ne $Instance.inventory.version) { $version = Read-Version $Instance.inventory.version }
    }
    if ($null -ne $Instance.scanner) {
        Assert-Shape $Instance.scanner @('observedAt', 'checkId', 'coverage', 'outcome')
        $scannerTime = Read-Utc $Instance.scanner.observedAt
        if ($scannerTime -gt $asOf -or $Instance.scanner.checkId -isnot [string] -or $Instance.scanner.checkId -cnotmatch '^DEMO-[0-9]{3}$' -or
            $Instance.scanner.coverage -isnot [string] -or $Instance.scanner.coverage -cnotin @('complete', 'incomplete') -or
            $Instance.scanner.outcome -isnot [string] -or $Instance.scanner.outcome -cnotin @('affected', 'notDetected')) {
            throw 'Invalid scanner evidence.'
        }
        $hasComparableScan = $Instance.scanner.checkId -ceq $advisory.id -and $Instance.scanner.coverage -ceq 'complete'
        if ($hasComparableScan -and $scannerTime -ge $earliestFresh) { $outcome = $Instance.scanner.outcome }
    }

    $status = 'unknown'
    $reason = 'Missing, stale or incomplete inventory for this instance'
    $hasVersionEvidence = $null -ne $inventoryTime -and $Instance.inventory.coverage -ceq 'complete' -and $null -ne $version
    $inventoryShowsExposure = $hasVersionEvidence -and $version -lt $fixedVersion
    $scannerShowsExposure = $hasComparableScan -and $Instance.scanner.outcome -ceq 'affected'
    # Historical evidence of a missed deadline does not depend on the freshness window for current status.
    $timeliness = if (($inventoryShowsExposure -and $inventoryTime -ge $dueAt) -or
        ($scannerShowsExposure -and $scannerTime -ge $dueAt)) {
        'observedAffectedAtOrAfterDeadline'
    } else { 'unknown' }
    if ($outcome -ceq 'affected') {
        $status = 'open'
        $reason = 'Covered scanner check reports the finding'
    } elseif ($hasVersionEvidence -and $inventoryTime -ge $earliestFresh) {
        if ($inventoryShowsExposure) {
            $status = 'open'
            $reason = 'Observed version is below the fixed version'
        } elseif ($outcome -ceq 'notDetected' -and $inventoryTime -ge $releasedAt -and $scannerTime -ge $inventoryTime) {
            $status = 'verified'
            $reason = 'Fixed version and subsequent covered scanner check agree'
            if ($scannerTime -le $dueAt) { $timeliness = 'verifiedByDeadline' }
        } else {
            $reason = 'Fixed version observed; comparable post-inventory scanner proof missing'
        }
    }
    [ordered]@{
        instance = $Instance.id
        status = $status
        reason = $reason
        timeliness = $timeliness
        inventoryObservedAt = if ($null -ne $Instance.inventory) { $Instance.inventory.observedAt }
        inventoryVersion = if ($null -ne $Instance.inventory) { $Instance.inventory.version }
        inventoryCoverage = if ($null -ne $Instance.inventory) { $Instance.inventory.coverage }
        scannerObservedAt = if ($null -ne $Instance.scanner) { $Instance.scanner.observedAt }
        scannerCheckId = if ($null -ne $Instance.scanner) { $Instance.scanner.checkId }
        scannerCoverage = if ($null -ne $Instance.scanner) { $Instance.scanner.coverage }
        scannerOutcome = if ($null -ne $Instance.scanner) { $Instance.scanner.outcome }
    }
}

$devices = @(
    foreach ($device in $inputData.devices) {
        Assert-Shape $device @('id', 'instances')
        if ($device.id -isnot [string] -or $device.id -cnotmatch '^demo-device-[0-9]{2,3}$' -or
            -not $deviceIds.Add($device.id)) { throw 'Invalid or duplicate synthetic device ID.' }
        if ($device.instances -isnot [array] -or $device.instances.Count -notin (1..10)) {
            throw 'Each scoped device must declare 1 to 10 application instances.'
        }
        $instanceIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $evidence = @(
            foreach ($instance in $device.instances) {
                Assert-Shape $instance @('id', 'inventory', 'scanner')
                if ($instance.id -isnot [string] -or $instance.id -cnotmatch '^(machine|user-demo-[0-9]{2})$' -or
                    -not $instanceIds.Add($instance.id)) { throw 'Invalid or duplicate application instance ID.' }
                Get-Evidence $instance
            }
        )
        [ordered]@{
            device = $device.id
            status = if ('open' -in $evidence.status) { 'open' } elseif ('unknown' -in $evidence.status) { 'unknown' } else { 'verified' }
            instances = $evidence
        }
    }
)

$report = [ordered]@{
    schema = 'pcst-synthetic-patch-report-v1'
    fixtureSha256 = $inputHash
    asOf = $inputData.asOf
    advisory = $advisory
    dueAt = $dueAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [cultureinfo]::InvariantCulture)
    summary = [ordered]@{
        scoped = $devices.Count
        verified = @($devices | Where-Object { $_.status -eq 'verified' }).Count
        unknown = @($devices | Where-Object { $_.status -eq 'unknown' }).Count
        open = @($devices | Where-Object { $_.status -eq 'open' }).Count
    }
    devices = $devices
}
if ($pilot) {
    $report.schema = 'pcst-synthetic-pilot-report-v1'
    $report.profileSha256 = $converted.profileSha256
    $report.sourceSha256 = $converted.sourceSha256
    $report.diagnostics = $converted.diagnostics
}
$report | ConvertTo-Json -Depth 12

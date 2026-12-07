#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $SourcePath,
    [switch] $IncludeHistoryMetadata,
    [ValidateNotNullOrEmpty()][string] $ProfilePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Fields($Value, [string[]] $Names) {
    if ($Value -isnot [Collections.IDictionary] -or $Value.Count -ne $Names.Count) {
        throw "Expected an object with exactly: $($Names -join ', ')."
    }
    foreach ($key in $Value.Keys) {
        if ($key -cnotin $Names) { throw 'Unexpected or incorrectly cased field.' }
    }
}
function Assert-Array($Value, [int] $Min, [int] $Max) {
    if ($Value -isnot [array] -or $Value.Count -lt $Min -or $Value.Count -gt $Max) {
        throw "Expected a JSON array of $Min to $Max entries."
    }
}
function Assert-Token($Value, [string] $Pattern) {
    if ($Value -isnot [string] -or $Value -cnotmatch ("\A(?:$Pattern)\z")) {
        throw 'Unsupported source value or identifier in this synthetic schema.'
    }
}
function Read-Time($Value) {
    $date = [datetimeoffset]::MinValue
    if ($Value -isnot [string] -or -not [datetimeoffset]::TryParseExact(
        $Value, "yyyy-MM-dd'T'HH:mm:ss'Z'", [cultureinfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$date)) {
        throw 'Expected a UTC timestamp with second precision.'
    }
    $date
}
function Read-Version($Value) {
    Assert-Token $Value '[0-9]{1,9}(?:\.[0-9]{1,9}){3}'
    [version]::Parse($Value)
}
function Assert-UniqueFields([System.Text.Json.JsonElement] $Node) {
    if ($Node.ValueKind -eq 'Object') {
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $Node.EnumerateObject()) {
            if (-not $names.Add($property.Name)) { throw 'Duplicate JSON property.' }
            Assert-UniqueFields $property.Value
        }
    } elseif ($Node.ValueKind -eq 'Array') {
        foreach ($child in $Node.EnumerateArray()) { Assert-UniqueFields $child }
    }
}
function Read-SourceFile([string] $Path) {
    $fullPath = [IO.Path]::GetFullPath($Path)
    if ($Path.StartsWith('\\') -or $Path.StartsWith('//') -or $fullPath.StartsWith('\\') -or
        $fullPath.StartsWith('//') -or [IO.Path]::GetExtension($fullPath) -cne '.json') {
        throw 'Use a local .json file.'
    }
    $entry = [IO.FileInfo]::new($fullPath)
    if (-not $entry.Exists) { throw 'Source file not found.' }
    for ($item = $entry; $null -ne $item;) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Linked or redirected paths are not supported.'
        }
        $item = if ($item -is [IO.FileInfo]) { $item.Directory } else { $item.Parent }
    }
    $stream = $entry.OpenRead()
    try {
        $bytes = [byte[]]::new(256KB + 1)
        $count = $stream.ReadAtLeast($bytes, $bytes.Length, $false)
        if ($count -gt 256KB) { throw 'Source exceeds 256 KiB.' }
        $json = [Text.UTF8Encoding]::new($false, $true).GetString($bytes, 0, $count)
    } finally { $stream.Dispose() }
    $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        $hash.AppendData($bytes, 0, $count)
        $sourceHash = [Convert]::ToHexString($hash.GetHashAndReset()).ToLowerInvariant()
    } finally { $hash.Dispose() }
    $doc = [System.Text.Json.JsonDocument]::Parse($json)
    try { Assert-UniqueFields $doc.RootElement } finally { $doc.Dispose() }
    @{ data = (ConvertFrom-Json -InputObject $json -AsHashtable -NoEnumerate -DateKind String -Depth 16); sha256 = $sourceHash }
}
function New-KeySet {
    ,([Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal))
}
function Add-Note([string] $Source, [string] $Reason, [string] $Subject) {
    $notes.Add([ordered]@{ source = $Source; reason = $Reason; subject = $Subject })
}

$sourceFile = Read-SourceFile $SourcePath
$data = $sourceFile.data
Assert-Fields $data @('schema','asOf','scannerBatch','roster','inventory','detections','catalogue')
$pilot = $PSBoundParameters.ContainsKey('ProfilePath')
$identityFields = @()
if ($pilot) {
    if ($IncludeHistoryMetadata) { throw 'Pilot profiles support single snapshots only.' }
    Assert-Token $data.schema 'pcst-synthetic-pilot-sources-v1'
    $profileFile = Read-SourceFile $ProfilePath
    $profile = $profileFile.data
    Assert-Fields $profile @('publisher','product','architecture','channel')
    foreach ($field in @('publisher','product')) {
        Assert-Token $profile[$field] '[A-Za-z0-9][A-Za-z0-9 .-]{0,62}[A-Za-z0-9]|[A-Za-z0-9]'
    }
    Assert-Token $profile.architecture 'x64|x86|arm64'
    Assert-Token $profile.channel 'stable|beta|dev|canary'
    $identityFields = @('publisher','product')
} else {
    Assert-Token $data.schema 'pcst-synthetic-sources-v1'
}
function Assert-PilotIdentity($record) {
    foreach ($field in @('publisher','product','architecture','channel')) {
        if ($record[$field] -isnot [string] -or
            -not [string]::Equals($record[$field], $profile[$field], [StringComparison]::Ordinal)) {
            throw "Pilot identity mismatch: $field."
        }
    }
}
$asOf = Read-Time $data.asOf
Assert-Fields $data.scannerBatch @('complete','includesFixed')
if ($data.scannerBatch.complete -isnot [bool] -or $data.scannerBatch.includesFixed -isnot [bool]) {
    throw 'Scanner batch flags must be JSON Booleans.'
}
$c = $data.catalogue
$catalogueFields = @('id','product','channel','architecture','firstFix','currentFix')
if ($pilot) {
    Assert-Fields $c ($catalogueFields + 'publisher')
    Assert-PilotIdentity $c
} else {
    Assert-Fields $c $catalogueFields
    Assert-Token $c.product 'Demo Browser'
    Assert-Token $c.channel 'stable'
    Assert-Token $c.architecture 'x64'
}
Assert-Token $c.id 'DEMO-00[1-8]'
Assert-Fields $c.firstFix @('id','releasedAt','fixedVersion')
Assert-Token $c.firstFix.id 'DEMO-FIX-[0-9]{3}'
$firstTime = Read-Time $c.firstFix.releasedAt
$firstVersion = Read-Version $c.firstFix.fixedVersion
if ($firstTime -gt $asOf) { throw 'The first applicable fix is not yet available at assessment time.' }
$effectiveFix = [ordered]@{ id = $c.firstFix.id; releasedAt = $c.firstFix.releasedAt
    fixedVersion = $c.firstFix.fixedVersion; supersedes = $null }
if ($null -ne $c.currentFix) {
    Assert-Fields $c.currentFix @('id','releasedAt','fixedVersion','supersedes')
    Assert-Token $c.currentFix.id 'DEMO-FIX-[0-9]{3}'
    Assert-Token $c.currentFix.supersedes 'DEMO-FIX-[0-9]{3}'
    $currentTime = Read-Time $c.currentFix.releasedAt
    $currentVersion = Read-Version $c.currentFix.fixedVersion
    if ($c.currentFix.supersedes -cne $c.firstFix.id -or $c.currentFix.id -ceq $c.firstFix.id -or
        $currentTime -le $firstTime -or $currentTime -gt $asOf -or $currentVersion -le $firstVersion) {
        throw 'Expected a distinct, later, available successor to the first applicable fix.'
    }
    $effectiveFix = [ordered]@{ id = $c.currentFix.id; releasedAt = $c.currentFix.releasedAt
        fixedVersion = $c.currentFix.fixedVersion; supersedes = $c.currentFix.supersedes }
}

Assert-Array $data.roster 1 100
Assert-Array $data.inventory 0 1000
Assert-Array $data.detections 0 1000
$devices = [Collections.Generic.List[object]]::new()
$historyScope = [Collections.Generic.List[string]]::new()
$historyObservations = [ordered]@{}
$notes = [Collections.Generic.List[object]]::new()
$deviceIds = New-KeySet
$scanAliases = New-KeySet
$invAliases = New-KeySet
$inventoryMap = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
$detectionMap = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
# Build the denominator from the roster, never a scanner export or a display name.
foreach ($device in $data.roster) {
    Assert-Fields $device @('id','scanId','inventoryId','instances')
    Assert-Token $device.id 'demo-device-[0-9]{2,3}'
    Assert-Token $device.scanId 'demo-scan-[0-9]{2}'
    Assert-Token $device.inventoryId 'demo-inv-[0-9]{2}'
    if (-not $deviceIds.Add($device.id) -or -not $scanAliases.Add($device.scanId) -or
        -not $invAliases.Add($device.inventoryId)) { throw 'Ambiguous device alias or scoped device.' }
    Assert-Array $device.instances 1 10
    $instances = [Collections.Generic.List[object]]::new()
    foreach ($instance in $device.instances) {
        Assert-Fields $instance (@('id','architecture','channel') + $identityFields)
        Assert-Token $instance.id 'machine|user-demo-[0-9]{2}'
        if ($pilot) { Assert-PilotIdentity $instance }
        else {
            Assert-Token $instance.architecture 'x64'
            Assert-Token $instance.channel 'stable'
        }
        $target = [ordered]@{ id = $instance.id; inventory = $null; scanner = $null }
        if ($IncludeHistoryMetadata) {
            $historyScope.Add("$($device.id)/$($instance.id)/$($device.scanId)/$($device.inventoryId)/$($instance.architecture)/$($instance.channel)")
            $historyObservations["$($device.inventoryId)/$($instance.id)"] = @{ device = $device.id; instance = $instance.id }
            $historyObservations["$($device.scanId)/$($instance.id)"] = @{ device = $device.id; instance = $instance.id }
        }
        $inventoryMap.Add("$($device.inventoryId)/$($instance.id)", $target)
        $detectionMap.Add("$($device.scanId)/$($instance.id)", $target)
        $instances.Add($target)
    }
    $devices.Add([ordered]@{ id = $device.id; instances = $instances })
}

if (-not $data.scannerBatch.complete) { Add-Note 'scannerBatch' 'batch-incomplete' 'detections' }
if (-not $data.scannerBatch.includesFixed) { Add-Note 'scannerBatch' 'fixed-rows-filtered' 'detections' }
foreach ($source in @('inventory','detections')) {
    $seen = New-KeySet
    foreach ($row in $data[$source]) {
        if ($source -ceq 'inventory') {
            Assert-Fields $row (@('inventoryId','instanceId','architecture','channel','observedAt','coverage','version') + $identityFields)
            Assert-Token $row.inventoryId 'demo-inv-[0-9]{2}'
            if ($null -ne $row.version) { $null = Read-Version $row.version }
            $alias = $row.inventoryId
            $map = $inventoryMap
            $aliases = $invAliases
        } else {
            Assert-Fields $row (@('scanId','instanceId','architecture','channel','observedAt','coverage','checkId','status') + $identityFields)
            Assert-Token $row.scanId 'demo-scan-[0-9]{2}'
            Assert-Token $row.checkId 'DEMO-[0-9]{3}'
            Assert-Token $row.status 'Fixed|Active|New|ReOpened'
            $alias = $row.scanId
            $map = $detectionMap
            $aliases = $scanAliases
        }
        if ($pilot) { Assert-PilotIdentity $row }
        Assert-Token $row.instanceId 'machine|user-demo-[0-9]{2}'
        Assert-Token $row.architecture 'x64|x86|arm64'
        Assert-Token $row.channel 'stable|beta|dev|canary'
        Assert-Token $row.coverage 'complete|incomplete'
        if ((Read-Time $row.observedAt) -gt $asOf) { throw 'Future observation is not evidence.' }
        $key = "$alias/$($row.instanceId)"
        $sourceKey = if ($source -ceq 'inventory') { $key } else { "$key/$($row.checkId)" }
        # Single snapshot contract: multiple rows for the same key are ambiguous.
        # This is checked BEFORE filtering variants so a mismatched row cannot be hidden.
        if (-not $seen.Add($sourceKey)) { throw "Duplicate $source observation for synthetic installation/check." }
        if (-not $aliases.Contains($alias)) { Add-Note $source 'unmatched-alias' $key; continue }
        if ($row.architecture -cne $c.architecture -or $row.channel -cne $c.channel) {
            Add-Note $source 'variant-mismatch' $key; continue
        }
        if ($source -ceq 'detections' -and $row.checkId -cne $c.id) { Add-Note $source 'check-mismatch' $key; continue }
        if (-not $map.ContainsKey($key)) {
            throw "Source reveals an undeclared in-scope installation: $key. Correct the roster before reporting."
        }
        $target = $map[$key]
        if ($IncludeHistoryMetadata) {
            $historyObservations[$key][$source] = if ($source -ceq 'inventory') {
                [ordered]@{ observedAt = $row.observedAt; coverage = $row.coverage; version = $row.version }
            } else {
                [ordered]@{ observedAt = $row.observedAt; coverage = $row.coverage; status = $row.status }
            }
        }
        if ($source -ceq 'inventory') {
            $target.inventory = [ordered]@{ observedAt = $row.observedAt; coverage = $row.coverage; version = $row.version }
            continue
        }
        if ($row.status -ceq 'Fixed' -and (-not $data.scannerBatch.complete -or
            -not $data.scannerBatch.includesFixed -or $row.coverage -cne 'complete')) {
            Add-Note $source 'fixed-not-covered' $key; continue
        }
        if ($row.status -cne 'Fixed' -and $row.coverage -cne 'complete') {
            Add-Note $source 'positive-check-incomplete' $key
        }
        $target.scanner = [ordered]@{ observedAt = $row.observedAt; checkId = $row.checkId; coverage = $row.coverage
            outcome = if ($row.status -ceq 'Fixed') { 'notDetected' } else { 'affected' } }
    }
}
foreach ($device in $devices) {
    foreach ($instance in $device.instances) {
        $key = "$($device.id)/$($instance.id)"
        if ($null -eq $instance.inventory) { Add-Note 'inventory' 'missing-row' $key }
        if ($null -eq $instance.scanner) { Add-Note 'detections' 'missing-row' $key }
    }
}

$output = [ordered]@{
    sourceSha256 = $sourceFile.sha256
    fixture = [ordered]@{
        schema = 'pcst-synthetic-patch-evidence-v1'
        asOf = $data.asOf
        advisory = [ordered]@{ id = $c.id; product = $c.product; channel = $c.channel
            releasedAt = $c.firstFix.releasedAt; fixedVersion = $c.firstFix.fixedVersion }
        devices = $devices
    }
    currentFix = $effectiveFix
    diagnostics = $notes
}
if ($pilot) {
    $output.fixture.schema = 'pcst-synthetic-pilot-evidence-v1'
    $output.fixture.advisory.publisher = $c.publisher
    $output.fixture.advisory.architecture = $c.architecture
    $output.profileSha256 = $profileFile.sha256
}
if ($IncludeHistoryMetadata) {
    $output.history = [ordered]@{
        scope = @($historyScope | Sort-Object -CaseSensitive)
        firstFixId = $c.firstFix.id
        observations = @($historyObservations.Values)
    }
}
$output | ConvertTo-Json -Depth 12

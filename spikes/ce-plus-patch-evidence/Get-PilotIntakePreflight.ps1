#Requires -Version 7.5
[CmdletBinding()]
param([Parameter(Mandatory)][string] $PackagePath, [Parameter(Mandatory)][string] $ScopeId)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Fields($record, [string[]] $fields) {
    if ($record -isnot [Collections.IDictionary] -or $record.Count -ne $fields.Count) { throw 'Invalid object shape.' }
    foreach ($key in $record.Keys) { if ($key -cnotin $fields) { throw "Unexpected field: $key" } }
}

function Assert-UniqueKeys([Text.Json.JsonElement] $node) {
    if ($node.ValueKind -eq 'Object') {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($field in $node.EnumerateObject()) {
            if (!$seen.Add($field.Name)) { throw 'Duplicate JSON key.' }
            Assert-UniqueKeys $field.Value
        }
    } elseif ($node.ValueKind -eq 'Array') {
        foreach ($child in $node.EnumerateArray()) { Assert-UniqueKeys $child }
    }
}

function Read-PackageFile([string] $name, [string] $digest) {
    $file = [IO.FileInfo]::new([IO.Path]::Combine($root.FullName, $name))
    if (!$file.Exists -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Missing or linked file: $name" }
    $stream = $file.OpenRead()
    try {
        $bytes = [byte[]]::new(256KB + 1)
        $size = $stream.ReadAtLeast($bytes, $bytes.Length, $false)
        if ($size -gt 256KB) { throw "Oversized file: $name" }
        [Array]::Resize([ref]$bytes,$size)
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        if ($digest -and $hash -cne $digest) { throw "SHA-256 mismatch: $name" }
        $json = [Text.UTF8Encoding]::new($false,$true).GetString($bytes,0,$size)
    } finally { $stream.Dispose() }
    $doc = [Text.Json.JsonDocument]::Parse($json)
    try { Assert-UniqueKeys $doc.RootElement } finally { $doc.Dispose() }
    ConvertFrom-Json -InputObject $json -AsHashtable -NoEnumerate -DateKind String -Depth 16
}

function Read-Time($value) {
    if ($value -isnot [string]) { throw 'Expected a UTC timestamp.' }
    [datetimeoffset]::ParseExact($value,"yyyy-MM-dd'T'HH:mm:ss'Z'",[cultureinfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal)
}

try {
    $path = [IO.Path]::GetFullPath($PackagePath)
    if ($path -match '^(\\\\|//)' -or $PackagePath -match '^(\\\\|//)') { throw 'Expected a local directory.' }
    $root = [IO.DirectoryInfo]::new($path)
    for ($dir = $root; $null -ne $dir; $dir = $dir.Parent) {
        if (!$dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Missing or linked directory.' }
    }
    $roles = @('roster','inventory','scanner','vendor')
    $files = @('manifest.json') + @($roles | ForEach-Object { "$_.json" })
    foreach ($entry in $root.EnumerateFileSystemInfos()) {
        if ([Array]::IndexOf($files, $entry.Name) -lt 0) { throw "Unexpected package entry: $($entry.Name)" }
    }
    $manifest = Read-PackageFile 'manifest.json' ''
    Assert-Fields $manifest @('schema','scopeId','windowStart','windowEnd','requiredRoles','sources')
    if ($manifest.schema -isnot [string] -or -not [string]::Equals($manifest.schema, 'pcst-synthetic-intake-v1', [StringComparison]::Ordinal) -or $ScopeId -cnotmatch '\Ascope-[0-9]{2}\z' -or
        $manifest.scopeId -isnot [string] -or -not [string]::Equals($manifest.scopeId, $ScopeId, [StringComparison]::Ordinal)) { throw 'Invalid schema or scope.' }
    $start = Read-Time $manifest.windowStart
    $end = Read-Time $manifest.windowEnd
    if ($start -gt $end) { throw 'Reversed observation window.' }
    foreach ($list in @('requiredRoles','sources')) {
        if ($manifest[$list] -isnot [array] -or $manifest[$list].Count -ne $roles.Count) { throw "Incomplete $list." }
    }
    $gaps = [Collections.Generic.List[string]]::new()
    foreach ($role in $roles) {
        if ([Array]::IndexOf($manifest.requiredRoles, $role) -lt 0) { throw "Missing required role: $role" }
        $matchesForRole = @($manifest.sources | Where-Object { $_.role -is [string] -and [string]::Equals($_.role, $role, [StringComparison]::Ordinal) })
        if ($matchesForRole.Count -ne 1) { throw "Expected one manifest entry for $role." }
        $source = $matchesForRole[0]
        Assert-Fields $source @('role','file','sha256','expectedCount','coverage','knownGaps')
        if ($source.role -isnot [string] -or $source.file -isnot [string] -or -not [string]::Equals($source.file, "$role.json", [StringComparison]::Ordinal) -or
            $source.sha256 -isnot [string] -or $source.sha256 -cnotmatch '\A[0-9a-f]{64}\z') { throw "Invalid binding: $role" }
        $data = Read-PackageFile "$role.json" $source.sha256
        Assert-Fields $data @('role','scopeId','observedAt','rows')
        $time = Read-Time $data.observedAt
        if ($data.role -isnot [string] -or -not [string]::Equals($data.role, $role, [StringComparison]::Ordinal) -or $data.scopeId -isnot [string] -or
            -not [string]::Equals($data.scopeId, $ScopeId, [StringComparison]::Ordinal) -or $time -lt $start -or $time -gt $end) { throw "Source identity or window mismatch: $role" }
        if ($data.rows -isnot [array] -or $source.expectedCount -isnot [long] -or
            $source.expectedCount -ne $data.rows.Count) { throw "Row count mismatch: $role" }
        if ($role -ceq 'roster') {
            $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            if (!$data.rows.Count) { throw 'Empty roster.' }
            foreach ($id in $data.rows) {
                if ($id -isnot [string] -or $id -cnotmatch '\Ademo-device-[0-9]{2}\z' -or !$ids.Add($id)) { throw 'Invalid roster ID.' }
            }
        }
        if ($source.coverage -isnot [string] -or $source.coverage -cnotin @('complete','incomplete') -or
            $source.knownGaps -isnot [array]) { throw "Invalid coverage: $role" }
        foreach ($gap in $source.knownGaps) {
            if ($gap -isnot [string] -or [string]::IsNullOrWhiteSpace($gap)) { throw 'Invalid gap.' }
        }
        if ($source.coverage -ceq 'incomplete' -or $source.knownGaps.Count) { $gaps.Add($role) }
    }
    $status = if ($gaps.Count) { 'INCOMPLETE' } else { 'READY' }
    [pscustomobject]@{status=$status;scopeId=$ScopeId;rosterCount=$ids.Count;incompleteRoles=$gaps} | ConvertTo-Json -Compress
    if ($gaps.Count) { exit 2 }
} catch {
    [pscustomobject]@{status='BLOCKED';reason=$_.Exception.Message} | ConvertTo-Json -Compress
    exit 1
}

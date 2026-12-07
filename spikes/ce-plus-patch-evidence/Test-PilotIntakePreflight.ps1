#Requires -Version 7.5
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Directory]::CreateTempSubdirectory('pcst-intake-')
$entry = Join-Path $PSScriptRoot 'Get-PilotIntakePreflight.ps1'
$pwsh = (Get-Process -Id $PID).Path
function Write-Json($name,$value) {
    [IO.File]::WriteAllText((Join-Path $root.FullName $name),(ConvertTo-Json -InputObject $value -Depth 8))
}
function Assert-Case($name,$status,$code,$scope = 'scope-01') {
    $result = & $pwsh -NoProfile -NonInteractive -File $entry -PackagePath $root.FullName -ScopeId $scope
    $exitCode = $LASTEXITCODE
    $report = $result | ConvertFrom-Json
    if ($exitCode -ne $code -or $report.status -cne $status) { throw "$name expected $status/$code, got $exitCode $result" }
    if ($status -ceq 'READY' -and $report.rosterCount -ne 1) { throw 'Incorrect roster count.' }
    if ($status -ceq 'INCOMPLETE' -and $report.incompleteRoles -cnotcontains 'scanner') { throw 'Scanner gap lost.' }
    "$name $status exit=$exitCode"
}
try {
    $roles = @('roster','inventory','scanner','vendor')
    $sources = foreach ($role in $roles) {
        $rows = @('demo-device-01')
        if ($role -ne 'roster') { $rows = @(@{fixtureId="demo-$role-01"}) }
        $file = "$role.json"
        Write-Json $file @{role=$role;scopeId='scope-01';observedAt='2026-11-01T12:00:00Z';rows=$rows}
        @{role=$role;file=$file;sha256=(Get-FileHash (Join-Path $root.FullName $file)).Hash.ToLowerInvariant()
            expectedCount=1;coverage='complete';knownGaps=@()}
    }
    $manifest = @{schema='pcst-synthetic-intake-v1';scopeId='scope-01';windowStart='2026-11-01T00:00:00Z'
        windowEnd='2026-11-01T12:00:00Z';requiredRoles=$roles;sources=$sources}
    Assert-Case 'Missing manifest' BLOCKED 1
    Write-Json 'manifest.json' $manifest
    Assert-Case 'Clean package' READY 0
    Assert-Case 'Wrong requested scope' BLOCKED 1 'scope-02'
    $manifest.scopeId = 'scope-03'
    Write-Json 'manifest.json' $manifest
    Assert-Case 'Different manifest scope' BLOCKED 1
    $manifest.scopeId = 'scope-01'

    $scannerPath = Join-Path $root.FullName 'scanner.json'
    $scanner = [IO.File]::ReadAllText($scannerPath) | ConvertFrom-Json -AsHashtable -DateKind String
    foreach ($sourceScope in @('scope-04','scope-01')) {
        $scanner.scopeId = $sourceScope
        Write-Json 'scanner.json' $scanner
        $sources[2].sha256 = (Get-FileHash $scannerPath).Hash.ToLowerInvariant()
        Write-Json 'manifest.json' $manifest
        if ($sourceScope -eq 'scope-04') { Assert-Case 'Different scanner scope with matching digest' BLOCKED 1 }
    }
    Write-Json 'second-manifest.json' $manifest
    Assert-Case 'Extra manifest' BLOCKED 1
    [IO.File]::Delete((Join-Path $root.FullName 'second-manifest.json'))
    $sources[2].knownGaps = @('Fictional offline copy')
    Write-Json 'manifest.json' $manifest
    Assert-Case 'Declared scanner gap' INCOMPLETE 2
    $sources[2].knownGaps = @()
    $sources[2].expectedCount = 2
    Write-Json 'manifest.json' $manifest
    Assert-Case 'Incorrect scanner count' BLOCKED 1
    $sources[2].expectedCount = 1
    $manifest.sources = @($sources[0],$sources[1],$sources[2],$sources[2])
    Write-Json 'manifest.json' $manifest
    Assert-Case 'Duplicate source declaration' BLOCKED 1
    $manifest.sources = $sources
    $manifest.windowEnd = '2026-11-01T11:00:00Z'
    Write-Json 'manifest.json' $manifest
    Assert-Case 'Out-of-window snapshot' BLOCKED 1
    $manifest.windowEnd = '2026-11-01T12:00:00Z'
    Write-Json 'manifest.json' $manifest
    $file = Join-Path $root.FullName 'inventory.json'
    [IO.File]::AppendAllText($file," ")
    Assert-Case 'Changed bytes' BLOCKED 1
    [IO.File]::Delete($file)
    Assert-Case 'Omitted inventory file' BLOCKED 1
} finally { $root.Delete($true) }

# Report suite success after every assertion and cleanup has completed.
exit 0

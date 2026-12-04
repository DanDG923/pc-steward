param(
    [Parameter(Mandatory)][string]$RepositoryRoot,
    [Parameter(Mandatory)][string]$WorkRoot
)

# ADR-032 revision 2 §12: scripts/Start-PCStewardRelease.ps1 under Windows PowerShell 5.1. It parses, and its version edit
# (the foreach over $edit, run here alone on copies of this repository's files) changes only VersionPrefix and adds one
# STATUS paragraph, keeping each file's encoding and line endings. Nothing here talks to git or GitHub.
$ErrorActionPreference = 'Stop'
$script = Join-Path $RepositoryRoot 'scripts\Start-PCStewardRelease.ps1'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$errors)
$loop = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.ForEachStatementAst] -and $node.Variable.VariablePath.UserPath -ceq 'edit' }, $true))

function Read-Bytes([string]$Path) { , [IO.File]::ReadAllBytes($Path) }
function Get-Shape([byte[]]$Bytes) {
    $bom = $Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF
    $text = [Text.Encoding]::UTF8.GetString($Bytes, $(if ($bom) { 3 } else { 0 }), $Bytes.Length - $(if ($bom) { 3 } else { 0 }))
    @{ bom = $bom; crlf = $text.Contains("`r`n"); text = $text }
}

$tree = Join-Path $WorkRoot 'tree'
New-Item -ItemType Directory -Path (Join-Path $tree 'docs') | Out-Null
$propsPath = Join-Path $tree 'Directory.Build.props'
$statusPath = Join-Path $tree 'docs\STATUS.md'
Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'Directory.Build.props') -Destination $propsPath
Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'docs\STATUS.md') -Destination $statusPath
$propsBefore = Get-Shape (Read-Bytes $propsPath)
$statusBefore = Get-Shape (Read-Bytes $statusPath)
$baseVersion = [regex]::Match($propsBefore.text, '<VersionPrefix>([0-9]+\.[0-9]+\.[0-9]+)</VersionPrefix>').Groups[1].Value
$parts = $baseVersion.Split('.')
$Version = '{0}.{1}.{2}' -f $parts[0], $parts[1], ([int]$parts[2] + 1)
$Notes = 'Carries the "quoted" fixes (#1) and $notAVariable.'

$edited = $null
if ($loop.Count -eq 1) {
    Invoke-Expression $loop[0].Extent.Text
    $propsAfter = Get-Shape (Read-Bytes $propsPath)
    $statusAfter = Get-Shape (Read-Bytes $statusPath)
    $newline = if ($statusBefore.crlf) { "`r`n" } else { "`n" }
    $date = (Get-Date).ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    $edited = [ordered]@{
        propsExact = $propsAfter.text -ceq $propsBefore.text.Replace("<VersionPrefix>$baseVersion</VersionPrefix>", "<VersionPrefix>$Version</VersionPrefix>")
        propsChanged = $propsAfter.text -cne $propsBefore.text
        propsShapeKept = $propsAfter.bom -eq $propsBefore.bom -and $propsAfter.crlf -eq $propsBefore.crlf
        statusExact = $statusAfter.text -ceq "**Release $Version ($date; version number only).** VersionPrefix $Version. $Notes$newline$newline$($statusBefore.text)"
        statusShapeKept = $statusAfter.bom -eq $statusBefore.bom -and $statusAfter.crlf -eq $statusBefore.crlf
    }
}

# A VersionPrefix that is not the one in the file changes nothing, and the script refuses.
Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'Directory.Build.props') -Destination $propsPath -Force
$staleRefused = $false
$baseVersion = '999.999.999'
if ($loop.Count -eq 1) {
    try { Invoke-Expression $loop[0].Extent.Text } catch { $staleRefused = $_.Exception.Message.Contains('did not change') }
}

[IO.File]::WriteAllText((Join-Path $WorkRoot 'results.json'), ([ordered]@{
            edition = $PSVersionTable.PSEdition
            parseErrors = @($errors | ForEach-Object { $_.Message })
            editLoops = $loop.Count
            edited = $edited
            staleRefused = $staleRefused
        } | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))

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

# Codex review of PR #178 (P1): Assert-PCStewardVersionChange, run alone (with the script's own git helpers) against a
# throwaway clone whose origin has a phase/4-beta branch. Only a single commit on top of the branch that changes exactly
# VersionPrefix and adds the STATUS entry at the top passes; each other shape is refused.
$functions = @{}
foreach ($name in 'Invoke-PCStewardTool', 'Invoke-PCStewardGit', 'Get-PCStewardVersionPrefix', 'Assert-PCStewardVersionChange', 'Remove-PCStewardCheckout') {
    $definition = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name }, $true))
    $functions[$name] = $definition.Count
    if ($definition.Count -eq 1) { Invoke-Expression $definition[0].Extent.Text }
}
$versionChange = $null
$checkoutCleanup = $null
if (@($functions.Values | Where-Object { $_ -ne 1 }).Count -eq 0) {
    $identity = @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false')
    function Invoke-FixtureGit([string]$Repository, [string[]]$Arguments) {
        $output = & git -C $Repository @identity @Arguments
        if ($LASTEXITCODE -ne 0) { throw "fixture git $($Arguments -join ' ') failed ($LASTEXITCODE)." }
        (@($output) -join "`n").Trim()
    }
    $seed = Join-Path $WorkRoot 'seed'
    New-Item -ItemType Directory -Path (Join-Path $seed 'docs'), (Join-Path $seed 'scripts') | Out-Null
    $null = Invoke-FixtureGit $WorkRoot @('init', '--quiet', '--initial-branch=phase/4-beta', $seed)
    Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'Directory.Build.props') -Destination (Join-Path $seed 'Directory.Build.props')
    Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'docs\STATUS.md') -Destination (Join-Path $seed 'docs\STATUS.md')
    [IO.File]::WriteAllText((Join-Path $seed 'scripts\Publish.ps1'), "'publisher'`n")
    $null = Invoke-FixtureGit $seed @('add', '--all')
    $null = Invoke-FixtureGit $seed @('commit', '--quiet', '-m', 'base')
    $repositoryRoot = Join-Path $WorkRoot 'clone'
    $null = Invoke-FixtureGit $WorkRoot @('clone', '--quiet', $seed, $repositoryRoot)
    $releaseBranch = 'phase/4-beta'
    $propsPath = Join-Path $repositoryRoot 'Directory.Build.props'
    $statusPath = Join-Path $repositoryRoot 'docs\STATUS.md'
    $baseVersion = [regex]::Match([IO.File]::ReadAllText($propsPath), '<VersionPrefix>([0-9]+\.[0-9]+\.[0-9]+)</VersionPrefix>').Groups[1].Value
    $parts = $baseVersion.Split('.')
    $Version = '{0}.{1}.{2}' -f $parts[0], $parts[1], ([int]$parts[2] + 1)
    $Notes = 'Fixture release.'
    # Each case starts from the branch head, makes the script's own version edit, then changes something more (or not).
    function New-FixtureCommit([scriptblock]$Extra, [string]$From = 'origin/phase/4-beta') {
        $null = Invoke-FixtureGit $repositoryRoot @('checkout', '--quiet', '--detach', $From)
        if ($From -ceq 'origin/phase/4-beta') { Invoke-Expression $loop[0].Extent.Text }
        & $Extra
        $null = Invoke-FixtureGit $repositoryRoot @('add', '--all')
        $null = Invoke-FixtureGit $repositoryRoot @('commit', '--quiet', '--allow-empty', '-m', 'version')
        Invoke-FixtureGit $repositoryRoot @('rev-parse', 'HEAD')
    }
    function Test-FixtureCommit([string]$Commit) {
        try { Assert-PCStewardVersionChange $Commit; [ordered]@{ accepted = $true; message = '' } }
        catch { [ordered]@{ accepted = $false; message = $_.Exception.Message } }
    }
    $good = New-FixtureCommit {}
    $versionChange = [ordered]@{
        good = Test-FixtureCommit $good
        extraFile = Test-FixtureCommit (New-FixtureCommit { [IO.File]::AppendAllText((Join-Path $repositoryRoot 'scripts\Publish.ps1'), "'changed'`n") })
        moreProps = Test-FixtureCommit (New-FixtureCommit { [IO.File]::WriteAllText($propsPath, [IO.File]::ReadAllText($propsPath).Replace('<VersionSuffix>', '<!-- changed --><VersionSuffix>')) })
        statusMiddle = Test-FixtureCommit (New-FixtureCommit { [IO.File]::AppendAllText($statusPath, "Changed at the end.`n") })
        stacked = Test-FixtureCommit (New-FixtureCommit {} $good)
    }

    # Releases 0.1.21 and 0.1.22: OneDrive marks folders read-only, so git deleted the temporary checkout but not its record
    # under .git\worktrees. Two checkouts get read-only records like that: git alone fails on one (the control), and
    # Remove-PCStewardCheckout removes the other without a warning.
    function New-FixtureCheckout([string]$Name) {
        $path = Join-Path $WorkRoot $Name
        $null = Invoke-FixtureGit $repositoryRoot @('worktree', 'add', '--quiet', '--detach', $path, 'origin/phase/4-beta')
        $null = Invoke-FixtureGit $path @('commit', '--quiet', '--allow-empty', '-m', 'in the checkout')
        $record = Invoke-FixtureGit $path @('rev-parse', '--absolute-git-dir')
        foreach ($folder in @(Get-Item -LiteralPath $record -Force) + @(Get-ChildItem -LiteralPath $record -Recurse -Force -Directory)) {
            $folder.Attributes = $folder.Attributes -bor [IO.FileAttributes]::ReadOnly
        }
        @{ path = $path; record = $record }
    }
    $control = New-FixtureCheckout 'checkout-control'
    $ErrorActionPreference = 'Continue'
    & git -C $repositoryRoot worktree remove --force $control.path 2>$null
    $controlExit = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $cleaned = New-FixtureCheckout 'checkout-cleaned'
    $warnings = @(Remove-PCStewardCheckout $cleaned.path 3>&1)
    $checkoutCleanup = [ordered]@{
        controlFailed = $controlExit -ne 0 -and (Test-Path -LiteralPath $control.record)
        checkoutRemoved = -not (Test-Path -LiteralPath $cleaned.path)
        recordRemoved = -not (Test-Path -LiteralPath $cleaned.record)
        warnings = @($warnings | ForEach-Object { "$_" })
    }
}

[IO.File]::WriteAllText((Join-Path $WorkRoot 'results.json'), ([ordered]@{
            edition = $PSVersionTable.PSEdition
            parseErrors = @($errors | ForEach-Object { $_.Message })
            editLoops = $loop.Count
            edited = $edited
            staleRefused = $staleRefused
            functions = $functions
            versionChange = $versionChange
            checkoutCleanup = $checkoutCleanup
        } | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))

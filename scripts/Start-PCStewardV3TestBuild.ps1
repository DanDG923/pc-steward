[CmdletBinding()]
param(
    # The open pull request into v3/ce-plus to merge first, when v3/ce-plus can't build signed test MSIs yet (for example 196).
    # Only one named here is ever merged, and only if the owner opened it from a branch of this repository (never a fork).
    [int]$PullRequest,
    # Where the downloaded payload and the signed MSI go: a new v3-test-<time> folder inside it.
    # Default: %LOCALAPPDATA%\PCSteward-Release.
    [string]$WorkRoot,
    # Only read and report where things stand. Nothing is merged, started or signed.
    [switch]$CheckOnly,
    # The pc-steward clone to use. Default: the clone this script is in, else the current folder. The script fetches what it
    # needs and works in separate checkouts, so the clone's own branch and files are left as they are (no pull needed).
    [string]$RepositoryRoot
)

# Owner decision 2026-12-09 (ADR-037 amendment 1 item 4): one command for a signed TEST MSI of v3/ce-plus, for the settings-fix
# VM run (docs/review/ADR-037_VM_RUNBOOK.md). Run it in Windows PowerShell 5.1 as the owner, not elevated, from this
# repository, with the GitHub CLI (gh) signed in and the YubiKey to hand. It runs the reviewed steps in order and checks each:
#   1. If v3/ce-plus can't build signed test MSIs yet, the pull request named by -PullRequest that brings that change is
#      merged into v3/ce-plus (never into phase/4-beta) once its checks pass, at exactly the commit checked here. Starting the
#      script with that number is the owner's go-ahead (owner request 2026-12-09: "literally all I do is the yubi bit").
#      Codex security review on PR #196: the repository is public, so a pull request is never picked by its contents alone.
#      It must be named, opened by the owner and come from a branch of this repository, not a fork.
#   2. release-payload.yml on v3/ce-plus at exactly the branch's head, waited for. A green run at that commit is reused.
#   3. Its pc-steward-release-payload artefact is downloaded and must have the SHA-256 GitHub recorded.
#   4. New-PCStewardRelease.ps1 from a checkout of exactly that commit checks the run and the payload again and signs with the
#      YubiKey (PIN and a touch per signature).
# It never publishes: it never runs Publish-PCStewardRelease.ps1, publish-release.yml or Start-PCStewardRelease.ps1, and
# those accept phase/4-beta only anyway. The MSI's version ends in -ce-plus-test. Install it in the test VM only.
# It can run from a copy outside the clone (see RELEASING.md); it never pulls or changes the clone's checked-out branch.
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this script in Windows PowerShell 5.1 (powershell.exe).' }
foreach ($module in @('Management', 'Utility')) {
    $manifest = [IO.Path]::Combine($PSHOME, 'Modules', "Microsoft.PowerShell.$module", "Microsoft.PowerShell.$module.psd1")
    if (Test-Path -LiteralPath $manifest) { Import-Module $manifest -Force }
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this script from a normal (not elevated) PowerShell window.' }

$repository = 'DanDG923/pc-steward'
$owner = 'DanDG923'
$testBranch = 'v3/ce-plus'
$payloadWorkflow = 'release-payload.yml'
$artifactName = 'pc-steward-release-payload'
$testSuffix = 'ce-plus-test'
# The clone: given, or the one this script is in, or the current folder; it must be this repository's clone.
# Any usual form of this repository's address: https or ssh, with or without .git or a trailing slash, any letter case.
$originPattern = '\A(https://(www\.)?github\.com/|git@github\.com:|ssh://git@github\.com/)DanDG923/pc-steward(\.git)?/?\z'
function Test-PCStewardClone([string]$Path) {
    if (!$Path -or !(Test-Path -LiteralPath $Path -PathType Container)) { return $false }
    $ErrorActionPreference = 'Continue'
    # No Select-Object -First here: stopping the pipeline early stops git and spoils its exit code (Windows PowerShell 5.1).
    $url = @(& git -C $Path remote get-url origin 2>$null)
    return $url.Count -ge 1 -and ([string]$url[0]).Trim() -imatch $originPattern
}
if ($RepositoryRoot) { $repositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot) }
elseif (Test-PCStewardClone (Split-Path -Parent $PSScriptRoot)) { $repositoryRoot = Split-Path -Parent $PSScriptRoot }
else { $repositoryRoot = (Get-Location).ProviderPath }
if (!(Test-PCStewardClone $repositoryRoot)) { throw "$repositoryRoot is not a clone of https://github.com/$repository. Run this from your pc-steward folder, or give -RepositoryRoot <that folder>." }
$releaseFolder = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'PCSteward-Release'
$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss', [Globalization.CultureInfo]::InvariantCulture)
if (!$WorkRoot) { $WorkRoot = $releaseFolder }
$work = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) "v3-test-$stamp"
if (Test-Path -LiteralPath $work) { throw "The work folder already exists: $work. Run the command again." }

# git and gh, with their exit codes checked. Their error output goes straight to the window (never redirected: under
# Windows PowerShell 5.1 a redirected native error line becomes a terminating error).
function Invoke-PCStewardTool([string]$Tool, [string[]]$Arguments) {
    $output = & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Tool $(@($Arguments | Select-Object -First 4) -join ' ') failed (exit code $LASTEXITCODE)." }
    return (@($output) -join "`n")
}
function Invoke-PCStewardGit([string[]]$Arguments) { (Invoke-PCStewardTool 'git' (@('-C', $repositoryRoot) + $Arguments)).Trim() }
function Invoke-PCStewardGh([string[]]$Arguments) { Invoke-PCStewardTool 'gh' $Arguments }
function Get-PCStewardJson([string[]]$Arguments) {
    # Assigned first: Windows PowerShell 5.1 passes a JSON array down a pipeline as one object.
    $parsed = (Invoke-PCStewardGh $Arguments) | ConvertFrom-Json
    return , @($parsed)
}
function Get-PCStewardFileSha256([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create(); $stream = [IO.File]::OpenRead($Path)
    try { [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') } finally { $stream.Dispose(); $sha.Dispose() }
}
# Whether a commit can build a signed test MSI: its payload workflow and signing script accept v3/ce-plus, and its version
# says it is a test build.
function Test-PCStewardTestBuildCommit([string]$Commit) {
    $workflow = Invoke-PCStewardGit @('show', "${Commit}:.github/workflows/$payloadWorkflow")
    $signing = Invoke-PCStewardGit @('show', "${Commit}:scripts/New-PCStewardRelease.ps1")
    $props = Invoke-PCStewardGit @('show', "${Commit}:Directory.Build.props")
    return $workflow.Contains("refs/heads/$testBranch") -and $signing.Contains("'$testBranch'") -and $props.Contains("<VersionSuffix>$testSuffix</VersionSuffix>")
}
function Get-PCStewardLatestRunId {
    $runs = Get-PCStewardJson @('run', 'list', '--repo', $repository, '--workflow', $payloadWorkflow, '--limit', '20', '--json', 'databaseId')
    $ids = @($runs | ForEach-Object { [long]$_.databaseId })
    if ($ids.Count -eq 0) { return [long]0 }
    return ($ids | Measure-Object -Maximum).Maximum
}
function Remove-PCStewardCheckout([string]$Path) {
    $ErrorActionPreference = 'Continue'
    & git -C $repositoryRoot worktree remove --force $Path 2>$null
    & git -C $repositoryRoot worktree prune 2>$null
    if (Test-Path -LiteralPath $Path) { Write-Warning "Could not remove the temporary checkout $Path. Delete that folder later, then run: git worktree prune" }
}

# Preflight: this repository and gh signed in.
$origin = Invoke-PCStewardGit @('remote', 'get-url', 'origin')
if ($origin -inotmatch $originPattern) { throw "origin is $origin, not https://github.com/$repository." }
$null = Invoke-PCStewardGh @('auth', 'status')

# Where things stand.
$null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', $testBranch)
$head = Invoke-PCStewardGit @('rev-parse', "origin/$testBranch")
$ready = Test-PCStewardTestBuildCommit $head
$merge = $null
if (!$ready) {
    if (!$PullRequest) { throw "$testBranch can't build signed test MSIs yet. Run again with -PullRequest <number> of your pull request that brings that change." }
    $open = Get-PCStewardJson @('pr', 'list', '--repo', $repository, '--base', $testBranch, '--state', 'open', '--json', 'number,headRefName,headRefOid,title,url,isDraft,isCrossRepository,author')
    # Only the named pull request, opened by the owner from a branch of this repository (a fork's can't be merged by this).
    $open = @($open | Where-Object { [int]$_.number -eq $PullRequest -and $_.isCrossRepository -eq $false -and [string]$_.author.login -ceq $owner })
    $candidates = @()
    foreach ($pr in $open) {
        $null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', "refs/pull/$($pr.number)/head")
        if (Test-PCStewardTestBuildCommit ([string]$pr.headRefOid)) { $candidates += $pr }
    }
    if ($candidates.Count -ne 1) { throw "Pull request #$PullRequest is not an open pull request into $testBranch, opened by $owner from this repository, that lets it build signed test MSIs." }
    $merge = $candidates[0]
}

Write-Host ''
Write-Host "Signed TEST build of $testBranch for the settings-fix VM run. It is never published."
if ($merge) {
    Write-Host "First, pull request #$($merge.number) ($($merge.title)) is merged into $testBranch once its checks pass:"
    Write-Host "  $($merge.url)"
} else {
    Write-Host "$testBranch is at $(Invoke-PCStewardGit @('log', '-1', '--format=%h %s', $head))."
}
Write-Host "Then: $payloadWorkflow builds the branch head, its payload is downloaded and checked, and New-PCStewardRelease.ps1"
Write-Host "signs the MSI with the YubiKey (PIN and a touch per signature). The signed files go in $work."
if ($CheckOnly) { Write-Host 'CheckOnly: nothing was changed.'; return }

# 1. The merge into v3/ce-plus, of exactly the commit checked above.
if ($merge) {
    $prNumber = [string]$merge.number
    $prHead = [string]$merge.headRefOid
    if ($merge.isDraft) { $null = Invoke-PCStewardGh @('pr', 'ready', $prNumber, '--repo', $repository) }
    Write-Host "Waiting for the checks on pull request #$prNumber (Windows CI takes a while)."
    for ($attempt = 0; ; $attempt++) {
        $rollup = @((Invoke-PCStewardGh @('pr', 'view', $prNumber, '--repo', $repository, '--json', 'statusCheckRollup') | ConvertFrom-Json).statusCheckRollup)
        if ($rollup.Count -gt 0) { break }
        if ($attempt -ge 40) { throw "No checks started on pull request #$prNumber within 10 minutes. Check it on GitHub, then run this script again." }
        Start-Sleep -Seconds 15
    }
    & gh pr checks $prNumber --repo $repository --watch --fail-fast --interval 30
    if ($LASTEXITCODE -ne 0) { throw "The checks on pull request #$prNumber did not pass. Nothing was merged." }
    $null = Invoke-PCStewardGh @('pr', 'merge', $prNumber, '--repo', $repository, '--merge', '--match-head-commit', $prHead)
    $null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', $testBranch)
    $head = Invoke-PCStewardGit @('rev-parse', "origin/$testBranch")
    if (!(Test-PCStewardTestBuildCommit $head)) { throw "$testBranch is now at $head, which still can't build signed test MSIs. Check the branch." }
}
$commit = $head
Write-Host "Test build commit: $commit"

# 2. The payload, built from exactly that commit on v3/ce-plus. A green or running run at the commit is reused.
$runs = Get-PCStewardJson @('run', 'list', '--repo', $repository, '--workflow', $payloadWorkflow, '--branch', $testBranch, '--event', 'workflow_dispatch', '--limit', '20', '--json', 'databaseId,headSha,status,conclusion')
$atCommit = @($runs | Where-Object { [string]$_.headSha -ceq $commit -and ([string]$_.conclusion -ceq 'success' -or [string]$_.status -cne 'completed') } | Sort-Object { [long]$_.databaseId } -Descending)
if ($atCommit.Count -gt 0) {
    $runId = [long]$atCommit[0].databaseId
    Write-Host "Using release-payload run $runId at that commit."
} else {
    $before = Get-PCStewardLatestRunId
    $null = Invoke-PCStewardGh @('workflow', 'run', $payloadWorkflow, '--repo', $repository, '--ref', $testBranch)
    $runId = $null
    for ($attempt = 0; !$runId; $attempt++) {
        Start-Sleep -Seconds 5
        $listed = Get-PCStewardJson @('run', 'list', '--repo', $repository, '--workflow', $payloadWorkflow, '--event', 'workflow_dispatch', '--limit', '20', '--json', 'databaseId,headSha,headBranch')
        $new = @($listed | Where-Object { [long]$_.databaseId -gt $before } | Sort-Object { [long]$_.databaseId })
        if ($new.Count -gt 0) {
            if ([string]$new[0].headSha -cne $commit -or [string]$new[0].headBranch -cne $testBranch) { throw "Run $($new[0].databaseId) builds $($new[0].headSha) on $($new[0].headBranch), not $commit ($testBranch moved). Run this script again." }
            $runId = [long]$new[0].databaseId
        }
        if ($attempt -ge 36 -and !$runId) { throw "$payloadWorkflow was started but no run appeared within 3 minutes. Check the Actions page, then run this script again." }
    }
}
Write-Host "Waiting for the payload build (run $runId): https://github.com/$repository/actions/runs/$runId"
& gh run watch $runId --repo $repository --exit-status --interval 30
if ($LASTEXITCODE -ne 0) { throw "The payload build (run $runId) did not finish successfully. Fix the cause, then run this script again." }
$run = Invoke-PCStewardGh @('api', "repos/$repository/actions/runs/$runId") | ConvertFrom-Json
if ([string]$run.path -cne ".github/workflows/$payloadWorkflow" -or [string]$run.event -cne 'workflow_dispatch' -or [string]$run.head_branch -cne $testBranch -or [string]$run.head_sha -cne $commit -or [string]$run.conclusion -cne 'success') { throw "Run $runId is not a green release-payload run of $commit on $testBranch." }

# 3. The artefact zip, byte for byte as GitHub stored it (gh writes it to a file; a PowerShell pipeline would re-encode it).
$artifacts = Invoke-PCStewardGh @('api', "repos/$repository/actions/runs/$runId/artifacts") | ConvertFrom-Json
$artifact = @($artifacts.artifacts | Where-Object { $_.name -ceq $artifactName })
if ($artifact.Count -ne 1 -or $artifact[0].expired) { throw "Run $runId has no single, unexpired $artifactName artefact." }
if ([string]$artifact[0].digest -notmatch '\Asha256:([0-9a-fA-F]{64})\z') { throw 'GitHub publishes no SHA-256 digest for the artefact.' }
$expectedZip = $Matches[1].ToUpperInvariant()
$null = New-Item -ItemType Directory -Path $work
$zip = Join-Path $work "$artifactName-$runId.zip"
$downloadErrors = Join-Path $work 'download-errors.txt'
$download = Start-Process -FilePath 'gh' -ArgumentList @('api', "repos/$repository/actions/artifacts/$($artifact[0].id)/zip") -RedirectStandardOutput $zip -RedirectStandardError $downloadErrors -NoNewWindow -Wait -PassThru
if ($download.ExitCode -ne 0) { throw "Downloading the artefact failed (exit code $($download.ExitCode)); see $downloadErrors." }
Remove-Item -LiteralPath $downloadErrors -Force
$zipHash = Get-PCStewardFileSha256 $zip
if ($zipHash -cne $expectedZip) { throw "The downloaded zip's SHA-256 $zipHash is not the artefact's $expectedZip. Run this script again." }
Write-Host "Downloaded the payload ($zipHash)."

# 4. Sign with that commit's own New-PCStewardRelease.ps1, from a clean checkout of exactly that commit.
$checkout = Join-Path $releaseFolder "v3-test-checkout-$stamp"
$null = Invoke-PCStewardGit @('worktree', 'add', '--detach', $checkout, $commit)
$signingScript = Join-Path $checkout 'scripts\New-PCStewardRelease.ps1'
$signed = Join-Path $work 'signed'
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
Write-Host 'Signing. Have the YubiKey ready: its PIN, then a touch for each signature.'
& $windowsPowerShell -NoProfile -ExecutionPolicy Bypass -File $signingScript -PayloadZip $zip -RunId $runId -OutputRoot $signed
if ($LASTEXITCODE -ne 0) { throw "Signing did not finish (exit code $LASTEXITCODE). The checkout is kept at $checkout. Fix the cause, then run this script again." }
Remove-PCStewardCheckout $checkout
# The MSI file is named by its numeric MSI version (PCSteward-0.1.22.msi), so the test suffix is checked in the release record
# New-PCStewardRelease.ps1 writes beside it, whose product version must end in -ce-plus-test.
$msi = @(Get-ChildItem -LiteralPath $signed -Recurse -Filter '*.msi' -File)
$records = @(Get-ChildItem -LiteralPath $signed -Recurse -Filter 'release.json' -File)
if ($msi.Count -ne 1 -or $records.Count -ne 1) { throw "Expected one signed MSI and one release.json in $signed, found $($msi.Count) and $($records.Count)." }
$productVersion = [string]((Get-Content -LiteralPath $records[0].FullName -Raw | ConvertFrom-Json).productVersion)
if (!$productVersion.EndsWith("-$testSuffix", [StringComparison]::Ordinal)) { throw "The signed MSI's product version is $productVersion, not a -$testSuffix build. Do not install it." }
Write-Host ''
Write-Host "Signed TEST MSI ($productVersion): $($msi[0].FullName)"
Write-Host 'Copy it into the test VM only and install it there (msiexec /i, or double-click). Never publish it or install it on a PC you use.'
Write-Host 'Then follow docs/review/ADR-037_VM_RUNBOOK.md.'

[CmdletBinding()]
param(
    # The new version, major.minor.patch (for example 0.1.21). It must be above the last published release.
    [Parameter(Mandatory)][string]$Version,
    # One paragraph for docs/STATUS.md and the version commit: what this release carries. Needed only while the version
    # number is not yet on phase/4-beta.
    [string]$Notes,
    # Where the downloaded payload and the signed release go: each attempt uses a new release-<version>-<time> folder inside
    # it, so running the same command again after a failed attempt works. Default: %LOCALAPPDATA%\PCSteward-Release.
    [string]$WorkRoot,
    # Only read and report where the release stands. Nothing is pushed, merged, started or signed.
    [switch]$CheckOnly
)

# ADR-032 revision 2 §12 (FR-UPD-04/15, TM-19): release a new PC Steward version from the owner's PC with one command.
# Run it in Windows PowerShell 5.1 as the owner, not elevated, from this repository, with the GitHub CLI (gh) signed in.
# It only runs the existing release steps in order, waits for each, and checks each one's result before the next:
#   1. Version: a pull request into phase/4-beta that changes only VersionPrefix in Directory.Build.props and adds a
#      STATUS entry; it waits for the required CI checks, then merges it with a merge commit. Skipped when phase/4-beta
#      already has the version.
#   2. The release commit comes from local git: the merge whose second parent is the version commit made here, or (on a
#      later run) the phase/4-beta commit the owner confirms. Nothing GitHub reports chooses it.
#   3. release-payload.yml on phase/4-beta, waited for; it must have built exactly that commit. A green run at that
#      commit is reused.
#   4. publish-release.yml for that run, waited for; it makes the draft release v<version>. An existing draft at that
#      commit is reused.
#   5. Publish-PCStewardRelease.ps1, run from a separate checkout of exactly that commit, signs with the YubiKey (PIN and
#      a touch per signature), uploads and publishes, with all of its own checks.
# It never signs, never deletes or moves a tag or release, and never force-pushes. Every step can be run again: a run
# that stops part-way (a failed check, a missed YubiKey touch) continues from where it stopped.
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this script in Windows PowerShell 5.1 (powershell.exe).' }
foreach ($module in @('Management', 'Utility')) {
    $manifest = [IO.Path]::Combine($PSHOME, 'Modules', "Microsoft.PowerShell.$module", "Microsoft.PowerShell.$module.psd1")
    if (Test-Path -LiteralPath $manifest) { Import-Module $manifest -Force }
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this script from a normal (not elevated) PowerShell window.' }

$repository = 'DanDG923/pc-steward'
$releaseBranch = 'phase/4-beta'
$payloadWorkflow = 'release-payload.yml'
$draftWorkflow = 'publish-release.yml'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$releaseFolder = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'PCSteward-Release'
$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss', [Globalization.CultureInfo]::InvariantCulture)

if ($Version -cnotmatch '\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z') { throw 'Version must be major.minor.patch, for example 0.1.21.' }
$tag = "v$Version"
if ($Notes -and $Notes -match '[\r\n]') { throw 'Notes must be one paragraph (no line breaks).' }
# Codex review of PR #178 (P2): Publish-PCStewardRelease.ps1 needs a new folder, and an attempt that fails after making it
# (a missed YubiKey touch) leaves it behind, so every attempt gets its own folder inside WorkRoot.
if (!$WorkRoot) { $WorkRoot = $releaseFolder }
$work = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) "release-$Version-$stamp"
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
function Get-PCStewardVersionPrefix([string]$Commit) {
    $props = Invoke-PCStewardGit @('show', "${Commit}:Directory.Build.props")
    $found = [regex]::Matches($props, '<VersionPrefix>([0-9]+\.[0-9]+\.[0-9]+)</VersionPrefix>')
    if ($found.Count -ne 1) { throw "Directory.Build.props at $Commit does not hold exactly one VersionPrefix." }
    return $found[0].Groups[1].Value
}
function Get-PCStewardRelease {
    $all = Get-PCStewardJson @('api', "repos/$repository/releases?per_page=100")
    return , @($all | Where-Object { $_.tag_name -ceq $tag })
}
function Get-PCStewardLatestRunId([string]$Workflow) {
    $runs = Get-PCStewardJson @('run', 'list', '--repo', $repository, '--workflow', $Workflow, '--limit', '20', '--json', 'databaseId')
    $ids = @($runs | ForEach-Object { [long]$_.databaseId })
    if ($ids.Count -eq 0) { return [long]0 }
    return ($ids | Measure-Object -Maximum).Maximum
}
# Start a workflow on the release branch and return the id of the run it started (the first newer run of that workflow).
function Start-PCStewardWorkflow([string]$Workflow, [string[]]$Inputs) {
    $before = Get-PCStewardLatestRunId $Workflow
    $null = Invoke-PCStewardGh (@('workflow', 'run', $Workflow, '--repo', $repository, '--ref', $releaseBranch) + $Inputs)
    for ($attempt = 0; ; $attempt++) {
        Start-Sleep -Seconds 5
        $runs = Get-PCStewardJson @('run', 'list', '--repo', $repository, '--workflow', $Workflow, '--event', 'workflow_dispatch', '--limit', '20', '--json', 'databaseId,headSha,headBranch')
        $new = @($runs | Where-Object { [long]$_.databaseId -gt $before } | Sort-Object { [long]$_.databaseId })
        if ($new.Count -gt 0) { return $new[0] }
        if ($attempt -ge 36) { throw "$Workflow was started but no run appeared within 3 minutes. Check the Actions page, then run this script again." }
    }
}
# Remove a temporary checkout. OneDrive marks folders read-only, and git cannot delete a read-only folder, so on releases
# 0.1.21 and 0.1.22 git deleted the checkout but left its own record of it (.git\worktrees\<name>, inside OneDrive)
# half-deleted, and failed. When that happens, the read-only flag is cleared on that record's folders only (nothing is
# deleted here) and git prunes it. Still only a warning if anything is left: by then the work is already done (the version
# commit is pushed, or the release is published).
function Remove-PCStewardCheckout([string]$Path) {
    # Windows PowerShell 5.1 turns a native program's error output into a terminating error under Stop; git's is not needed.
    $ErrorActionPreference = 'Continue'
    $record = (& git -C $Path rev-parse --absolute-git-dir 2>$null | Select-Object -First 1)
    & git -C $repositoryRoot worktree remove --force $Path 2>$null
    if ($LASTEXITCODE -ne 0 -and $record -and (Test-Path -LiteralPath $record)) {
        foreach ($folder in @(Get-Item -LiteralPath $record -Force) + @(Get-ChildItem -LiteralPath $record -Recurse -Force -Directory)) {
            if ($folder.Attributes -band [IO.FileAttributes]::ReadOnly) { $folder.Attributes = $folder.Attributes -band -bnot [IO.FileAttributes]::ReadOnly }
        }
        & git -C $repositoryRoot worktree prune 2>$null
    }
    if ((Test-Path -LiteralPath $Path) -or ($record -and (Test-Path -LiteralPath $record))) { Write-Warning "Could not remove the temporary checkout $Path. Nothing else is affected; to tidy up later, delete that folder if it is still there, then run: git worktree prune" }
}
# Codex review of PR #178 (P1, TM-19): the version pull request must be exactly what this script makes, however it came to
# exist (made by this run, or an open one reused from an earlier run that anyone with push access could have changed). Read
# from local git on the exact commit that is then merged (--match-head-commit): one commit whose parent is in the release
# branch's history, changing only Directory.Build.props (VersionPrefix only, to this version) and docs/STATUS.md (lines added
# at the top only). Anything else, such as a change to a release script that would then run on this PC, is refused.
function Assert-PCStewardVersionChange([string]$BumpCommit) {
    $null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', $releaseBranch)
    $parents = @((Invoke-PCStewardGit @('rev-list', '--parents', '-n', '1', $BumpCommit)) -split ' ')
    if ($parents.Count -ne 2) { throw "The version commit $BumpCommit is not a single commit with one parent. Nothing was merged." }
    $parent = $parents[1]
    & git -C $repositoryRoot merge-base --is-ancestor $parent "origin/$releaseBranch"
    if ($LASTEXITCODE -ne 0) { throw "The version commit $BumpCommit is not on top of $releaseBranch. Nothing was merged." }
    $files = @((Invoke-PCStewardGit @('diff', '--name-only', $parent, $BumpCommit)) -split "`n" | Where-Object { $_ } | Sort-Object)
    if (($files -join '|') -cne 'Directory.Build.props|docs/STATUS.md') { throw "The version pull request changes $($files -join ', '), not only Directory.Build.props and docs/STATUS.md. Nothing was merged." }
    $oldVersion = Get-PCStewardVersionPrefix $parent
    $oldProps = Invoke-PCStewardGit @('show', "${parent}:Directory.Build.props")
    $newProps = Invoke-PCStewardGit @('show', "${BumpCommit}:Directory.Build.props")
    if ($newProps -cne $oldProps.Replace("<VersionPrefix>$oldVersion</VersionPrefix>", "<VersionPrefix>$Version</VersionPrefix>")) { throw "The version pull request changes more of Directory.Build.props than VersionPrefix $oldVersion to $Version. Nothing was merged." }
    $oldStatus = Invoke-PCStewardGit @('show', "${parent}:docs/STATUS.md")
    $newStatus = Invoke-PCStewardGit @('show', "${BumpCommit}:docs/STATUS.md")
    if (!$newStatus.EndsWith($oldStatus, [StringComparison]::Ordinal) -or !$newStatus.StartsWith("**Release $Version (", [StringComparison]::Ordinal)) { throw "The version pull request changes docs/STATUS.md other than adding the release entry at the top. Nothing was merged." }
}
function Wait-PCStewardRun([long]$RunId, [string]$What) {
    Write-Host "Waiting for $What (run $RunId): https://github.com/$repository/actions/runs/$RunId"
    & gh run watch $RunId --repo $repository --exit-status --interval 30
    if ($LASTEXITCODE -ne 0) { throw "$What (run $RunId) did not finish successfully. Fix the cause, then run this script again." }
}

# Preflight: this repository, gh signed in, a commit email GitHub will accept.
$origin = Invoke-PCStewardGit @('remote', 'get-url', 'origin')
if ($origin -cnotmatch '\Ahttps://github\.com/DanDG923/pc-steward(\.git)?\z') { throw "origin is $origin, not https://github.com/$repository." }
$null = Invoke-PCStewardGh @('auth', 'status')
$email = Invoke-PCStewardGit @('config', 'user.email')
if ($email -cnotmatch '@users\.noreply\.github\.com\z') { throw "Commits here use $email. GitHub refuses pushes that publish a private email (GH007): set this repository's user.email to your GitHub noreply address first." }

# Where the release stands.
$null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', $releaseBranch)
$base = Invoke-PCStewardGit @('rev-parse', "origin/$releaseBranch")
$baseVersion = Get-PCStewardVersionPrefix $base
$releases = Get-PCStewardJson @('api', "repos/$repository/releases?per_page=100")
$published = @($releases | Where-Object { $_.draft -eq $false -and [string]$_.tag_name -cmatch '\Av[0-9]+\.[0-9]+\.[0-9]+\z' })
if (@($published | Where-Object { $_.tag_name -ceq $tag }).Count -gt 0) { throw "$tag is already published." }
$latest = @($published | ForEach-Object { [version]([string]$_.tag_name).Substring(1) } | Sort-Object -Descending)
if ($latest.Count -gt 0 -and [version]$Version -le $latest[0]) { throw "Version $Version is not above the last published release $($latest[0])." }

$versionBranch = "release/$Version"
$openPr = @()
$bumpNeeded = $baseVersion -cne $Version
if ($bumpNeeded) {
    if ([version]$Version -le [version]$baseVersion) { throw "Version $Version is not above $baseVersion, the version on $releaseBranch." }
    # A draft made before the version commit exists cannot be at the release commit: refused now, not after a full build.
    if (@($releases | Where-Object { $_.tag_name -ceq $tag }).Count -gt 0) { throw "A draft release $tag already exists, made before $Version was on $releaseBranch. Delete it on GitHub, then run this script again." }
    $openPr = Get-PCStewardJson @('pr', 'list', '--repo', $repository, '--head', $versionBranch, '--base', $releaseBranch, '--state', 'open', '--json', 'number,headRefOid,url')
    if ($openPr.Count -eq 0) {
        $remoteBranch = Invoke-PCStewardGit @('ls-remote', '--heads', 'origin', $versionBranch)
        if ($remoteBranch) { throw "Branch $versionBranch already exists on GitHub without an open pull request. Delete it or merge it, then run this script again." }
        if (!$Notes) { throw "Give -Notes: one paragraph on what $Version carries, for docs/STATUS.md and the version commit." }
    }
}

Write-Host ''
Write-Host "PC Steward $Version (tag $tag) from $releaseBranch, now at $base (version $baseVersion)."
if (!$bumpNeeded) {
    Write-Host "The version is already on ${releaseBranch}: $(Invoke-PCStewardGit @('log', '-1', '--format=%h %s', $base))"
    Write-Host 'This commit is the release commit.'
} elseif ($openPr.Count -gt 0) {
    Write-Host "The version pull request is open: $($openPr[0].url). It will be merged once its required checks pass."
} else {
    Write-Host "A pull request will set VersionPrefix to $Version and add this STATUS entry, then be merged once its required checks pass:"
    Write-Host "  $Notes"
}
Write-Host 'Then: release-payload.yml builds it, publish-release.yml makes the draft, and Publish-PCStewardRelease.ps1 signs it'
Write-Host 'with the YubiKey (PIN and a touch per signature) and publishes it. A published release cannot be changed.'
if ($CheckOnly) { Write-Host 'CheckOnly: nothing was changed.'; return }
$answer = Read-Host "Type $Version to go ahead"
if ($answer -cne $Version) { throw 'Not confirmed. Nothing was changed.' }

# 1. The version pull request.
$commit = $null
if ($bumpNeeded) {
    if ($openPr.Count -gt 0) {
        $bumpCommit = [string]$openPr[0].headRefOid
        $null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', $versionBranch)
        if ((Invoke-PCStewardGit @('rev-parse', "origin/$versionBranch")) -cne $bumpCommit) { throw "The pull request's head is not $versionBranch on GitHub. Check it, then run this script again." }
        if ((Get-PCStewardVersionPrefix $bumpCommit) -cne $Version) { throw "The open pull request does not set VersionPrefix to $Version." }
        $prNumber = [string]$openPr[0].number
    } else {
        $bumpTree = Join-Path $releaseFolder "version-$Version-$stamp"
        $null = Invoke-PCStewardGit @('worktree', 'add', '--detach', $bumpTree, $base)
        try {
            # Only the version number and one STATUS paragraph change. Each file keeps its encoding and line endings.
            $propsPath = Join-Path $bumpTree 'Directory.Build.props'
            $statusPath = Join-Path $bumpTree 'docs\STATUS.md'
            foreach ($edit in @(
                    @{ Path = $propsPath; Change = { param($text) $text.Replace("<VersionPrefix>$baseVersion</VersionPrefix>", "<VersionPrefix>$Version</VersionPrefix>") } },
                    @{ Path = $statusPath; Change = { param($text)
                            $newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
                            $date = (Get-Date).ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
                            "**Release $Version ($date; version number only).** VersionPrefix $Version. $Notes$newline$newline$text" } })) {
                $bytes = [IO.File]::ReadAllBytes($edit.Path)
                $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
                $encoding = [Text.UTF8Encoding]::new($bom)
                $before = $encoding.GetString($bytes, $(if ($bom) { 3 } else { 0 }), $bytes.Length - $(if ($bom) { 3 } else { 0 }))
                $after = & $edit.Change $before
                if ($after -ceq $before) { throw "$($edit.Path) did not change." }
                [IO.File]::WriteAllText($edit.Path, $after, $encoding)
            }
            $changed = @((Invoke-PCStewardTool 'git' @('-C', $bumpTree, 'status', '--porcelain')) -split "`n" | Where-Object { $_ })
            if ($changed.Count -ne 2) { throw "The version change touched $($changed.Count) files, not 2." }
            $message = Join-Path $releaseFolder "version-$Version-$stamp.txt"
            [IO.File]::WriteAllText($message, "Release ${Version}: VersionPrefix`n`n$Notes`n", [Text.UTF8Encoding]::new($false))
            try {
                $null = Invoke-PCStewardTool 'git' @('-C', $bumpTree, 'add', '--', 'Directory.Build.props', 'docs/STATUS.md')
                $null = Invoke-PCStewardTool 'git' @('-C', $bumpTree, 'commit', '--quiet', '-F', $message)
            } finally { Remove-Item -LiteralPath $message -Force }
            $bumpCommit = (Invoke-PCStewardTool 'git' @('-C', $bumpTree, 'rev-parse', 'HEAD')).Trim()
            $null = Invoke-PCStewardTool 'git' @('-C', $bumpTree, 'push', '--quiet', 'origin', "HEAD:refs/heads/$versionBranch")
        } finally {
            Remove-PCStewardCheckout $bumpTree
        }
        # The notes go in files, never on a command line: Windows PowerShell 5.1 does not escape quotes in native arguments.
        $bodyFile = Join-Path $releaseFolder "pull-request-$Version-$stamp.md"
        [IO.File]::WriteAllText($bodyFile, "Sets VersionPrefix to $Version for the release and adds its STATUS entry. Nothing else changes.`n`n$Notes`n", [Text.UTF8Encoding]::new($false))
        try { $prUrl = (Invoke-PCStewardGh @('pr', 'create', '--repo', $repository, '--base', $releaseBranch, '--head', $versionBranch, '--title', "Release ${Version}: VersionPrefix", '--body-file', $bodyFile)).Trim() }
        finally { Remove-Item -LiteralPath $bodyFile -Force }
        $prNumber = ($prUrl -split '/')[-1]
        Write-Host "Opened $prUrl"
    }

    # The required checks: wait until GitHub lists them, then until they finish.
    for ($attempt = 0; ; $attempt++) {
        $rollup = @((Invoke-PCStewardGh @('pr', 'view', $prNumber, '--repo', $repository, '--json', 'statusCheckRollup') | ConvertFrom-Json).statusCheckRollup)
        if ($rollup.Count -gt 0) { break }
        if ($attempt -ge 40) { throw "No checks started on pull request #$prNumber within 10 minutes. Check it on GitHub, then run this script again." }
        Start-Sleep -Seconds 15
    }
    Write-Host "Waiting for the required checks on pull request #$prNumber (Windows CI takes a while)."
    & gh pr checks $prNumber --repo $repository --watch --required --fail-fast --interval 30
    if ($LASTEXITCODE -ne 0) { throw "The required checks on pull request #$prNumber did not pass. Fix them, then run this script again." }

    $null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', $releaseBranch)
    Assert-PCStewardVersionChange $bumpCommit
    $mergeBase = Invoke-PCStewardGit @('rev-parse', "origin/$releaseBranch")
    $null = Invoke-PCStewardGh @('pr', 'merge', $prNumber, '--repo', $repository, '--merge', '--match-head-commit', $bumpCommit, '--subject', "Merge pull request #${prNumber}: Release ${Version}: VersionPrefix")
    $null = Invoke-PCStewardGit @('fetch', '--quiet', 'origin', $releaseBranch)
    # 2. The release commit, from local git: the merge of exactly the version commit onto the branch as it was.
    $merged = Invoke-PCStewardGit @('rev-parse', "origin/$releaseBranch")
    $parents = @((Invoke-PCStewardGit @('rev-list', '--parents', '-n', '1', $merged)) -split ' ')
    if ($parents.Count -ne 3 -or $parents[1] -cne $mergeBase -or $parents[2] -cne $bumpCommit) { throw "$releaseBranch is now at $merged, which is not the merge of $bumpCommit onto $mergeBase (something else was merged). Check the branch, then run this script again to release its head." }
    $commit = $merged
} else {
    $commit = $base
}
if ((Get-PCStewardVersionPrefix $commit) -cne $Version) { throw "$commit does not have VersionPrefix $Version." }
Write-Host "Release commit: $commit"

# 3. The release payload, built from exactly that commit. A draft left by an earlier attempt names its run, which is
# reused (the draft holds that run's check file); otherwise a green run at the commit is reused.
$existing = Get-PCStewardRelease
$draftRunId = $null
if ($existing.Count -eq 1 -and $existing[0].draft -eq $true -and [string]$existing[0].target_commitish -ceq $commit -and [string]$existing[0].body -match "actions/runs/([1-9][0-9]{0,19})\)") { $draftRunId = [long]$Matches[1] }
$runs = Get-PCStewardJson @('run', 'list', '--repo', $repository, '--workflow', $payloadWorkflow, '--branch', $releaseBranch, '--event', 'workflow_dispatch', '--limit', '20', '--json', 'databaseId,headSha,status,conclusion')
$atCommit = @($runs | Where-Object { [string]$_.headSha -ceq $commit -and ([string]$_.conclusion -ceq 'success' -or [string]$_.status -cne 'completed') } | Sort-Object { [long]$_.databaseId } -Descending)
if ($draftRunId) {
    $runId = $draftRunId
    Write-Host "Using release-payload run $runId, named by the draft release $tag."
} elseif ($atCommit.Count -gt 0) {
    $runId = [long]$atCommit[0].databaseId
    Write-Host "Using release-payload run $runId at the release commit."
} else {
    $started = Start-PCStewardWorkflow $payloadWorkflow @()
    $runId = [long]$started.databaseId
    if ([string]$started.headSha -cne $commit -or [string]$started.headBranch -cne $releaseBranch) { throw "Release-payload run $runId builds $($started.headSha), not $commit ($releaseBranch moved). Run this script again to release the new head." }
}
Wait-PCStewardRun $runId 'the release payload build'
$run = Invoke-PCStewardGh @('api', "repos/$repository/actions/runs/$runId") | ConvertFrom-Json
if ([string]$run.path -cne ".github/workflows/$payloadWorkflow" -or [string]$run.event -cne 'workflow_dispatch' -or [string]$run.head_branch -cne $releaseBranch -or [string]$run.head_sha -cne $commit -or [string]$run.conclusion -cne 'success') { throw "Run $runId is not a green release-payload run of $commit on $releaseBranch." }

# 4. The draft release, made by publish-release.yml from that run. A draft at the commit is reused.
$existing = Get-PCStewardRelease
if ($existing.Count -eq 0) {
    $draftRun = Start-PCStewardWorkflow $draftWorkflow @('-f', "run_id=$runId")
    Wait-PCStewardRun ([long]$draftRun.databaseId) 'the draft release'
    $existing = Get-PCStewardRelease
}
if ($existing.Count -ne 1) { throw "GitHub has $($existing.Count) releases named $tag. Delete the extra drafts on GitHub, then run this script again." }
if ($existing[0].draft -ne $true) { throw "$tag is already published." }
if ([string]$existing[0].target_commitish -cne $commit) { throw "Draft $tag targets $($existing[0].target_commitish), not $commit. Delete that draft on GitHub, then run this script again." }
Write-Host "Draft release $tag is ready at $commit."

# 5. Sign and publish with the commit's own Publish-PCStewardRelease.ps1, from a clean checkout of exactly that commit.
$checkout = Join-Path $releaseFolder "checkout-$Version-$stamp"
$null = Invoke-PCStewardGit @('worktree', 'add', '--detach', $checkout, $commit)
$publishScript = Join-Path $checkout 'scripts\Publish-PCStewardRelease.ps1'
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
Write-Host 'Signing and publishing. Have the YubiKey ready: its PIN, then a touch for each signature.'
& $windowsPowerShell -NoProfile -ExecutionPolicy Bypass -File $publishScript -RunId $runId -Commit $commit -WorkRoot $work
if ($LASTEXITCODE -ne 0) { throw "Publishing did not finish (exit code $LASTEXITCODE); the release is still a draft. The checkout is kept at $checkout. Fix the cause, then run this script again." }
Remove-PCStewardCheckout $checkout
Write-Host "Released PC Steward $Version as $tag at $commit. The signed files are in $work."

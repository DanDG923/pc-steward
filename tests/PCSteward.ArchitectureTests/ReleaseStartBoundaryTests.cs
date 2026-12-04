using System.Text.RegularExpressions;

namespace PCSteward.ArchitectureTests;

/// <summary>
/// ADR-032 revision 2 §12 (FR-UPD-04/15, TM-19): the owner's one-command release, scripts/Start-PCStewardRelease.ps1. It only
/// runs the existing steps in order: the version pull request, release-payload.yml, publish-release.yml and
/// Publish-PCStewardRelease.ps1. It never signs, deletes, tags or force-pushes. The release commit comes from local git, not
/// from GitHub's answers. The owner confirms before anything is pushed, merged or started, and publishing runs the
/// commit's own publisher from a checkout of exactly that commit.
/// </summary>
[TestClass]
public sealed class ReleaseStartBoundaryTests
{
    private static readonly string[] LocalCommitSources = ["$null", "$merged", "$base"];

    [TestMethod]
    public void ItRunsAsTheOwnerOnTheReleaseBranchOnly()
    {
        string start = Script();
        StringAssert.Contains(start, "if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this script in Windows PowerShell 5.1 (powershell.exe).' }");
        StringAssert.Contains(start, "throw 'Run this script from a normal (not elevated) PowerShell window.'");
        StringAssert.Contains(start, "$releaseBranch = 'phase/4-beta'");
        Assert.IsFalse(Regex.IsMatch(start, @"'main'|refs/heads/main"), "main is not a release branch (Mythos review MY-02)");
        StringAssert.Contains(start, "if ($origin -cnotmatch '\\Ahttps://github\\.com/DanDG923/pc-steward(\\.git)?\\z')");
        StringAssert.Contains(start, "if ($email -cnotmatch '@users\\.noreply\\.github\\.com\\z')");
    }

    [TestMethod]
    public void ItNeverSignsDeletesTagsOrForcePushes()
    {
        string start = Script();
        Assert.IsFalse(Regex.IsMatch(start, @"Set-AuthenticodeSignature|signtool|Cert:\\|Invoke-PCStewardReleaseSigning|New-PCStewardRelease\.ps1", RegexOptions.IgnoreCase), "the release starter signs by itself");
        Assert.IsFalse(Regex.IsMatch(start, @"'push'[^\n]*'(--force|-f|--force-with-lease|--delete|-d|--tags)'"), "a force push, deletion or tag push");
        Assert.IsFalse(Regex.IsMatch(start, @"'tag'|'release', '(delete|edit|create|upload)'|DELETE|PATCH|git/refs|'-X'"), "a tag or release is changed outside the reviewed publisher");
        Assert.AreEqual(1, Regex.Count(start, @"'push'"));
        StringAssert.Contains(start, "'push', '--quiet', 'origin', \"HEAD:refs/heads/$versionBranch\"");
    }

    [TestMethod]
    public void TheReleaseCommitComesFromLocalGit()
    {
        string start = Script();
        // Every assignment of the release commit is from git's own refs, never from a run or release GitHub described.
        foreach (Match assignment in Regex.Matches(start, @"\$commit = (\S+)"))
            CollectionAssert.Contains(LocalCommitSources, assignment.Groups[1].Value, assignment.Value);
        StringAssert.Contains(start, "$base = Invoke-PCStewardGit @('rev-parse', \"origin/$releaseBranch\")");
        StringAssert.Contains(start, "$merged = Invoke-PCStewardGit @('rev-parse', \"origin/$releaseBranch\")");
        // After the merge the branch must be exactly the merge of the version commit made here onto the branch as it was.
        StringAssert.Contains(start, "if ($parents.Count -ne 3 -or $parents[1] -cne $mergeBase -or $parents[2] -cne $bumpCommit)");
        StringAssert.Contains(start, "'--merge', '--match-head-commit', $bumpCommit");
        StringAssert.Contains(start, "if ((Get-PCStewardVersionPrefix $commit) -cne $Version)");
        // A run or draft is used only if it is at that commit.
        StringAssert.Contains(start, "[string]$run.head_sha -cne $commit");
        StringAssert.Contains(start, "if ([string]$existing[0].target_commitish -cne $commit)");
        StringAssert.Contains(start, "throw \"A draft release $tag already exists, made before $Version was on $releaseBranch.");
        // The version change is exactly two files, and the commit merged is checked as exactly that change from local git,
        // whether this run made it or an open pull request is reused (Codex review of PR #178, P1).
        StringAssert.Contains(start, "if ($changed.Count -ne 2)");
        int check = start.IndexOf("    Assert-PCStewardVersionChange $bumpCommit\n", StringComparison.Ordinal);
        Assert.IsGreaterThan(0, check, "the version commit is not checked before merging");
        Assert.IsLessThan(start.IndexOf("'pr', 'merge'", start.IndexOf("Assert-PCStewardVersionChange $bumpCommit", StringComparison.Ordinal), StringComparison.Ordinal), check);
        Assert.IsGreaterThan(start.LastIndexOf("if ($openPr.Count -gt 0) {", StringComparison.Ordinal), check, "the check must cover a reused pull request too");
        StringAssert.Contains(start, "if (($files -join '|') -cne 'Directory.Build.props|docs/STATUS.md')");
        StringAssert.Contains(start, "& git -C $repositoryRoot merge-base --is-ancestor $parent \"origin/$releaseBranch\"");
        // Every attempt signs into its own new folder, so a rerun after a failed attempt works (Codex review of PR #178, P2).
        StringAssert.Contains(start, "$work = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) \"release-$Version-$stamp\"");
    }

    [TestMethod]
    public void TheOwnerConfirmsBeforeAnythingIsChanged()
    {
        string start = Script();
        int confirm = start.IndexOf("$answer = Read-Host \"Type $Version to go ahead\"", StringComparison.Ordinal);
        Assert.IsGreaterThan(0, confirm);
        Assert.IsLessThan(confirm, start.IndexOf("if ($CheckOnly) { Write-Host 'CheckOnly: nothing was changed.'; return }", StringComparison.Ordinal), "CheckOnly stops before the confirmation");
        // Workflows start only through Start-PCStewardWorkflow (defined above the confirmation, called after it).
        Assert.AreEqual(1, Regex.Count(start, @"'workflow', 'run'"));
        Assert.AreEqual(2, Regex.Count(start, @"= Start-PCStewardWorkflow \$"));
        foreach (string change in new[] { "'push'", "'pr', 'create'", "'pr', 'merge'", "= Start-PCStewardWorkflow $", "'worktree', 'add'", "& $windowsPowerShell" })
        {
            int first = start.IndexOf(change, StringComparison.Ordinal);
            Assert.IsGreaterThan(0, first, change);
            Assert.IsGreaterThan(confirm, first, $"{change} comes before the owner confirms");
        }
    }

    [TestMethod]
    public void PublishingIsTheCommitsOwnPublisherFromACheckoutOfThatCommit()
    {
        string start = Script();
        Assert.AreEqual(1, Regex.Count(start, @"Publish-PCStewardRelease\.ps1'"));
        StringAssert.Contains(start, "$null = Invoke-PCStewardGit @('worktree', 'add', '--detach', $checkout, $commit)");
        StringAssert.Contains(start, "$publishScript = Join-Path $checkout 'scripts\\Publish-PCStewardRelease.ps1'");
        StringAssert.Contains(start, "$windowsPowerShell = Join-Path $env:SystemRoot 'System32\\WindowsPowerShell\\v1.0\\powershell.exe'");
        StringAssert.Contains(start, "& $windowsPowerShell -NoProfile -ExecutionPolicy Bypass -File $publishScript -RunId $runId -Commit $commit -WorkRoot $work");
        Assert.AreEqual(1, Regex.Count(start, @"& \$windowsPowerShell"));
        // Removing a temporary checkout only warns on failure (releases 0.1.21 and 0.1.22: OneDrive's read-only folders under
        // .git, after the release was already published), and the release checkout is removed only after publishing
        // succeeded. Its recovery only clears read-only flags and lets git prune: nothing is deleted by the script itself.
        Assert.AreEqual(1, Regex.Count(start, @"'worktree', 'remove'|worktree remove"));
        Assert.AreEqual(1, Regex.Count(start, @"worktree prune 2>"));
        Assert.IsFalse(Regex.IsMatch(start, @"Remove-Item -LiteralPath \$(record|Path|checkout)|\.Delete\("), "the script deletes a checkout or git record itself");
        StringAssert.Contains(start, "Write-Warning \"Could not remove the temporary checkout $Path.");
        Assert.IsLessThan(start.IndexOf("Remove-PCStewardCheckout $checkout", StringComparison.Ordinal),
            start.IndexOf("if ($LASTEXITCODE -ne 0) { throw \"Publishing did not finish", StringComparison.Ordinal));
        // gh's own sign-in is never handed to the publisher, which keeps its own fine-grained token.
        Assert.IsFalse(Regex.IsMatch(start, @"auth', 'token'|GH_TOKEN|GITHUB_TOKEN"), "a GitHub token is read or passed on");
    }

    private static string Script() =>
        File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "Start-PCStewardRelease.ps1")).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "PCSteward.slnx"))) return current.FullName;
        throw new InvalidOperationException("Repository root was not found.");
    }
}

using System.Text.RegularExpressions;

namespace PCSteward.ArchitectureTests;

/// <summary>
/// Owner decision 2026-12-09 (ADR-037 amendment 1 item 4): scripts/Start-PCStewardV3TestBuild.ps1, the owner's one command for
/// a signed TEST MSI of v3/ce-plus for the settings-fix VM run. Starting it is the owner's go-ahead (the owner asked for the
/// YubiKey to be the only manual step). It works on v3/ce-plus only, merges only into that branch, only the commit it checked
/// and only after its checks pass, signs only through that commit's own New-PCStewardRelease.ps1, and never publishes, tags,
/// pushes, pulls or deletes anything.
/// </summary>
[TestClass]
public sealed class ReleaseV3TestBuildBoundaryTests
{
    [TestMethod]
    public void ItRunsAsTheOwnerOnTheV3BranchOnly()
    {
        string script = Script();
        StringAssert.Contains(script, "if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this script in Windows PowerShell 5.1 (powershell.exe).' }");
        StringAssert.Contains(script, "throw 'Run this script from a normal (not elevated) PowerShell window.'");
        StringAssert.Contains(script, "$testBranch = 'v3/ce-plus'");
        Assert.IsFalse(Regex.IsMatch(Code(script), @"phase/4-beta|'main'|refs/heads/main"), "the test build never touches a release branch");
        StringAssert.Contains(script, "$originPattern = '\\A(https://(www\\.)?github\\.com/|git@github\\.com:|ssh://git@github\\.com/)DanDG923/pc-steward(\\.git)?/?\\z'");
        StringAssert.Contains(script, "if ($origin -inotmatch $originPattern)");
        Assert.IsFalse(Regex.IsMatch(script, @"[^\x00-\x7F]"), "Windows PowerShell 5.1 reads a script without a BOM as ANSI");
    }

    [TestMethod]
    public void ItNeverPublishesPushesTagsOrSignsByItself()
    {
        string script = Script();
        string code = Code(script);
        Assert.IsFalse(Regex.IsMatch(code, @"Publish-PCStewardRelease|publish-release\.yml|Start-PCStewardRelease|Invoke-PCStewardReleaseInstall", RegexOptions.IgnoreCase), "a test build is never published or installed by this script");
        Assert.IsFalse(Regex.IsMatch(code, @"Set-AuthenticodeSignature|signtool|Cert:\\|Invoke-PCStewardReleaseSigning", RegexOptions.IgnoreCase), "it signs only through New-PCStewardRelease.ps1");
        Assert.IsFalse(Regex.IsMatch(code, @"'push'|'tag'|'release', '|DELETE|PATCH|git/refs|'-X'|'--admin'|'--delete-branch'"), "a push, tag, release change or deletion");
        Assert.IsFalse(Regex.IsMatch(code, @"auth', 'token'|GH_TOKEN|GITHUB_TOKEN"), "the gh sign-in is never read");
        // Signing runs that commit's own signing script from a checkout of exactly that commit.
        StringAssert.Contains(script, "$null = Invoke-PCStewardGit @('worktree', 'add', '--detach', $checkout, $commit)");
        StringAssert.Contains(script, "$signingScript = Join-Path $checkout 'scripts\\New-PCStewardRelease.ps1'");
        StringAssert.Contains(script, "-File $signingScript -PayloadZip $zip -RunId $runId -OutputRoot $signed");
        // Dan's first run: the MSI is named by its numeric version, so the test suffix is checked in release.json instead.
        StringAssert.Contains(script, "if (!$productVersion.EndsWith(\"-$testSuffix\", [StringComparison]::Ordinal)) { throw");
        Assert.IsFalse(script.Contains("$msi[0].Name -notmatch", StringComparison.Ordinal), "the MSI's file name has no test suffix");
    }

    [TestMethod]
    public void ItMergesOnlyTheCheckedCommitIntoV3AfterItsChecksPass()
    {
        string script = Script();
        Assert.AreEqual(1, Regex.Count(script, @"'pr', 'merge'"));
        Assert.IsFalse(Regex.IsMatch(Code(script), @"'(pull|checkout|switch|reset|stash|clean)'"), "the owner's clone is never changed");
        StringAssert.Contains(script, "if ($candidates.Count -ne 1) {");
        // Codex security review on PR #196: only a pull request the owner names, opened by the owner, never from a fork.
        StringAssert.Contains(script, "if (!$PullRequest) { throw");
        StringAssert.Contains(script, "[int]$_.number -eq $PullRequest -and $_.isCrossRepository -eq $false -and [string]$_.author.login -ceq $owner");
        StringAssert.Contains(script, "$owner = 'DanDG923'");
        Assert.IsLessThan(script.IndexOf("'pr', 'merge'", StringComparison.Ordinal), script.IndexOf("if (!$PullRequest) { throw", StringComparison.Ordinal));
        StringAssert.Contains(script, "@('pr', 'merge', $prNumber, '--repo', $repository, '--merge', '--match-head-commit', $prHead)");
        StringAssert.Contains(script, "'pr', 'list', '--repo', $repository, '--base', $testBranch, '--state', 'open'");
        Assert.IsLessThan(script.IndexOf("'pr', 'merge'", StringComparison.Ordinal), script.IndexOf("if ($CheckOnly) {", StringComparison.Ordinal));
        Assert.IsLessThan(script.IndexOf("'pr', 'merge'", StringComparison.Ordinal), script.IndexOf("& gh pr checks $prNumber", StringComparison.Ordinal));
        // The commit built is the branch head from local git, and the run used must be at exactly that commit on v3/ce-plus.
        foreach (Match assignment in Regex.Matches(script, @"\$commit = (\S+)"))
            Assert.AreEqual("$head", assignment.Groups[1].Value, assignment.Value);
        StringAssert.Contains(script, "[string]$run.head_branch -cne $testBranch -or [string]$run.head_sha -cne $commit");
        StringAssert.Contains(script, "if ($zipHash -cne $expectedZip)");
        StringAssert.Contains(script, "$props.Contains(\"<VersionSuffix>$testSuffix</VersionSuffix>\")");
    }

    /// <summary>The script without its comment lines, which name what it never runs.</summary>
    private static string Code(string script) =>
        string.Join("\n", script.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    private static string Script() =>
        File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "Start-PCStewardV3TestBuild.ps1")).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSteward.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

using System.Diagnostics;
using System.Text.Json;

namespace PCSteward.Security.FixtureTests;

/// <summary>
/// ADR-032 revision 2 §12: scripts/Start-PCStewardRelease.ps1 under Windows PowerShell 5.1, the shell it requires. It parses
/// without errors, and its version edit, run alone on copies of this repository's Directory.Build.props and docs/STATUS.md,
/// changes exactly VersionPrefix and adds one STATUS paragraph (quotes and $ in the notes kept as written), keeps each
/// file's encoding and line endings, and refuses when the file does not hold the expected version. Windows-native: on other
/// platforms it reports <see cref="PlatformNotSupportedException"/> (never silently skipped).
/// </summary>
[TestClass]
public sealed class ReleaseStartScriptTests
{
    [TestMethod]
    public async Task TheVersionEditChangesOnlyTheVersionAndOneStatusParagraph()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows-native test (ADR-032 §12 release starter): it runs on Windows CI and is reported as failed on other platforms.");
        string root = FindRepositoryRoot();
        DirectoryInfo work = Directory.CreateTempSubdirectory("pc-steward-release-start-");
        try
        {
            ProcessStartInfo start = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in new[]
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(root, "tests", "PCSteward.Security.FixtureTests", "Fixtures", "ReleaseStartScript.ps1"),
                "-RepositoryRoot", root, "-WorkRoot", work.FullName,
            })
                start.ArgumentList.Add(argument);
            start.Environment.Remove("PSModulePath");
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(120));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
            Assert.AreEqual(0, process.ExitCode, $"{await output}\n{await error}");

            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(work.FullName, "results.json")));
            JsonElement results = document.RootElement;
            Assert.AreEqual("Desktop", results.GetProperty("edition").GetString());
            Assert.AreEqual(0, results.GetProperty("parseErrors").GetArrayLength(), results.GetProperty("parseErrors").ToString());
            Assert.AreEqual(1, results.GetProperty("editLoops").GetInt32());
            JsonElement edited = results.GetProperty("edited");
            foreach (string check in new[] { "propsExact", "propsChanged", "propsShapeKept", "statusExact", "statusShapeKept" })
                Assert.IsTrue(edited.GetProperty(check).GetBoolean(), $"{check}: {edited}");
            Assert.IsTrue(results.GetProperty("staleRefused").GetBoolean(), "an unexpected VersionPrefix is refused");

            // Codex review of PR #178 (P1, TM-19): only the script's own version change is merged, however the pull request
            // came to exist; a reused pull request that changes anything else (a release script above all) is refused.
            foreach (JsonProperty function in results.GetProperty("functions").EnumerateObject())
                Assert.AreEqual(1, function.Value.GetInt32(), function.Name);
            JsonElement change = results.GetProperty("versionChange");
            Assert.IsTrue(change.GetProperty("good").GetProperty("accepted").GetBoolean(), change.GetProperty("good").ToString());
            foreach ((string name, string reason) in new[]
            {
                ("extraFile", "not only Directory.Build.props and docs/STATUS.md"),
                ("moreProps", "more of Directory.Build.props than VersionPrefix"),
                ("statusMiddle", "other than adding the release entry at the top"),
                ("stacked", "is not on top of phase/4-beta"),
            })
            {
                Assert.IsFalse(change.GetProperty(name).GetProperty("accepted").GetBoolean(), name);
                StringAssert.Contains(change.GetProperty(name).GetProperty("message").GetString(), reason, name);
            }

            // Releases 0.1.21 and 0.1.22: a temporary checkout whose git record has read-only folders (as OneDrive makes
            // them) defeats git alone, and is removed completely, without a warning, by the script's cleanup.
            JsonElement cleanup = results.GetProperty("checkoutCleanup");
            foreach (string check in new[] { "controlFailed", "checkoutRemoved", "recordRemoved" })
                Assert.IsTrue(cleanup.GetProperty(check).GetBoolean(), $"{check}: {cleanup}");
            Assert.AreEqual(0, cleanup.GetProperty("warnings").GetArrayLength(), cleanup.ToString());
        }
        finally
        {
            // git writes its object files read-only, and the cleanup case makes read-only folders.
            foreach (FileSystemInfo entry in work.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
                entry.Attributes &= ~FileAttributes.ReadOnly;
            work.Delete(recursive: true);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "PCSteward.slnx"))) return current.FullName;
        throw new InvalidOperationException("Repository root was not found.");
    }
}

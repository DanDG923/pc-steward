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
        }
        finally
        {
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

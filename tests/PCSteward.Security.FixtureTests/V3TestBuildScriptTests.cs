using System.Diagnostics;

namespace PCSteward.Security.FixtureTests;

/// <summary>
/// Owner decision 2026-12-09: scripts/Start-PCStewardV3TestBuild.ps1 parses in Windows PowerShell 5.1, which it requires, and in
/// PowerShell 7. It isn't run here: it needs the owner's GitHub sign-in and YubiKey. The same goes for
/// scripts/Start-PCStewardClaudeTest.ps1 (owner request 2026-12-22), whose results part ClaudeHostTestScriptTests runs.
/// </summary>
[TestClass]
public sealed class V3TestBuildScriptTests
{
    [TestMethod]
    [DataRow("windows-powershell", "Start-PCStewardV3TestBuild.ps1")]
    [DataRow("pwsh", "Start-PCStewardV3TestBuild.ps1")]
    [DataRow("windows-powershell", "Start-PCStewardClaudeTest.ps1")]
    [DataRow("pwsh", "Start-PCStewardClaudeTest.ps1")]
    public async Task TheTestBuildScriptParses(string shell, string name)
    {
        string? executable = ResolveShell(shell);
        if (executable is null)
        {
            if (shell == "windows-powershell") Assert.Inconclusive("Windows PowerShell 5.1 runs only on Windows; this row is Windows-CI evidence.");
            Assert.Inconclusive("PowerShell 7 (pwsh) is not on PATH.");
        }
        string script = Path.Combine(FindRepositoryRoot(), "scripts", name);
        string command = "$errors = $null; $null = [System.Management.Automation.Language.Parser]::ParseFile('" + script.Replace("'", "''", StringComparison.Ordinal) +
            "', [ref]$null, [ref]$errors); if ($errors.Count -gt 0) { $errors | ForEach-Object { $_.ToString() }; exit 1 }; 'PARSED'";
        ProcessStartInfo start = new(executable!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException(shell);
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = await process.StandardOutput.ReadToEndAsync();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(120));
        await process.WaitForExitAsync(deadline.Token);
        Assert.AreEqual(0, process.ExitCode, output + await error);
        StringAssert.Contains(output, "PARSED");
    }

    private static string? ResolveShell(string shell)
    {
        if (shell == "windows-powershell")
        {
            if (!OperatingSystem.IsWindows()) return null;
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            return File.Exists(path) ? path : null;
        }
        string leaf = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory, leaf);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "PCSteward.slnx"))) return current.FullName;
        throw new InvalidOperationException("Repository root was not found.");
    }
}

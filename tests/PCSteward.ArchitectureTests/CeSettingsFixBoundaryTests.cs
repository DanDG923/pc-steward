using System.Text.RegularExpressions;

namespace PCSteward.ArchitectureTests;

/// <summary>
/// FR-CE-05, TM-03/04/13; ADR-037: the elevated Cyber Essentials settings fix has a fixed, small reach. The machine writes only
/// three named values under two fixed HKLM keys and makes four netapi32 calls (plus the buffer free); it starts no process and
/// touches no file. The protocol and session take nothing from the request but compiled fix names.
/// </summary>
[TestClass]
public sealed class CeSettingsFixBoundaryTests
{
    private static readonly string[] PureFiles = ["CeSettingsFixProtocol.cs", "CeSettingsFixSession.cs"];
    private static readonly string[] WrittenValues = ["AutoRunValue", "ConsentPromptValue", "EnableLuaValue"];
    private static readonly string[] MachineBuilders = ["CeSettingsFixHelperBootstrap.cs"];

    [TestMethod]
    public void TheMachineWritesOnlyTheFixedSettings()
    {
        string code = CodeOnly(File.ReadAllText(Path.Combine(ExecutionDirectory(), "WindowsCeSettingsMachine.cs")));
        foreach (string forbidden in new[]
                 {
                     "Process.", "ProcessStartInfo", "File.", "FileStream", "Directory.", "Environment.", "PowerShell", "cmd.exe", "netsh", "DeleteValue", "DeleteSubKey",
                     "RegistryHive.CurrentUser", "RegistryHive.Users", "LibraryImport", "unsafe", "ComImport", "dynamic",
                 })
            Assert.IsFalse(code.Contains(forbidden, StringComparison.Ordinal), $"the settings machine uses {forbidden}");

        Assert.AreEqual(5, Regex.Count(code, @"\[DllImport\(""netapi32\.dll"""), "netapi32 only");
        Assert.AreEqual(5, Regex.Count(code, @"\[DllImport\("));
        foreach (string call in new[] { "NetUserEnum", "NetUserSetInfo", "NetUserModalsGet", "NetUserModalsSet", "NetApiBufferFree" })
            Assert.AreEqual(1, Regex.Count(code, @"static extern int " + call + @"\("), call);
        Assert.AreEqual(1, Regex.Count(code, @"NativeMethods\.NetUserSetInfo\(IntPtr\.Zero, name, 1008, buffer, out _\)"), "only the flags level, on the local machine");
        Assert.AreEqual(1, Regex.Count(code, @"NativeMethods\.NetUserModalsSet\(IntPtr\.Zero, 3, buffer, out _\)"), "only the lockout level, on the local machine");

        string[] writes = [.. Regex.Matches(code, @"\.SetValue\((?<name>\w+),").Select(match => match.Groups["name"].Value).Order(StringComparer.Ordinal)];
        CollectionAssert.AreEqual(WrittenValues, writes);
        Assert.AreEqual(1, Regex.Count(code, @"\.CreateSubKey\(ExplorerPolicies, writable: true\)"));
        Assert.AreEqual(1, Regex.Count(code, @"\.CreateSubKey\("));
        Assert.AreEqual(1, Regex.Count(code, @"\.OpenSubKey\(SystemPolicies, writable: true\)"));
        Assert.AreEqual(1, Regex.Count(code, @"\.OpenSubKey\("));
        Assert.AreEqual(2, Regex.Count(code, @"RegistryKey\.OpenBaseKey\(RegistryHive\.LocalMachine, RegistryView\.Registry64\)"));
        StringAssert.Contains(code, @"ExplorerPolicies = @""SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer""");
        StringAssert.Contains(code, @"SystemPolicies = @""SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System""");
    }

    [TestMethod]
    public void TheProtocolAndSessionNeverTouchTheMachineThemselves()
    {
        foreach (string file in PureFiles)
        {
            string code = CodeOnly(File.ReadAllText(Path.Combine(ExecutionDirectory(), file)));
            foreach (string forbidden in new[] { "Registry", "File.", "Directory.", "Environment.", "DllImport", "LibraryImport", "unsafe", "Http" })
                Assert.IsFalse(code.Contains(forbidden, StringComparison.Ordinal), $"{file} uses {forbidden}");
            Assert.IsFalse(Regex.IsMatch(code, @"\bProcess\b"), $"{file} uses Process");
        }
        string session = CodeOnly(File.ReadAllText(Path.Combine(ExecutionDirectory(), "CeSettingsFixSession.cs")));
        Assert.AreEqual(1, Regex.Count(session, @"machine\.Apply\(fix\)"), "one Apply per named fix");
    }

    [TestMethod]
    public void OnlyTheEntryPointBuildsTheElevatedMachine()
    {
        string src = Path.Combine(CompiledIlScanner.FindRepositoryRoot(), "src");
        string[] constructing = [.. Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(path => CodeOnly(File.ReadAllText(path)).Contains("new WindowsCeSettingsMachine(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)!];
        CollectionAssert.AreEqual(MachineBuilders, constructing);
        string bootstrap = CodeOnly(File.ReadAllText(Path.Combine(ExecutionDirectory(), "CeSettingsFixHelperBootstrap.cs")));
        StringAssert.Contains(bootstrap, "!CeSettingsFixProtocol.TryParseSession(arguments, out int desktopProcessId, out string pipeName, out string nonce) || !IsElevated()");
    }

    private static string ExecutionDirectory() => Path.Combine(CompiledIlScanner.FindRepositoryRoot(), "src", "PCSteward.Execution");

    private static string CodeOnly(string source) => string.Join('\n', source.Split('\n')
        .Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal) && !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
}

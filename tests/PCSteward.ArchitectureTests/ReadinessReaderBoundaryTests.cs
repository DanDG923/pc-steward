using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PCSteward.ArchitectureTests;

/// <summary>
/// FR-CE-01 (ADR-036): the Cyber Essentials readers only read. The project references only Application; its only native calls
/// are the account lockout read, the domain join read (ADR-037 review item 5) and the buffer free; its only COM classes are the Windows Firewall policy object (get-properties
/// only) and the WMI scripting locator (two fixed queries, no method calls); registry keys are opened read-only; and it never
/// writes a setting, starts a process, touches files or uses the network. The scheduled host, the elevated helper and the
/// execution layer never reference it.
/// </summary>
[TestClass]
public sealed class ReadinessReaderBoundaryTests
{
    private const string Project = "PCSteward.Readiness.Windows";
    private static readonly string[] AllowedReferences = ["../PCSteward.Application/PCSteward.Application.csproj"];
    private static readonly string[] EntryPoints = ["NetUserModalsGet", "NetApiBufferFree", "NetGetJoinInformation"];
    private static readonly string[] ProgIds = ["HNetCfg.FwPolicy2", "WbemScripting.SWbemLocator", "Microsoft.Update.Session", "Microsoft.Update.AutoUpdate"];
    private static readonly string[] Queries =
    [
        "SELECT Name, SID, Disabled FROM Win32_UserAccount WHERE LocalAccount = TRUE",
        "SELECT displayName, productState FROM {className}"
    ];

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void TheReadersProjectReferencesOnlyApplicationAndPrivilegedHostsNeverReferenceIt()
    {
        string root = CompiledIlScanner.FindRepositoryRoot();
        XDocument project = XDocument.Load(Path.Combine(root, "src", Project, Project + ".csproj"));
        CollectionAssert.AreEqual(AllowedReferences,
            project.Descendants("ProjectReference").Select(reference => (string?)reference.Attribute("Include")).ToArray());
        Assert.IsFalse(project.Descendants("PackageReference").Any());

        foreach (string host in new[] { "PCSteward.ScheduledHost", "PCSteward.ElevatedHelper", "PCSteward.Execution" })
            Assert.IsFalse(File.ReadAllText(Path.Combine(root, "src", host, host + ".csproj")).Contains(Project, StringComparison.Ordinal), host);
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void NativeComRegistryAndWmiAccessIsReadOnly()
    {
        string code = string.Join(Environment.NewLine, Sources().Select(File.ReadAllText));

        CollectionAssert.AreEquivalent(EntryPoints,
            Regex.Matches(code, @"static\s+extern\s+\w+\s+(\w+)\s*\(").Select(match => match.Groups[1].Value).ToArray());
        Assert.AreEqual(3, Regex.Count(code, @"\[DllImport\(""netapi32\.dll"""));
        Assert.AreEqual(3, Regex.Count(code, @"\[DllImport\("));
        CollectionAssert.AreEquivalent(ProgIds,
            Regex.Matches(code, @"ProgId\s*=\s*""([^""]+)""").Select(match => match.Groups[1].Value).ToArray());
        Assert.AreEqual(4, Regex.Count(code, @"Type\.GetTypeFromProgID\("));
        Assert.AreEqual(0, Regex.Count(code, @"Type\.GetTypeFromCLSID\("));

        // Late-bound firewall reads are get-properties only.
        Assert.AreEqual(1, Regex.Count(code, @"\.InvokeMember\("));
        StringAssert.Contains(code, "type.InvokeMember(name, BindingFlags.GetProperty, null, policy, [profileType], CultureInfo.InvariantCulture)");
        Assert.AreEqual(2, Regex.Count(code, @"ReadFirewallProperty\(type, policy, ""(FirewallEnabled|DefaultInboundAction)"", profileType\)"));

        // Two fixed WMI queries, one ExecQuery call site.
        Assert.AreEqual(1, Regex.Count(code, @"\.ExecQuery\("));
        foreach (string query in Queries) StringAssert.Contains(code, query);
        StringAssert.Contains(code, "if (className is not (\"AntiVirusProduct\" or \"FirewallProduct\")) throw");

        // FR-CE-07: Windows Update is only searched in its local store and its history read; nothing is installed, downloaded,
        // hidden or searched online.
        Assert.AreEqual(1, Regex.Count(code, @"\.CreateUpdateSearcher\("));
        Assert.AreEqual(1, Regex.Count(code, @"\.Online\s*="));
        StringAssert.Contains(code, "((dynamic)searcher!).Online = false;");
        Assert.AreEqual(1, Regex.Count(code, @"\.Search\("));
        Assert.AreEqual(1, Regex.Count(code, @"\.QueryHistory\("));
        foreach (string forbidden in new[] { "CreateUpdateInstaller", "CreateUpdateDownloader", "AcceptEula", "IsHidden =", "DetectNow", "EnableService", "Install(", "Download(", "CopyToCache", "ShowSettingsDialog" })
            Assert.IsFalse(code.Contains(forbidden, StringComparison.Ordinal), $"the Windows Update reader uses {forbidden}");

        // Registry keys are opened read-only.
        Assert.AreEqual(1, Regex.Count(code, @"\.OpenSubKey\("));
        StringAssert.Contains(code, "root.OpenSubKey(path, writable: false)");

        foreach (string forbidden in new[]
        {
            "SetValue", "CreateSubKey", "DeleteValue", "DeleteSubKey", "BindingFlags.SetProperty", "BindingFlags.InvokeMethod", "BindingFlags.PutDispProperty",
            "ExecMethod", "Put_", "Delete_", "SpawnInstance", "ExecNotificationQuery", "Win32_Product", "NetUserSetInfo", "NetUserModalsSet", "NetUserDel",
            "Process", "File.", "Directory.", "FileStream", "HttpClient", "Socket", "Environment.SetEnvironmentVariable", "unsafe",
            "RestoreLocalFirewallDefaults", "EnableRuleGroup", ".Rules"
        })
            Assert.IsFalse(code.Contains(forbidden, StringComparison.Ordinal), $"the readers use {forbidden}");
    }

    private static IEnumerable<string> Sources() =>
        Directory.EnumerateFiles(Path.Combine(CompiledIlScanner.FindRepositoryRoot(), "src", Project), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
}

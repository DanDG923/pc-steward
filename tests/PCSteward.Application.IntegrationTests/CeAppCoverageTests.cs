using PCSteward.Application;
using PCSteward.Domain;
using PCSteward.Inventory.Windows;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-CE-10: the app search beyond the main inventory. Portable programs are named by their version resources, installers and
/// uninstallers are left out, and each other account's apps and each portable program join the list once.
/// </summary>
[TestClass]
public sealed class CeAppCoverageTests
{
    private static readonly string[] MergedApps = ["PuTTY 0.81 ", "Zoom 6.0 ", "Zoom 6.0 alice", "Zoom 6.0 bob", @"PuTTY 0.76 Downloads\putty.exe"];
    private static readonly string[] UnreadInOrder = ["Bob", "zed"];
    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void APortableProgramIsNamedByItsVersionResources()
    {
        CeInstalledApp? app = CePortablePrograms.Describe(new(@"Downloads\putty\putty.exe", "PuTTY suite", "SSH, Telnet and Rlogin client", "Release 0.76", "0.76.0.0"));
        Assert.IsNotNull(app);
        Assert.AreEqual("PuTTY suite", app.Name);
        Assert.AreEqual("0.76.0.0", app.Version, "a product version that isn't shaped like a version falls back to the file version");
        Assert.IsTrue(app.NoUpdateSource);
        Assert.AreEqual(CeAppOrigin.Portable, app.Origin);
        Assert.AreEqual(@"Downloads\putty\putty.exe", app.Where);
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    [DataRow(null, "Tool Desc", "1, 2, 3, 4", "Tool Desc", "1.2.3.4", DisplayName = "description and old-style version")]
    [DataRow(null, null, null, "tool", null, DisplayName = "file name when there are no resources")]
    [DataRow(" Tool​\u0007 ", null, "2.0 beta", "Tool", "2.0 beta", DisplayName = "control and format characters removed")]
    public void ItFallsBackToTheDescriptionAndThenTheFileName(string? product, string? description, string? version, string name, string? expectedVersion)
    {
        CeInstalledApp? app = CePortablePrograms.Describe(new(@"Desktop\tool.exe", product, description, version, null));
        Assert.IsNotNull(app);
        Assert.AreEqual(name, app.Name);
        Assert.AreEqual(expectedVersion, app.Version);
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    [DataRow("ChromeSetup.exe", null)]
    [DataRow("Firefox Installer.exe", null)]
    [DataRow("vc_redist.x64.exe", null)]
    [DataRow("unins000.exe", null)]
    [DataRow("Uninstall Tool.exe", null)]
    [DataRow("AppUpdater.exe", null)]
    [DataRow("node-web.exe", null)]
    [DataRow("vlc-3.0.20-win64.exe", "VLC media player installer")]
    [DataRow("thing.exe", "Self-extracting archive")]
    [DataRow("readme.txt", null)]
    public void InstallersUninstallersAndOtherFilesAreLeftOut(string fileName, string? description) =>
        Assert.IsNull(CePortablePrograms.Describe(new(@"Downloads\" + fileName, "Product", description, "1.0", null)));

    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void UninstallersMarkAFolderAsInstalled()
    {
        Assert.IsTrue(CePortablePrograms.IsUninstaller("unins000.exe"));
        Assert.IsTrue(CePortablePrograms.IsUninstaller("Uninstall.exe"));
        Assert.IsFalse(CePortablePrograms.IsUninstaller("app.exe"));
        Assert.IsTrue(CePortablePrograms.SkipFolder("node_modules"));
        Assert.IsTrue(CePortablePrograms.SkipFolder(".git"));
        Assert.IsFalse(CePortablePrograms.SkipFolder("putty"));
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void MergeKeepsEachAccountsAppsAndDropsPortableCopiesOfListedApps()
    {
        CeInstalledApp[] inventory = [new("PuTTY", "0.81"), new("Zoom", "6.0")];
        CeInstalledApp[] extra =
        [
            new("Zoom", "6.0", NoUpdateSource: true) { Origin = CeAppOrigin.OtherAccount, Where = "alice" },
            new("Zoom", "6.0", NoUpdateSource: true) { Origin = CeAppOrigin.OtherAccount, Where = "alice" },
            new("Zoom", "6.0", NoUpdateSource: true) { Origin = CeAppOrigin.OtherAccount, Where = "bob" },
            new("PuTTY", "0.81", NoUpdateSource: true) { Origin = CeAppOrigin.Portable, Where = @"Desktop\putty.exe" },
            new("PuTTY", "0.76", NoUpdateSource: true) { Origin = CeAppOrigin.Portable, Where = @"Downloads\putty.exe" },
            new("PuTTY", "0.76", NoUpdateSource: true) { Origin = CeAppOrigin.Portable, Where = @"Downloads\old\putty.exe" },
        ];
        IReadOnlyList<CeInstalledApp> merged = CePortablePrograms.Merge(inventory, new(extra, new([], [], false)));
        CollectionAssert.AreEqual(MergedApps,
            merged.Select(app => $"{app.Name} {app.Version} {app.Where}").ToArray());
        Assert.AreSame(inventory, CePortablePrograms.Merge(inventory, null));
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void UnreadAccountsAreNamedOnceInOrder()
    {
        CeAppCoverage coverage = new([new("zed", CeAccountAppsRead.NoAccess), new("alice", CeAccountAppsRead.Read), new("Bob", CeAccountAppsRead.SignedOut), new("bob", CeAccountAppsRead.SignedOut)], [], false);
        CollectionAssert.AreEqual(UnreadInOrder, coverage.UnreadAccounts);
        Assert.AreEqual("Portable programs: none of the folders PC Steward searches is on this PC.", CeAppCoverageText.PortableFolders(coverage));
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task TheSearchWorksOnThisMachine()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows only");
        CeAppCoverageRead read = await new WindowsCeAppCoverageSource().ReadAsync(CancellationToken.None);
        Assert.IsTrue(read.Apps.All(app => app.NoUpdateSource && app.Origin != CeAppOrigin.ThisAccount && !string.IsNullOrWhiteSpace(app.Where)));
        Assert.IsTrue(read.Apps.Where(app => app.Origin == CeAppOrigin.OtherAccount).All(app => read.Coverage.OtherAccounts.Any(account => account.Name == app.Where && account.Read == CeAccountAppsRead.Read)));
        Assert.IsFalse(read.Coverage.OtherAccounts.Any(account => account.Name.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)), "the account that ran the check isn't another account");
    }
}

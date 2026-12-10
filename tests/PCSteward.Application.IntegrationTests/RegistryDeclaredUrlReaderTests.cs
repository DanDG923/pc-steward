using PCSteward.Inventory.Windows;

namespace PCSteward.Application.IntegrationTests;

/// <summary>FR-AIV-02 (ADR-038 rule 3): the AI version check's own read of each app's declared addresses.</summary>
[TestClass]
public sealed class RegistryDeclaredUrlReaderTests
{
    private static readonly string[] ExpectedWarnings = ["Machine32:access-denied", "CurrentUser:entry-budget-exceeded", "Machine64:blocked:unreadable"];

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void ReadsEachVisibleAppsTwoAddressesUnderTheSameKeyAsTheScan()
    {
        FakeRegistry registry = new();
        registry.Entries[RegistryViewKind.Machine64] =
        [
            Entry("{EDITOR}", "https://www.example.com/editor/updates?installId=42", "https://www.example.com/editor"),
            Entry("{ABOUT-ONLY}", null, "https://tools.example.org/"),
            Entry("{NONE}", null, null),
            Entry("{HIDDEN}", "https://hidden.example.com/", null, systemComponent: 1),
        ];
        registry.Entries[RegistryViewKind.CurrentUser] = [Entry("{EDITOR}", "https://user.example.com/updates", null)];

        RegistryDeclaredUrlResult result = new RegistryDeclaredUrlReader(registry).ReadAll();

        Assert.HasCount(3, result.Apps);
        AiVersionDeclaredUrls machineEditor = result.Apps.Single(app => app.StableProductKey == RegistryInventoryIdentity.ProductKey("registry", "{EDITOR}", "Machine", "x64"));
        Assert.AreEqual("https://www.example.com/editor/updates?installId=42", machineEditor.UpdateInfoUrl, "Read as written; the source policy drops the query later.");
        Assert.AreEqual("https://www.example.com/editor", machineEditor.AboutUrl);
        Assert.AreEqual("https://user.example.com/updates",
            result.Apps.Single(app => app.StableProductKey == RegistryInventoryIdentity.ProductKey("registry", "{EDITOR}", "User", "x64")).UpdateInfoUrl);
        Assert.IsNull(result.Apps.Single(app => app.AboutUrl == "https://tools.example.org/").UpdateInfoUrl);
        Assert.IsFalse(result.Apps.Any(app => app.UpdateInfoUrl == "https://hidden.example.com/"), "An entry Windows hides is skipped, as the scan skips it.");
    }

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void TheKeyMatchesTheProductKeyTheInventoryStores()
    {
        // The desktop and scheduled scans store registry apps under RegistryInventoryIdentity.ProductId(...).ToString("N").
        RegistryInventoryRecord record = new RegistryInventoryProvider(new ScanRegistry()).ReadAll().Records.Single();
        string inventoryKey = RegistryInventoryIdentity.ProductId(record.Provider, record.KeyName, record.Scope, record.Architecture).ToString("N");

        FakeRegistry registry = new();
        registry.Entries[RegistryViewKind.Machine32] = [Entry("  {TOOL}  ", "https://www.example.com/", null)];
        Assert.AreEqual(inventoryKey, new RegistryDeclaredUrlReader(registry).ReadAll().Apps.Single().StableProductKey);
    }

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void OnlyTextValuesAreAddressesAndLongOnesAreCut()
    {
        FakeRegistry registry = new();
        registry.Entries[RegistryViewKind.Machine64] =
        [
            new("{BINARY}", new Dictionary<string, object?> { ["URLUpdateInfo"] = new byte[] { 104, 116 }, ["URLInfoAbout"] = 7 }),
            Entry("{LONG}", "https://www.example.com/" + new string('a', 3000), null),
        ];

        RegistryDeclaredUrlResult result = new RegistryDeclaredUrlReader(registry).ReadAll();

        Assert.AreEqual(1024, result.Apps.Single().UpdateInfoUrl?.Length);
    }

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void FailuresAndBudgetsAreReportedWithoutStoppingOtherViews()
    {
        FakeRegistry registry = new() { Deny = RegistryViewKind.Machine32 };
        registry.Entries[RegistryViewKind.CurrentUser] = Enumerable.Range(0, RegistryInventoryProvider.MaximumEntriesPerView + 5).Select(index => Entry("user" + index, "https://www.example.com/", null));
        registry.Entries[RegistryViewKind.Machine64] = [new RegistryUninstallEntry("blocked", new Dictionary<string, object?>(), "unreadable"), Entry("good", "https://www.example.com/", null)];

        RegistryDeclaredUrlResult result = new RegistryDeclaredUrlReader(registry).ReadAll();

        Assert.AreEqual(RegistryInventoryProvider.MaximumEntriesPerView + 1, result.Apps.Count);
        CollectionAssert.IsSubsetOf(ExpectedWarnings, result.Warnings.ToArray());
    }

    private static RegistryUninstallEntry Entry(string key, string? updateInfo, string? about, object? systemComponent = null)
    {
        Dictionary<string, object?> values = [];
        if (updateInfo is not null) values["URLUpdateInfo"] = updateInfo;
        if (about is not null) values["URLInfoAbout"] = about;
        if (systemComponent is not null) values["SystemComponent"] = systemComponent;
        return new(key, values);
    }

    private sealed class FakeRegistry : IUninstallRegistryDeclaredUrls
    {
        public Dictionary<RegistryViewKind, IEnumerable<RegistryUninstallEntry>> Entries { get; } = [];
        public RegistryViewKind? Deny { get; init; }
        public IEnumerable<RegistryUninstallEntry> ReadDeclaredUrlEntries(RegistryViewKind view)
        {
            if (Deny == view) throw new UnauthorizedAccessException();
            return Entries.TryGetValue(view, out IEnumerable<RegistryUninstallEntry>? entries) ? entries : [];
        }
    }

    private sealed class ScanRegistry : IUninstallRegistry
    {
        public IEnumerable<RegistryUninstallEntry> ReadUninstallEntries(RegistryViewKind view) =>
            view == RegistryViewKind.Machine32 ? [new("  {TOOL}  ", new Dictionary<string, object?> { ["DisplayName"] = "Tool", ["DisplayVersion"] = "1.0" })] : [];
    }
}

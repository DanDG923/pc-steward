using PCSteward.Domain;
using PCSteward.Inventory.Windows;
using PCSteward.Provider.WinGet;
using PCSteward.Persistence.Sqlite;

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

        Assert.HasCount(2, result.Apps, "The inventory holds one app for a key name in two views, so its addresses are given once.");
        AiVersionDeclaredUrls editor = result.Apps.Single(app => app.StableProductKey == RegistryInventoryIdentity.ProductKey("{EDITOR}"));
        Assert.AreEqual("https://www.example.com/editor/updates?installId=42", editor.UpdateInfoUrl, "Read as written; the source policy drops the query later.");
        Assert.AreEqual("https://www.example.com/editor", editor.AboutUrl);
        Assert.IsNull(result.Apps.Single(app => app.AboutUrl == "https://tools.example.org/").UpdateInfoUrl);
        Assert.IsFalse(result.Apps.Any(app => app.UpdateInfoUrl == "https://hidden.example.com/"), "An entry Windows hides is skipped, as the scan skips it.");
    }

    /// <summary>
    /// Host test 2026-12-22: the reader named apps by the scan's working id, but the scan's normalization stores each app under its
    /// fingerprint, so on a real PC no app had a page. This goes through the scan, the database and the service, as the desktop does.
    /// </summary>
    [TestMethod]
    [TestCategory("FR-AIV-02")]
    [TestCategory("FR-AIV-09")]
    public async Task ARealScansAppsGetTheirOwnPagesForTheCheckAndTheComparison()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pcsteward-aiv-urls-{Guid.NewGuid():N}.db");
        try
        {
            SqliteDatabase store = new(path);
            await store.MigrateAsync(CancellationToken.None);
            using (InventoryScanOrchestrator scan = new(store, [new RegistryScan()])) Assert.IsTrue((await scan.ScanAsync(null, CancellationToken.None)).Succeeded);
            InventoryExperienceViewModel inventory = new();
            inventory.LoadInventory(await store.GetLastKnownGoodProductsAsync(CancellationToken.None), await store.GetLastKnownGoodInstancesAsync(CancellationToken.None));
            string tool = inventory.AllRows.Single(row => row.Name == "Tool").StableProductKey, editor = inventory.AllRows.Single(row => row.Name == "Editor").StableProductKey;

            FakeRegistry registry = new();
            registry.Entries[RegistryViewKind.Machine32] = [Entry("  {TOOL}  ", "https://www.example.com/tool", null)];
            registry.Entries[RegistryViewKind.CurrentUser] = [Entry("editor_is1", null, "https://www.example.org/editor")];
            AiVersionCheckService check = new(store, token => Task.FromResult<IReadOnlyCollection<AiVersionDeclaredUrls>?>(new RegistryDeclaredUrlReader(registry).ReadAll(token).Apps), null, () => DateTimeOffset.UtcNow);
            IReadOnlyList<AiVersionCandidateApp> candidates = AiVersionCheckService.Candidates(inventory.AllRows, [new(tool, UpdateIntelligenceStatus.Unmanaged, null, "No update source")]);
            AiVersionCheckState state = await check.LoadAsync(candidates, [new(new(editor, "Editor", null, "2.0"), "2.1")], CancellationToken.None);

            Assert.AreEqual(1, state.Coverage.UpdateInfo, "The check finds the page the app names.");
            Assert.AreEqual("https://www.example.org/editor", state.Comparison.Apps.Single().Sources.Single().Url, "The comparison finds the page the app names.");
        }
        finally
        {
            foreach (string suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void TheKeyIsTheOneWinGetsInstalledLinkUses() =>
        Assert.AreEqual(WingetCandidateCompatibilityRules.RegistryProductKey(["{TOOL}"]), RegistryInventoryIdentity.ProductKey("{TOOL}"));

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

    /// <summary>Gives the scan each entry as the desktop's and the scheduled scan's registry providers do.</summary>
    private sealed class RegistryScan : ILocalInventoryProvider
    {
        public string Name => "Windows uninstall registry";
        public TimeSpan Timeout => TimeSpan.FromSeconds(10);
        public Task<ProviderScanResult> ScanAsync(CancellationToken cancellationToken)
        {
            List<CanonicalProduct> products = [];
            List<InstallationInstance> instances = [];
            foreach (RegistryInventoryRecord record in new RegistryInventoryProvider(new ScanRegistry()).ReadAll(cancellationToken).Records)
            {
                Guid id = RegistryInventoryIdentity.ProductId(record.Provider, record.KeyName, record.Scope, record.Architecture);
                products.Add(new(id, id.ToString("N"), record.DisplayName!));
                instances.Add(new(RegistryInventoryIdentity.InstanceId(record.Provider, record.KeyName, record.Scope, record.Architecture), id, record.Provider, record.KeyName, record.DisplayVersion,
                    record.Scope, record.Architecture, record.Publisher, record.InstallDate, null, null, "Application"));
            }
            return Task.FromResult(new ProviderScanResult(products, instances, [], []));
        }
    }

    private sealed class ScanRegistry : IUninstallRegistry
    {
        public IEnumerable<RegistryUninstallEntry> ReadUninstallEntries(RegistryViewKind view) => view switch
        {
            RegistryViewKind.Machine32 => [Installed("  {TOOL}  ", "Tool", "1.0")],
            RegistryViewKind.CurrentUser => [Installed("editor_is1", "Editor", "2.0")],
            _ => [],
        };

        private static RegistryUninstallEntry Installed(string key, string name, string version) =>
            new(key, new Dictionary<string, object?> { ["DisplayName"] = name, ["DisplayVersion"] = version });
    }
}

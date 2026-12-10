using PCSteward.Domain;
using PCSteward.Persistence.Sqlite;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-AIV-01 to FR-AIV-10 (ADR-038): the AI check's service for the desktop page, against a real SQLite store with fake pages, a fake
/// model and a fake key. Loading fetches nothing; without the run's pieces nothing can be prepared or sent; a run is blocked with
/// words until AI is connected, a key is saved and prices are confirmed; and a run saves a finding for every app.
/// </summary>
[TestClass]
public sealed class AiVersionCheckServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);
    private static readonly AdvisoryAiModelProfile Claude = AiVersionLookupModels.ClaudeOpus55Candidate;
    private static readonly string[] ExpectedCandidates = ["editor", "nopub"];

    [TestMethod]
    [TestCategory("FR-AIV-01")]
    public void OnlyAppsNoUpdateSourceKnowsAreCandidates()
    {
        InventoryRow[] rows =
        [
            Row("editor", "Example Editor", "Example Ltd", "1.3.0"),
            Row("editor", "Example Editor (second row)", "Example Ltd", "1.3.0"),
            Row("winget", "Known App", "Known Ltd", "2.0"),
            Row("current", "Current App", "Current Ltd", "3.0"),
            Row("nopub", "No Publisher", " ", " "),
            Row("", "No Key", "Nobody", "1.0"),
        ];
        UpdateIntelligenceItem[] items =
        [
            new("editor", UpdateIntelligenceStatus.Unmanaged, null, "No update source"),
            new("winget", UpdateIntelligenceStatus.Unmanaged, null, "Under review", SourceCandidates: [new("winget", "Known.App", "2.1", "Known Ltd", "machine", "x64", null, SourceSnapshotState.Live, Now, MappingConfidence.Low, [])]),
            new("current", UpdateIntelligenceStatus.Current, null, "Current"),
            new("nopub", UpdateIntelligenceStatus.Unmanaged, null, "No update source"),
            new("", UpdateIntelligenceStatus.Unmanaged, null, "No update source"),
        ];

        IReadOnlyList<AiVersionCandidateApp> candidates = AiVersionCheckService.Candidates(rows, items);

        CollectionAssert.AreEqual(ExpectedCandidates, candidates.Select(app => app.StableProductKey).ToArray(), "An app with any source candidate is never a candidate.");
        Assert.AreEqual("Example Editor", candidates[0].DisplayName);
        Assert.IsNull(candidates[1].Publisher);
        Assert.IsNull(candidates[1].InstalledVersion);
    }

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    [TestCategory("FR-AIV-03")]
    public async Task LoadingReadsSavedPagesAddressesAndFindingsAndFetchesNothing()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        Assert.AreEqual(AiVersionUrlProblem.None, await fixture.Store.SaveOwnerUrlAsync("editor", "https://example.com/editor/download", Now, CancellationToken.None));
        AiVersionFinding editorFinding = AiVersionFinding.UnknownFor("editor", AiVersionReason.FetchFailed, "1.3.0", Now);
        await fixture.Store.SaveFindingsAsync([editorFinding, AiVersionFinding.UnknownFor("removed", AiVersionReason.NoSource, "1.0", Now)], CancellationToken.None);
        FakePages pages = new(_ => throw new AssertFailedException("Loading fetches nothing."));
        AiVersionCheckService service = fixture.Service(pages, new FakeModel(), present: true,
            declared: [new("tool", "https://tool.example.org/updates", null), new("editor", "https://example.com/editor", null)]);

        AiVersionCheckState state = await service.LoadAsync([new("editor", "Example Editor", "Example Ltd", "1.3.0"), new("tool", "Example Tool", null, "2.0"), new("bare", "Bare App", null, "1.0")],
            CancellationToken.None);

        Assert.IsTrue(state.AddressesRead);
        Assert.AreEqual(3, state.Coverage.Apps);
        Assert.AreEqual(1, state.Coverage.OwnerSaved, "A page the owner saved comes first.");
        Assert.AreEqual(1, state.Coverage.UpdateInfo);
        Assert.AreEqual(2, state.Coverage.DeclaredUsable);
        Assert.AreEqual(1, state.Coverage.WithoutPage);
        Assert.AreEqual(AiVersionSourceOrigin.OwnerSaved, state.Apps.Single(app => app.StableProductKey == "editor").Sources[0].Origin);
        Assert.AreEqual("editor", state.Findings.Single().StableProductKey, "A finding for an app no longer on the list isn't shown.");
        Assert.AreEqual("Example Tool", state.AppNames["tool"]);
        Assert.AreEqual(0, pages.Fetches);

        AiVersionCheckService unreadable = fixture.Service(pages, new FakeModel(), present: true, declared: null);
        AiVersionCheckState partial = await unreadable.LoadAsync([new("editor", "Example Editor", "Example Ltd", "1.3.0")], CancellationToken.None);
        Assert.IsFalse(partial.AddressesRead, "When the apps' own addresses can't be read, the page says so.");
        Assert.AreEqual(1, partial.Coverage.OwnerSaved);
    }

    [TestMethod]
    [TestCategory("FR-AIV-08")]
    public async Task WithoutTheRunsPiecesNothingCanBePreparedOrSent()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        AiVersionCheckService service = new(fixture.Store, _ => Task.FromResult<IReadOnlyCollection<AiVersionDeclaredUrls>?>([new("editor", "https://example.com/editor", null)]), null, () => Now);
        AiVersionCheckState state = await service.LoadAsync([new("editor", "Example Editor", "Example Ltd", "1.3.0")], CancellationToken.None);

        Assert.IsFalse(service.CanCheck);
        AiVersionCheckReadiness ready = await service.ReadinessAsync(state, null, CancellationToken.None);
        Assert.AreEqual(AiVersionCheckBlock.NotInThisBuild, ready.Block);
        Assert.IsFalse(ready.CanPrepare);
        Assert.AreEqual((null, null), await service.PrepareAsync(state, ready, CancellationToken.None));
        Assert.IsEmpty(await service.RunAsync(new(Claude, Fixture.Rates, AiVersionRunPlan.Create([], Fixture.Rates, AiVersionRunSettings.Defaults),
            new Dictionary<string, AiVersionPageEvidence>(), new Dictionary<string, string?>(), [AiVersionFinding.UnknownFor("editor", AiVersionReason.NoSource, "1.3.0", Now)]), CancellationToken.None));
        Assert.IsEmpty(await fixture.Store.GetLatestFindingsAsync(CancellationToken.None), "Nothing is saved either.");

        // The owner can still save a page, which the check uses once it is turned on.
        Assert.AreEqual(AiVersionUrlProblem.NotHttps, await service.SaveOwnerUrlAsync("editor", "http://example.com/editor", CancellationToken.None));
        Assert.AreEqual(AiVersionUrlProblem.None, await service.SaveOwnerUrlAsync("editor", "https://example.com/editor/download", CancellationToken.None));
        await service.RemoveOwnerUrlAsync("editor", CancellationToken.None);
        Assert.IsEmpty(await fixture.Store.GetOwnerUrlsAsync(CancellationToken.None));
    }

    [TestMethod]
    [TestCategory("FR-AIV-08")]
    [TestCategory("FR-BUD-01")]
    public async Task ARunIsBlockedWithWordsUntilAIIsConnectedAKeyIsSavedAndPricesAreConfirmed()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        AiVersionCheckService absentKey = fixture.Service(new FakePages(_ => throw new AssertFailedException("Nothing is fetched.")), new FakeModel(), present: false);
        AiVersionCheckService service = fixture.Service(new FakePages(_ => throw new AssertFailedException("Nothing is fetched.")), new FakeModel(), present: true);
        AiVersionCheckState none = await service.LoadAsync([], CancellationToken.None);
        AiVersionCheckState state = await service.LoadAsync([new("editor", "Example Editor", "Example Ltd", "1.3.0")], CancellationToken.None);

        Assert.AreEqual(AiVersionCheckBlock.NoApps, (await service.ReadinessAsync(none, null, CancellationToken.None)).Block);
        Assert.AreEqual(AiVersionCheckBlock.NotConnected, (await service.ReadinessAsync(state, null, CancellationToken.None)).Block);
        await fixture.Store.SetConnectedAsync(true, Now, CancellationToken.None);
        Assert.AreEqual(AiVersionCheckBlock.NoModelWithKey, (await absentKey.ReadinessAsync(state, null, CancellationToken.None)).Block);
        Assert.AreEqual(AiVersionCheckBlock.PricesNotConfirmed, (await service.ReadinessAsync(state, null, CancellationToken.None)).Block);

        AdvisoryAiTariff confirmed = await fixture.Store.ConfirmTariffAsync(Fixture.Rates, CancellationToken.None) ?? throw new AssertFailedException("The prices were not confirmed.");
        AiVersionCheckReadiness ready = await service.ReadinessAsync(state, null, CancellationToken.None);
        Assert.IsTrue(ready.CanPrepare);
        Assert.AreEqual(Claude, ready.Model);
        Assert.AreEqual(confirmed, ready.Tariff, "The run is priced at the newest confirmed prices.");

        AiVersionCheckService later = fixture.Service(new FakePages(_ => throw new AssertFailedException("Nothing is fetched.")), new FakeModel(), present: true, clock: Now.AddHours(25));
        Assert.AreEqual(AiVersionCheckBlock.PricesNotConfirmed, (await later.ReadinessAsync(state, null, CancellationToken.None)).Block, "Confirmed prices last 24 hours.");
    }

    [TestMethod]
    [TestCategory("FR-AIV-08")]
    [TestCategory("FR-AIV-10")]
    public async Task ARunSendsTheApprovedPreviewAndSavesAFindingForEveryApp()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.Store.SetConnectedAsync(true, Now, CancellationToken.None);
        _ = await fixture.Store.ConfirmTariffAsync(Fixture.Rates, CancellationToken.None);
        FakePages pages = new(source => source.Url.Host == "editor.example.com" ? "<h1>Example Editor 1.4.2 is the latest release</h1>" : null);
        FakeModel model = new();
        AiVersionCheckService service = fixture.Service(pages, model, present: true,
            declared: [new("editor", "https://editor.example.com/download", null), new("broken", "https://broken.example.com/", null)]);
        AiVersionCheckState state = await service.LoadAsync([new("editor", "Example Editor", "Example Ltd", "1.3.0"), new("broken", "Broken App", null, "1.0"), new("bare", "Bare App", null, "1.0")],
            CancellationToken.None);

        AiVersionCheckReadiness ready = await service.ReadinessAsync(state, null, CancellationToken.None);
        (AiVersionRunPreview? preview, AiVersionPreviewView? view) = await service.PrepareAsync(state, ready, CancellationToken.None);
        Assert.IsNotNull(preview);
        Assert.IsNotNull(view);
        Assert.IsTrue(view.CanSend);
        Assert.AreEqual("Example Editor", view.ToSend.Single().AppName);
        Assert.HasCount(2, view.NotSent);
        Assert.AreEqual(0, model.Calls, "Preparing asks no model.");

        IReadOnlyList<AiVersionFinding> findings = await service.RunAsync(preview, CancellationToken.None);
        Assert.AreEqual(1, model.Calls);
        Assert.HasCount(3, findings);
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound, findings.Single(finding => finding.StableProductKey == "editor").Verdict);
        AiVersionCheckState after = await service.LoadAsync(state.Apps.Select(app => new AiVersionCandidateApp(app.StableProductKey, app.DisplayName, app.Publisher, app.InstalledVersion)).ToList(),
            CancellationToken.None);
        Assert.HasCount(3, after.Findings, "Every app's finding is saved.");
        Assert.IsTrue(after.Findings.All(finding => !finding.IsActionable));
    }

    [TestMethod]
    [TestCategory("FR-AIV-08")]
    public void EveryBlockAndAddressProblemHasItsOwnWords()
    {
        foreach (AiVersionCheckBlock block in Enum.GetValues<AiVersionCheckBlock>().Where(block => block != AiVersionCheckBlock.None))
        {
            string text = AiVersionCheckService.BlockText(block);
            Assert.IsFalse(string.IsNullOrWhiteSpace(text), block.ToString());
            Assert.AreNotEqual("The AI check can't run just now.", text, block.ToString());
        }
        foreach (AiVersionUrlProblem problem in Enum.GetValues<AiVersionUrlProblem>())
            Assert.AreNotEqual("PC Steward can't use that address.", AiVersionCheckService.UrlProblemText(problem), problem.ToString());
    }

    private static InventoryRow Row(string key, string name, string publisher, string version) =>
        new(Guid.NewGuid(), name, publisher, "registry", "machine", version, "Unmanaged", "App", [], key);

    private sealed class Fixture : IAsyncDisposable
    {
        public static readonly AdvisoryAiTariff Rates = new(0, Claude.ModelId, Claude.ServiceTier, new(4_000_000), new(400_000), new(20_000_000), Now);
        private readonly string path;

        private Fixture(string path, SqliteDatabase store) { this.path = path; Store = store; }

        public SqliteDatabase Store { get; }

        public static async Task<Fixture> CreateAsync()
        {
            string path = Path.Combine(Path.GetTempPath(), $"pcsteward-aiv-check-{Guid.NewGuid():N}.db");
            SqliteDatabase store = new(path);
            await store.MigrateAsync(CancellationToken.None);
            return new(path, store);
        }

        public AiVersionCheckService Service(FakePages pages, FakeModel model, bool present, IReadOnlyCollection<AiVersionDeclaredUrls>? declared = null, DateTimeOffset? clock = null)
        {
            DateTimeOffset at = clock ?? Now.AddMinutes(1);
            AiVersionCheckRunParts run = new(new AiVersionLookupWorkflow(pages, model, () => at), Store, Store, [Claude], new FakeKeys(present));
            return new(Store, _ => declared is null ? throw new IOException("The registry couldn't be read.") : Task.FromResult<IReadOnlyCollection<AiVersionDeclaredUrls>?>(declared), run, () => at);
        }

        public ValueTask DisposeAsync()
        {
            foreach (string suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakePages(Func<AiVersionSource, string?> html) : IAiVersionPageFetcher
    {
        public int Fetches { get; private set; }

        public Task<AiVersionPageFetch> FetchAsync(AiVersionSource source, CancellationToken cancellationToken)
        {
            Fetches++;
            return Task.FromResult(html(source) is string page
                ? new AiVersionPageFetch(AiVersionFetchOutcome.Fetched, new(source, source.Url, Now, 200, new string('0', 64)), AiVersionPageKind.Html, page)
                : AiVersionPageFetch.Of(AiVersionFetchOutcome.Failed));
        }
    }

    private sealed class FakeModel : IAiVersionModelClient
    {
        public int Calls { get; private set; }

        public Task<AiVersionModelReply> AskAsync(AiVersionLookupRequest request, AiVersionApprovedCost approved, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new AiVersionModelReply(AiVersionModelOutcome.Answered, """{"result":"found","version":"1.4.2","quote":"Example Editor 1.4.2 is the latest release"}"""));
        }
    }

    private sealed class FakeKeys(bool present) : IAdvisoryAiCredentialStore
    {
        public AdvisoryAiProviderId Provider => AdvisoryAiProviderId.Anthropic;

        public Task<AdvisoryAiCredentialWrite> SaveAsync(AdvisoryAiApiKey key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<AdvisoryAiCredentialPresence> CheckPresenceAsync(CancellationToken cancellationToken) =>
            Task.FromResult(present ? AdvisoryAiCredentialPresence.Present : AdvisoryAiCredentialPresence.Absent);

        public Task<AdvisoryAiApiKey?> ReadForDispatchAsync(CancellationToken cancellationToken) => throw new AssertFailedException("The service never reads the key.");

        public Task<AdvisoryAiCredentialRemoval> RemoveAndVerifyAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

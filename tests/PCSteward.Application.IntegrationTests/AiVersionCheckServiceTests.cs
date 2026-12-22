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
    private static readonly AdvisoryAiModelProfile Claude = AiVersionLookupModels.ClaudeOpus56Candidate;
    private static readonly string[] ExpectedCandidates = ["editor", "nopub"];
    private static readonly string[] ComparisonApps = ["editor", "broken"];
    private static readonly string[] ComparisonOrder = ["Beta", "Gamma", "Alpha", "Delta"];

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
            Row("framework", "Microsoft.UI.Xaml.2.7", "Microsoft", "7.2409.9001.0") with { Classification = "Framework" },
        ];
        UpdateIntelligenceItem[] items =
        [
            new("editor", UpdateIntelligenceStatus.Unmanaged, null, "No update source"),
            new("winget", UpdateIntelligenceStatus.Unmanaged, null, "Under review", SourceCandidates: [new("winget", "Known.App", "2.1", "Known Ltd", "machine", "x64", null, SourceSnapshotState.Live, Now, MappingConfidence.Low, [])]),
            new("current", UpdateIntelligenceStatus.Current, null, "Current"),
            new("nopub", UpdateIntelligenceStatus.Unmanaged, null, "No update source"),
            new("", UpdateIntelligenceStatus.Unmanaged, null, "No update source"),
            new("framework", UpdateIntelligenceStatus.Unmanaged, null, "No update source"),
        ];

        IReadOnlyList<AiVersionCandidateApp> candidates = AiVersionCheckService.Candidates(rows, items);

        CollectionAssert.AreEqual(ExpectedCandidates, candidates.Select(app => app.StableProductKey).ToArray(), "An app with any source candidate is never a candidate, and neither is a part of Windows.");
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
        AiVersionCheckReadiness unanswered = await service.ReadinessAsync(state, null, CancellationToken.None);
        Assert.AreEqual(AdvisoryAiReservationProblem.ContinuityNotEstablished, unanswered.Spending, "The question about earlier AI use comes first.");
        await fixture.Store.DeclareContinuityAsync(AdvisoryAiContinuity.DeclaredNoPriorUse, Now, CancellationToken.None);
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
        _ = await fixture.ConnectAsync();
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
    [TestCategory("FR-BUD-01")]
    [DataRow(AdvisoryAiPaidRequestMode.Ordinary)]
    [DataRow(AdvisoryAiPaidRequestMode.FirstLiveTest)]
    public async Task ARunTheSpendingRecordWouldRefuseIsStoppedBeforeAnyPageIsFetched(AdvisoryAiPaidRequestMode mode)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        _ = await fixture.ConnectAsync(AdvisoryAiContinuity.PriorUseUnknown);
        AiVersionCheckService service = fixture.Service(new FakePages(_ => throw new AssertFailedException("Nothing is fetched.")), new FakeModel(), present: true,
            declared: [new("editor", "https://editor.example.com/download", null)], mode: mode);
        AiVersionCheckState state = await service.LoadAsync([new("editor", "Example Editor", "Example Ltd", "1.3.0")], CancellationToken.None);

        AiVersionCheckReadiness ready = await service.ReadinessAsync(state, null, CancellationToken.None);

        Assert.IsFalse(ready.CanPrepare);
        Assert.AreEqual(AiVersionCheckBlock.SpendingRefused, ready.Block);
        Assert.AreEqual(AdvisoryAiReservationProblem.PriorUseUnknown, ready.Spending);
        StringAssert.StartsWith(ready.Why, AdvisoryAiReservationRule.Explain(AdvisoryAiReservationProblem.PriorUseUnknown));
        Assert.AreEqual((null, null), await service.PrepareAsync(state, ready, CancellationToken.None));
    }

    [TestMethod]
    [TestCategory("FR-AIV-08")]
    [TestCategory("FR-BUD-01")]
    public async Task ARunNoLimitAllowsIsNeverOfferedForApprovalAndSaysWhichLimit()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        _ = await fixture.ConnectAsync();
        AiVersionCheckService service = fixture.Service(new FakePages(_ => "<h1>Example Editor 1.4.2 is the latest release</h1>"), new FakeModel(), present: true,
            declared: [new("editor", "https://editor.example.com/download", null)]);
        AiVersionCheckState state = await service.LoadAsync([new("editor", "Example Editor", "Example Ltd", "1.3.0")], CancellationToken.None);
        AiVersionCheckReadiness ready = await service.ReadinessAsync(state, null, CancellationToken.None);
        (AiVersionRunPreview? preview, _) = await service.PrepareAsync(state, ready, CancellationToken.None);
        Assert.IsNotNull(preview);
        MicroUsd worst = preview.Plan.Included.Single().WorstCase;
        Assert.IsTrue((await service.SendReadinessAsync(preview, CancellationToken.None)).CanPrepare);

        async Task<AiVersionCheckReadiness> WithCapAsync(MicroUsd cap)
        {
            AdvisoryAiSettings settings = await fixture.Store.GetSettingsAsync(CancellationToken.None);
            Assert.AreEqual(AdvisoryAiSettingsWrite.Saved, await fixture.Store.SaveLimitsAsync(settings.Limits with { RequestCap = cap }, settings.SettingsVersion, CancellationToken.None));
            return await service.SendReadinessAsync(preview, CancellationToken.None);
        }

        Assert.IsTrue((await WithCapAsync(worst)).CanPrepare, "Exactly at the limit is allowed.");
        AiVersionCheckReadiness refused = await WithCapAsync(new(worst.Value - 1));
        Assert.AreEqual(AdvisoryAiReservationProblem.AboveRequestCap, refused.Spending);
        StringAssert.StartsWith(refused.Why, "The most this request could cost is more than your limit per request.");
        Assert.AreEqual(0, (await fixture.Store.GetSummaryAsync(AdvisoryAiPeriod.Of(Now), CancellationToken.None)).Outstanding.Value, "Checking reserves nothing.");

        // A request a crash left unfinished doesn't block the check for good: a run recovers it first.
        Assert.IsTrue((await WithCapAsync(new(250_000))).CanPrepare);
        AdvisoryAiSettings now = await fixture.Store.GetSettingsAsync(CancellationToken.None);
        AdvisoryAiReservationRequest interrupted = new(Guid.NewGuid(), Claude.ModelId, Claude.ProfileVersion, now.BindingFor(preview.Tariff), 16_384, 2_048, worst, false, Now.AddMinutes(1));
        Assert.IsTrue((await fixture.Store.ReserveAsync(interrupted, now.Limits, AdvisoryAiPaidRequestMode.Ordinary, preview.Tariff, Claude, CancellationToken.None)).Reserved);
        Assert.IsTrue((await service.SendReadinessAsync(preview, CancellationToken.None)).CanPrepare);

        await fixture.Store.SetConnectedAsync(false, Now, CancellationToken.None);
        Assert.AreEqual(AdvisoryAiReservationProblem.ApprovalOutdated, (await service.SendReadinessAsync(preview, CancellationToken.None)).Spending);
        AiVersionRunPreview nothing = preview with { Plan = AiVersionRunPlan.Create([], preview.Tariff, AiVersionRunSettings.Defaults) };
        Assert.IsTrue((await service.SendReadinessAsync(nothing, CancellationToken.None)).CanPrepare, "A preview with nothing to send still shows its results.");
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void TheComparisonsAppsAreThoseWinGetKnowsAndNeverTheChecksOwn()
    {
        InventoryRow[] rows = [Row("editor", "Example Editor", "Example Ltd", "1.3.0"), Row("editor", "Example Editor (second row)", "Example Ltd", "1.3.0"), Row("bare", "Bare App", "", "1.0")];
        UpdateIntelligenceItem[] items = [WingetItem("editor", "1.4.2"), new("bare", UpdateIntelligenceStatus.Unmanaged, null, "No update source"), WingetItem("not-installed", "2.0")];

        AiVersionShadowCandidate app = AiVersionCheckService.ShadowCandidates(rows, items).Single();

        Assert.AreEqual("Example Editor", app.App.DisplayName);
        Assert.AreEqual("1.4.2", app.WingetVersion);
        Assert.AreEqual("bare", AiVersionCheckService.Candidates(rows, items).Single().StableProductKey);
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public async Task AComparisonSavesScoresOnlyAndNeverSendsWinGetsVersion()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        _ = await fixture.ConnectAsync();
        FakePages pages = new(source => source.Url.Host == "editor.example.com" ? "<h1>Example Editor 1.4.2 is the latest release</h1>" : null);
        FakeModel model = new();
        AiVersionCheckService service = fixture.Service(pages, model, present: true,
            declared: [new("editor", "https://editor.example.com/download", null), new("broken", "https://broken.example.com/", null)]);
        AiVersionShadowCandidate[] winget =
        [
            new(new("editor", "Example Editor", "Example Ltd", "1.3.0"), "1.9.77"),
            new(new("broken", "Broken App", null, "1.0"), "1.1"),
            new(new("nopage", "No Page App", null, "1.0"), "1.1"),
        ];
        AiVersionCheckState state = await service.LoadAsync([], winget, CancellationToken.None);
        Assert.AreEqual(3, state.Comparison.WingetApps);
        CollectionAssert.AreEquivalent(ComparisonApps, state.Comparison.Apps.Select(app => app.StableProductKey).ToArray(), "An app with no page can't be compared.");
        Assert.AreEqual(AiVersionCheckBlock.NoApps, (await service.ReadinessAsync(state, null, CancellationToken.None)).Block, "The check itself still has no apps.");

        AiVersionCheckReadiness ready = await service.ComparisonReadinessAsync(state, null, CancellationToken.None);
        (AiVersionComparisonRun? run, AiVersionPreviewView? view) = await service.PrepareComparisonAsync(state, ready, CancellationToken.None);
        Assert.IsNotNull(run);
        Assert.IsNotNull(view);
        Assert.AreEqual(0, model.Calls, "Preparing asks no model.");
        Assert.AreEqual("Example Editor", view.ToSend.Single().AppName);
        Assert.IsNotNull(view.Storage);
        StringAssert.StartsWith(view.Coverage, "WinGet gives the latest version of 3 apps here; 2 have a page PC Steward may read.");
        Assert.IsFalse(run.Preview.Plan.Included.Single().Request.BodyText.Contains("1.9.77", StringComparison.Ordinal), "The model never sees the answer it is scored against.");

        IReadOnlyList<AiVersionShadowResult> results = await service.RunComparisonAsync(run, CancellationToken.None);
        Assert.AreEqual(1, model.Calls);
        Assert.AreEqual(AiVersionShadowOutcome.Disagrees, results.Single(result => result.StableProductKey == "editor").Outcome);
        Assert.AreEqual(AiVersionShadowOutcome.Unknown, results.Single(result => result.StableProductKey == "broken").Outcome);
        Assert.IsEmpty(await fixture.Store.GetLatestFindingsAsync(CancellationToken.None), "A comparison never saves a finding.");
        Assert.HasCount(2, (await service.LoadAsync([], winget, CancellationToken.None)).Comparison.Results);
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public async Task AComparisonStartsWithAppsNotComparedYetAndFetchesOneRunsWorth()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        _ = await fixture.ConnectAsync();
        string[] keys = [.. Enumerable.Range(0, 25).Select(index => $"app{index:00}")];
        FakePages pages = new(_ => null);
        AiVersionCheckService service = fixture.Service(pages, new FakeModel(), present: true, declared: [.. keys.Select(key => new AiVersionDeclaredUrls(key, $"https://{key}.example.com/", null))]);
        AiVersionShadowCandidate[] winget = [.. keys.Select(key => new AiVersionShadowCandidate(new(key, "Example " + key, null, "1.0"), "2.0"))];
        await fixture.Store.SaveShadowResultsAsync([new("app00", "2.0", AiVersionShadowOutcome.Unknown, AiVersionVerdict.Unknown, AiVersionReason.FetchFailed, null, null, null, Now),
            new("app01", "2.0", AiVersionShadowOutcome.Unknown, AiVersionVerdict.Unknown, AiVersionReason.FetchFailed, null, null, null, Now.AddDays(-1))], CancellationToken.None);

        AiVersionCheckState state = await service.LoadAsync([], winget, CancellationToken.None);
        (AiVersionComparisonRun? run, _) = await service.PrepareComparisonAsync(state, await service.ComparisonReadinessAsync(state, null, CancellationToken.None), CancellationToken.None);

        Assert.AreEqual("app02", state.Comparison.Apps[0].StableProductKey);
        Assert.AreEqual("app01", state.Comparison.Apps[^2].StableProductKey, "Then the oldest result.");
        Assert.AreEqual("app00", state.Comparison.Apps[^1].StableProductKey);
        Assert.AreEqual(AiVersionRunSettings.Defaults.MaximumApps, pages.Fetches);
        Assert.HasCount(AiVersionRunSettings.Defaults.MaximumApps, run!.WingetVersions);
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public async Task WithoutTheRunsPiecesOrAnyPageThereIsNothingToCompare()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        AiVersionCheckService service = fixture.Service(new FakePages(_ => throw new AssertFailedException("Nothing is fetched.")), new FakeModel(), present: true, declared: []);
        AiVersionCheckState state = await service.LoadAsync([], [new(new("nopage", "No Page App", null, "1.0"), "1.1")], CancellationToken.None);
        Assert.AreEqual(AiVersionCheckBlock.NoWingetApps, (await service.ComparisonReadinessAsync(state, null, CancellationToken.None)).Block);

        AiVersionCheckService off = new(fixture.Store, _ => Task.FromResult<IReadOnlyCollection<AiVersionDeclaredUrls>?>([]), null, () => Now);
        AiVersionCheckReadiness blocked = await off.ComparisonReadinessAsync(state, null, CancellationToken.None);
        Assert.AreEqual(AiVersionCheckBlock.NotInThisBuild, blocked.Block);
        Assert.AreEqual((null, null), await off.PrepareComparisonAsync(state, blocked, CancellationToken.None));
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void TheComparisonsWordsCountTheScoreAndPutDisagreementsFirst()
    {
        AiVersionShadowResult agrees = new("a", "2.0", AiVersionShadowOutcome.Agrees, AiVersionVerdict.NewerVersionFound, AiVersionReason.None, "2.0.0", Claude.ModelId, 640, Now);
        AiVersionComparisonState state = new(5, [], new Dictionary<string, string>(), new Dictionary<string, string> { ["a"] = "Alpha", ["b"] = "Beta", ["c"] = "Gamma", ["d"] = "Delta" },
        [
            agrees,
            agrees with { StableProductKey = "b", WingetVersion = "3.0", Outcome = AiVersionShadowOutcome.Disagrees },
            agrees with { StableProductKey = "c", Outcome = AiVersionShadowOutcome.Unknown, Verdict = AiVersionVerdict.Unknown, Reason = AiVersionReason.ModelSaidUnknown, PageVersion = null },
            agrees with { StableProductKey = "d", ModelId = null, OutputTokens = null },
        ]);

        AiVersionComparisonView view = AiVersionCheckPresentation.Comparison(state);

        Assert.AreEqual("4 apps compared: 2 agreed with WinGet, 1 disagreed, 1 unknown. When the check named a version, it agreed 67% of the time. 1 version was read from a release feed without AI.", view.Summary);
        CollectionAssert.AreEqual(ComparisonOrder, view.Rows.Select(row => row.AppName).ToArray());
        Assert.AreEqual("The page showed 2.0.0; WinGet had 3.0. Check the maker's site to see which was right: WinGet can be behind too.", view.Rows[0].Result);
        Assert.AreEqual("Claude couldn't tell from the page. WinGet had 2.0.", view.Rows[1].Result);
        Assert.AreEqual("9 Dec 2026. 640 output tokens used, thinking included.", view.Rows[0].Detail);
        Assert.AreEqual("9 Dec 2026. Read from its release feed, without AI.", view.Rows[3].Detail);
        Assert.IsNull(AiVersionCheckPresentation.Comparison(AiVersionComparisonState.Empty).Summary);
    }

    private static UpdateIntelligenceItem WingetItem(string key, string version) => new(key, UpdateIntelligenceStatus.VerifiedUpdate,
        new("winget", "Example." + key, version, MappingConfidence.High, MappingOrigin.Automatic, "Test", false, [], VersionComparison.Compare(new("1.0", version))), "Update");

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

        /// <summary>Connected, with confirmed prices and no earlier AI use: what a first paid request needs.</summary>
        public async Task<AdvisoryAiTariff> ConnectAsync(AdvisoryAiContinuity earlierUse = AdvisoryAiContinuity.DeclaredNoPriorUse)
        {
            await Store.SetConnectedAsync(true, Now, CancellationToken.None);
            await Store.DeclareContinuityAsync(earlierUse, Now, CancellationToken.None);
            return await Store.ConfirmTariffAsync(Rates, CancellationToken.None) ?? throw new AssertFailedException("The prices were not confirmed.");
        }

        public AiVersionCheckService Service(FakePages pages, FakeModel model, bool present, IReadOnlyCollection<AiVersionDeclaredUrls>? declared = null, DateTimeOffset? clock = null,
            AdvisoryAiPaidRequestMode mode = AdvisoryAiPaidRequestMode.Ordinary)
        {
            DateTimeOffset at = clock ?? Now.AddMinutes(1);
            AiVersionCheckRunParts run = new(new AiVersionLookupWorkflow(pages, model, () => at), Store, Store, [Claude], new FakeKeys(present), mode);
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

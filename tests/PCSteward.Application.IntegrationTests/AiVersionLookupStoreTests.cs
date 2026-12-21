using Microsoft.Data.Sqlite;
using PCSteward.Domain;
using PCSteward.Persistence.Sqlite;

namespace PCSteward.Application.IntegrationTests;

/// <summary>FR-AIV-02, FR-AIV-03 and FR-AIV-08: the app list, the saved pages and the stored findings of the AI version check.</summary>
[TestClass]
public sealed class AiVersionLookupStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);
    private static readonly AiVersionSourceOrigin[] PolicyOrder = [AiVersionSourceOrigin.OwnerSaved, AiVersionSourceOrigin.AppUpdateInfoUrl, AiVersionSourceOrigin.AppInfoAboutUrl];
    private static readonly string[] OwnerSavedThenOwn = ["https://www.example.com/my-page", "https://www.example.com/editor/updates?installId=42", "https://www.example.com/editor"];

    // ---- The app list ----

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void EachAppGetsTheOwnersPageThenItsOwnTwoAddresses()
    {
        AiVersionCandidateApp[] apps = [new("editor", "Example Editor", "Example Ltd", "1.4.2"), new("tool", "Tool", null, "2.0"), new("editor", "Example Editor (again)", null, "1.0"), new(" ", "Blank", null, null)];
        AiVersionDeclaredUrls[] declared =
        [
            new("editor", "https://www.example.com/editor/updates?installId=42", "https://www.example.com/editor"),
            new("editor", "https://second.example.com/", null),
            new("not-listed", "https://www.example.com/other", null),
        ];
        Dictionary<string, string> saved = new() { ["editor"] = "https://www.example.com/my-page" };

        IReadOnlyList<AiVersionLookupApp> list = AiVersionLookupApps.Build(apps, declared, saved);

        Assert.HasCount(2, list, "Each app once, in the order given; an app with no key is left out.");
        AiVersionLookupApp editor = list[0];
        Assert.AreEqual("Example Editor", editor.DisplayName);
        CollectionAssert.AreEqual(OwnerSavedThenOwn, editor.Sources.Select(source => source.Url).ToArray());
        CollectionAssert.AreEqual(PolicyOrder, editor.Sources.Select(source => source.Origin).ToArray());
        Assert.IsEmpty(list[1].Sources, "An app with no address is still listed, so the preview can say it has no page.");
    }

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void CoverageCountsWhichAppsHaveAPageThatMayBeFetched()
    {
        AiVersionCandidateApp[] apps = [new("a", "A", null, "1"), new("b", "B", null, "1"), new("c", "C", null, "1"), new("d", "D", null, "1"), new("e", "E", null, "1")];
        AiVersionDeclaredUrls[] declared =
        [
            new("a", "https://a.example.com/updates", null),
            new("b", "http://b.example.com/updates", "https://b.example.com/"),
            new("c", "https://192.168.1.10/", null),
            new("d", "https://d.example.com/", null),
        ];
        Dictionary<string, string> saved = new() { ["d"] = "https://mine.example.com/", ["e"] = "https://e.example.com/" };

        AiVersionSourceCoverage coverage = AiVersionLookupApps.Coverage([.. AiVersionLookupApps.Build(apps, declared, saved)]);

        Assert.AreEqual(5, coverage.Apps);
        Assert.AreEqual(2, coverage.OwnerSaved);
        Assert.AreEqual(1, coverage.UpdateInfo);
        Assert.AreEqual(1, coverage.AboutOnly, "b's update address is plain http, so its about page is used.");
        Assert.AreEqual(4, coverage.WithPage);
        Assert.AreEqual(1, coverage.WithoutPage, "c's only address is a private IP.");
        Assert.AreEqual(3, coverage.DeclaredUsable, "a, b and d declare a usable page themselves; c doesn't, and e's is the owner's.");
    }

    // ---- Saved pages ----

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public async Task ASavedPageMustPassTheSourcePolicyAndIsReadBackChecked()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();

        Assert.AreEqual(AiVersionUrlProblem.None, await database.Store.SaveOwnerUrlAsync("editor", "https://www.example.com/editor/releases?channel=stable#latest", Now, CancellationToken.None));
        Assert.AreEqual(AiVersionUrlProblem.NotHttps, await database.Store.SaveOwnerUrlAsync("tool", "http://www.example.com/", Now, CancellationToken.None));
        Assert.AreEqual(AiVersionUrlProblem.IpLiteral, await database.Store.SaveOwnerUrlAsync("tool", "https://10.0.0.1/", Now, CancellationToken.None));
        Assert.AreEqual(AiVersionUrlProblem.None, await database.Store.SaveOwnerUrlAsync("old", "https://old.example.com/", Now, CancellationToken.None));
        await database.Store.RemoveOwnerUrlAsync("old", CancellationToken.None);

        // A row edited outside PC Steward to point at a local address is left out.
        await database.ExecuteAsync("INSERT INTO ai_version_owner_urls VALUES ('edited', 'https://localhost/', '2026-12-09T20:00:00.0000000+00:00');");

        IReadOnlyDictionary<string, string> urls = await database.Store.GetOwnerUrlsAsync(CancellationToken.None);
        Assert.HasCount(1, urls);
        Assert.AreEqual("https://www.example.com/editor/releases?channel=stable", urls["editor"], "The owner's query is kept; the fragment is dropped.");

        Assert.AreEqual(AiVersionUrlProblem.None, await database.Store.SaveOwnerUrlAsync("editor", "https://www.example.com/news", Now, CancellationToken.None));
        Assert.AreEqual("https://www.example.com/news", (await database.Store.GetOwnerUrlsAsync(CancellationToken.None))["editor"], "Saving again replaces the page.");
    }

    // ---- Findings ----

    [TestMethod]
    [TestCategory("FR-AIV-03")]
    public async Task FindingsAreStoredWithAllTheirEvidenceAndTheNewestPerAppIsRead()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        AiVersionFinding older = Finding("editor", AiVersionVerdict.MatchesVendorPage, "1.4.2") with { CheckedAtUtc = Now.AddDays(-7) };
        AiVersionFinding newer = Finding("editor", AiVersionVerdict.NewerVersionFound, "1.5.0") with { ModelOutputTokens = 812 };
        AiVersionFinding feed = Finding("tool", AiVersionVerdict.MatchesVendorPage, "1.4.2") with { ModelId = null, Quote = "<title>Version 1.4.2</title>", ReadBy = AiVersionReadMethod.ReleaseFeed };
        AiVersionFinding unknown = AiVersionFinding.UnknownFor("viewer", AiVersionReason.NoSource, "3.0", Now);

        await database.Store.SaveFindingsAsync([older], CancellationToken.None);
        await database.Store.SaveFindingsAsync([newer, feed, unknown], CancellationToken.None);

        IReadOnlyList<AiVersionFinding> latest = await database.Store.GetLatestFindingsAsync(CancellationToken.None);
        Assert.HasCount(3, latest);
        Assert.AreEqual(newer, latest.Single(finding => finding.StableProductKey == "editor"));
        Assert.AreEqual(812, latest.Single(finding => finding.StableProductKey == "editor").ModelOutputTokens);
        Assert.AreEqual(AiVersionReadMethod.ReleaseFeed, latest.Single(finding => finding.StableProductKey == "tool").ReadBy);
        Assert.AreEqual(unknown, latest.Single(finding => finding.StableProductKey == "viewer"));

        await database.Store.ClearFindingsAsync(CancellationToken.None);
        Assert.IsEmpty(await database.Store.GetLatestFindingsAsync(CancellationToken.None));
    }

    [TestMethod]
    [TestCategory("FR-AIV-08")]
    public async Task AnEditedRowCantClaimANewerVersionOrAMatch()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await database.Store.SaveFindingsAsync([Finding("good", AiVersionVerdict.NewerVersionFound, "1.5.0")], CancellationToken.None);
        const string Columns = "stable_product_key,verdict,reason,installed_version,page_version,quote,source_origin,requested_url,final_url,fetched_at,http_status,page_sha256,model_id,checked_at,read_by";
        const string Evidence = "2, 'https://www.example.com/download', 'https://www.example.com/download', '2026-12-09T20:00:00.0000000+00:00', 200, 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'claude-opus-5-6', '2026-12-09T20:00:00.0000000+00:00', 1";
        await database.ExecuteAsync(
            $"INSERT INTO ai_version_findings({Columns}) VALUES ('older-as-newer', 1, 0, '2.0', '1.5.0', 'Example Editor 1.5.0', {Evidence}); " +
            $"INSERT INTO ai_version_findings({Columns}) VALUES ('no-quote', 2, 0, '1.5.0', '1.5.0', NULL, {Evidence}); " +
            $"INSERT INTO ai_version_findings({Columns}) VALUES ('prerelease', 1, 0, '1.0-beta', '2.0-beta', 'Example Editor 2.0-beta', {Evidence}); " +
            $"INSERT INTO ai_version_findings({Columns}) VALUES ('bad-verdict', 9, 0, '1.0', '2.0', 'Example Editor 2.0', {Evidence}); " +
            $"INSERT INTO ai_version_findings({Columns}) VALUES ('wrapped-verdict', 4294967297, 0, '1.0', '2.0', 'Example Editor 2.0', {Evidence}); " +
            $"INSERT INTO ai_version_findings({Columns}) VALUES ('text-verdict', 'newer', 0, '1.0', '2.0', 'Example Editor 2.0', {Evidence}); " +
            "INSERT INTO ai_version_findings(stable_product_key,verdict,reason,installed_version,page_version,quote,source_origin,requested_url,final_url,fetched_at,http_status,page_sha256,model_id,checked_at,read_by) " +
            "VALUES ('http-page', 1, 0, '1.0', '2.0', 'Example Editor 2.0', 2, 'http://www.example.com/', 'http://www.example.com/', '2026-12-09T20:00:00Z', 200, 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'm', '2026-12-09T20:00:00Z', 1);");

        IReadOnlyList<AiVersionFinding> latest = await database.Store.GetLatestFindingsAsync(CancellationToken.None);

        Assert.AreEqual("good", latest.Single().StableProductKey);
    }

    [TestMethod]
    [TestCategory("FR-AIV-08")]
    public async Task AnInconsistentFindingIsNeverSaved()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        AiVersionFinding claimed = Finding("editor", AiVersionVerdict.NewerVersionFound, "1.4.2");
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => database.Store.SaveFindingsAsync([claimed], CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => database.Store.SaveFindingsAsync([Finding(" editor", AiVersionVerdict.NewerVersionFound, "1.5.0")], CancellationToken.None));
        Assert.IsEmpty(await database.Store.GetLatestFindingsAsync(CancellationToken.None));
    }

    [TestMethod]
    [TestCategory("FR-AIV-03")]
    public async Task OnlyTheNewestFindingsAreKept()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        AiVersionFinding[] batch = [.. Enumerable.Range(0, SqliteDatabase.MaximumAiVersionFindings + 10).Select(index => AiVersionFinding.UnknownFor("app" + index, AiVersionReason.NoSource, "1.0", Now))];
        await database.Store.SaveFindingsAsync(batch, CancellationToken.None);

        IReadOnlyList<AiVersionFinding> latest = await database.Store.GetLatestFindingsAsync(CancellationToken.None);

        Assert.HasCount(SqliteDatabase.MaximumAiVersionFindings, latest);
        Assert.IsFalse(latest.Any(finding => finding.StableProductKey == "app0"), "The oldest rows went first.");
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public async Task ComparisonResultsAreKeptApartFromFindingsAndTheNewestPerAppIsRead()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        AiVersionShadowResult agrees = Shadow("editor", "1.5.0", AiVersionShadowOutcome.Agrees, "1.5.0");
        await database.Store.SaveShadowResultsAsync([agrees with { WingetVersion = "1.6", Outcome = AiVersionShadowOutcome.Disagrees }], CancellationToken.None);
        await database.Store.SaveShadowResultsAsync([agrees], CancellationToken.None);

        Assert.AreEqual(agrees, (await database.Store.GetLatestShadowResultsAsync(CancellationToken.None)).Single());
        Assert.IsEmpty(await database.Store.GetLatestFindingsAsync(CancellationToken.None), "A comparison is never a finding.");

        await database.Store.ClearFindingsAsync(CancellationToken.None);
        Assert.IsEmpty(await database.Store.GetLatestShadowResultsAsync(CancellationToken.None));
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public async Task AnEditedOrInconsistentComparisonResultNeverCounts()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        AiVersionShadowResult good = Shadow("good", "1.5.0", AiVersionShadowOutcome.Agrees, "1.5.0");
        await database.Store.SaveShadowResultsAsync([good], CancellationToken.None);
        const string Insert = "INSERT INTO ai_version_shadow_results(stable_product_key,winget_version,outcome,verdict,reason,page_version,model_id,output_tokens,checked_at) VALUES ";
        await database.ExecuteAsync(
            Insert + "('false-agree', '1.6', 0, 1, 0, '1.5.0', 'm', 5, '2026-12-09T20:00:00Z'); " +
            Insert + "('unknown-as-agree', '1.5.0', 0, 0, 18, '1.5.0', 'm', 5, '2026-12-09T20:00:00Z'); " +
            Insert + "('not-asked', '1.5.0', 2, 0, 10, NULL, 'm', NULL, '2026-12-09T20:00:00Z'); " +
            Insert + "('over-cap', '1.5.0', 2, 0, 9, NULL, NULL, NULL, '2026-12-09T20:00:00Z'); " +
            Insert + "('negative-tokens', '1.5.0', 0, 1, 0, '1.5.0', 'm', -5, '2026-12-09T20:00:00Z'); " +
            Insert + "('wrapped', '1.5.0', 4294967296, 1, 0, '1.5.0', 'm', 5, '2026-12-09T20:00:00Z'); " +
            Insert + "('no-time', '1.5.0', 0, 1, 0, '1.5.0', 'm', 5, 'yesterday');");

        Assert.AreEqual("good", (await database.Store.GetLatestShadowResultsAsync(CancellationToken.None)).Single().StableProductKey);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => database.Store.SaveShadowResultsAsync([good with { WingetVersion = "9.9" }], CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => database.Store.SaveShadowResultsAsync([good with { StableProductKey = " good" }], CancellationToken.None));
    }

    private static AiVersionShadowResult Shadow(string key, string winget, AiVersionShadowOutcome outcome, string pageVersion) =>
        new(key, winget, outcome, AiVersionVerdict.NewerVersionFound, AiVersionReason.None, pageVersion, "claude-opus-5-6", 512, Now);

    private static AiVersionFinding Finding(string key, AiVersionVerdict verdict, string pageVersion) =>
        new(key, verdict, AiVersionReason.None, "1.4.2", pageVersion, "Example Editor " + pageVersion, AiVersionSourceOrigin.AppUpdateInfoUrl, new Uri("https://www.example.com/download"),
            new Uri("https://www.example.com/download"), Now, 200, new string('a', 64), "claude-opus-5-6", Now) { ReadBy = AiVersionReadMethod.ModelQuote };

    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly string path;
        private TestDatabase(string path, SqliteDatabase store) { this.path = path; Store = store; }
        public SqliteDatabase Store { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            string path = Path.Combine(Path.GetTempPath(), $"pcsteward-aiversion-{Guid.NewGuid():N}.db");
            SqliteDatabase store = new(path);
            await store.MigrateAsync(CancellationToken.None);
            return new TestDatabase(path, store);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            await connection.OpenAsync();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        public ValueTask DisposeAsync() { File.Delete(path); return ValueTask.CompletedTask; }
    }
}

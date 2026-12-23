using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PCSteward.ArchitectureTests;

/// <summary>
/// ADR-038, FR-AIV-02/05/08: the AI version check's two network classes are narrow, and its findings reach nothing that can act.
/// The page fetcher uses no proxy, cookies, credentials or automatic redirect, and connects only to an address it checked as public.
/// The Claude client follows no redirect, sends no cookies or ambient credentials and uses only the Anthropic registry entry.
/// No code outside the check names its finding or ports, so no finding can become an update job.
/// </summary>
[TestClass]
public sealed class AiVersionLookupBoundaryTests
{
    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine([CompiledIlScanner.FindRepositoryRoot(), "src", .. parts]));

    [TestMethod]
    public void ThePageFetcherUsesNoProxyCookiesOrCredentialsAndConnectsOnlyToCheckedPublicAddresses()
    {
        string source = Source("PCSteward.AdvisoryAi.Windows", "VersionPageFetcher.cs");
        foreach (string required in new[]
        {
            "UseProxy = false", "AllowAutoRedirect = false", "UseCookies = false", "Credentials = null", "PreAuthenticate = false",
            "ConnectCallback = ConnectToPublicAddressAsync", "AiVersionSourcePolicy.IsPublicAddress", "AiVersionSourcePolicy.IsAllowedRedirect",
        })
        {
            StringAssert.Contains(source, required, required);
        }

        foreach (string forbidden in new[] { "Authorization", "x-api-key", "IAdvisoryAiCredentialStore", "Environment.", "Process.", "File." })
            Assert.IsFalse(source.Contains(forbidden, StringComparison.Ordinal), forbidden);
    }

    [TestMethod]
    public void TheClaudeClientFollowsNoRedirectAndUsesOnlyTheAnthropicRoute()
    {
        string source = Source("PCSteward.AdvisoryAi.Windows", "AnthropicVersionLookupClient.cs");
        foreach (string required in new[] { "AllowAutoRedirect = false", "UseCookies = false", "Credentials = null", "PreAuthenticate = false", "AdvisoryAiProviders.Anthropic", "new AuthenticationHeaderValue(\"Bearer\"" })
            StringAssert.Contains(source, required, required);
        foreach (string forbidden in new[] { "anthropic-beta", "anthropic-workspace-id", "x-api-key\"", "AllowAutoRedirect = true", "UseCookies = true", "UseDefaultCredentials = true", "Environment.", "Process.", "File." })
            Assert.IsFalse(source.Contains(forbidden, StringComparison.Ordinal), forbidden);
        Assert.IsFalse(Regex.IsMatch(source, "\"https?://"), "no literal address: the route comes from the provider registry");
    }

    [TestMethod]
    public void OnlyTheCheckItselfNamesItsFindingsAndPorts()
    {
        string src = Path.Combine(CompiledIlScanner.FindRepositoryRoot(), "src");
        string[] allowed =
        [
            Path.Combine(src, "PCSteward.Domain", "AiVersionFinding.cs"),
            Path.Combine(src, "PCSteward.Domain", "AiVersionLookupRun.cs"),
            // FR-AIV-12: the web-search check's fixed terms, request and finding rules. It opens nothing and names no port.
            Path.Combine(src, "PCSteward.Domain", "AiVersionSearch.cs"),
            Path.Combine(src, "PCSteward.Domain", "AiVersionCeRules.cs"),
            Path.Combine(src, "PCSteward.Application", "AiVersionLookupWorkflow.cs"),
            // FR-AIV-03 and FR-AIV-08: where findings are kept, and the read-back checks. Neither names a fetcher, a model or a job.
            Path.Combine(src, "PCSteward.Application", "AiVersionLookupStore.cs"),
            Path.Combine(src, "PCSteward.Persistence.Sqlite", "SqliteAiVersionLookup.cs"),
            Path.Combine(src, "PCSteward.AdvisoryAi.Windows", "VersionPageFetcher.cs"),
            Path.Combine(src, "PCSteward.AdvisoryAi.Windows", "AnthropicVersionLookupClient.cs"),
            // FR-AIV-06 (ADR-029): the ledgered client, which reserves, reads the key, claims, sends once and settles.
            Path.Combine(src, "PCSteward.Application", "AiVersionPaidRequests.cs"),
            // FR-AIV-08 to FR-AIV-10: the page's words for the preview and results; it starts nothing.
            Path.Combine(src, "PCSteward.Application", "AiVersionCheckPresentation.cs"),
            // FR-AIV-10: the evidence report shows findings as notes under the apps to confirm; it acts on nothing.
            Path.Combine(src, "PCSteward.Application", "CyberEssentialsEvidenceReport.cs"),
            // FR-AIV-01 to FR-AIV-10: the check's one service for the desktop page, the page itself, and the one composition.
            Path.Combine(src, "PCSteward.Application", "AiVersionCheckService.cs"),
            Path.Combine(src, "PCSteward.Desktop", "MainWindow.AiVersionCheck.cs"),
            Path.Combine(src, "PCSteward.Desktop", "App.xaml.cs"),
        ];
        foreach (string file in Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                           !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            bool names = Regex.IsMatch(File.ReadAllText(file), @"\b(AiVersionFinding|IAiVersionPageFetcher|IAiVersionModelClient|IAiVersionTransport|AiVersionLookupWorkflow)\b");
            Assert.AreEqual(allowed.Contains(file, StringComparer.Ordinal), names, file);
        }

        // ADR-038 rule 16: storing a finding never reaches a fetch, a model, an update job or a package mapping.
        foreach (string store in new[] { Path.Combine(src, "PCSteward.Application", "AiVersionLookupStore.cs"), Path.Combine(src, "PCSteward.Persistence.Sqlite", "SqliteAiVersionLookup.cs") })
        {
            string text = File.ReadAllText(store);
            foreach (string forbidden in ForbiddenInStore)
                Assert.IsFalse(text.Contains(forbidden, StringComparison.Ordinal), $"{store}: {forbidden}");
        }
    }

    [TestMethod]
    [Description("FR-AIV-06 (ADR-029): each lookup is reserved before the key is read, claimed before it is sent, and settled after; the transport never reads a key or touches the ledger.")]
    public void EachLookupIsReservedClaimedAndSettledInOrder()
    {
        string client = Source("PCSteward.Application", "AiVersionPaidRequests.cs");
        string[] order = ["ledger.ReserveAsync(", "credentials.ReadForDispatchAsync(", "ledger.ClaimDispatchAsync(", "transport.SendOnceAsync(", "ledger.SettleAsync("];
        int at = -1;
        foreach (string step in order)
        {
            int next = client.IndexOf(step, StringComparison.Ordinal);
            Assert.IsGreaterThan(at, next, step);
            at = next;
        }
        Assert.AreEqual(1, Regex.Count(client, Regex.Escape("transport.SendOnceAsync(")), "one send, no retry");

        string transport = Source("PCSteward.AdvisoryAi.Windows", "AnthropicVersionLookupClient.cs");
        foreach (string forbidden in new[] { "IAdvisoryAiCredentialStore", "ReadForDispatchAsync", "IAdvisoryAiLedger", "ReserveAsync", "SettleAsync" })
            Assert.IsFalse(transport.Contains(forbidden, StringComparison.Ordinal), forbidden);
    }

    [TestMethod]
    [Description("FR-AIV-08 (ADR-038): the desktop composes the page fetcher, the Claude transport and the ledgered client only when this build has a reviewed Anthropic model, and the page never reaches an update job, a mapping or the network itself.")]
    public void TheDesktopFetchesAndSendsOnlyWhenABuildHasAReviewedModelForTheCheck()
    {
        string app = Source("PCSteward.Desktop", "App.xaml.cs");
        int start = app.IndexOf("private static AiVersionCheckService CreateAiVersionCheck(", StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, start);
        int end = app.IndexOf("\n    }", start, StringComparison.Ordinal);
        string composition = app[start..end];
        int gate = composition.IndexOf("if (reviewed.Any(model => model.Provider == anthropic.Id))", StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, gate, "the run's pieces sit behind the reviewed-model gate");
        foreach (string piece in new[] { "new VersionPageFetcher(", "new AnthropicVersionLookupClient(", "new AiVersionLedgeredModelClient(", "new AiVersionLookupWorkflow(" })
        {
            Assert.AreEqual(1, Regex.Count(app, Regex.Escape(piece)), piece);
            Assert.IsGreaterThan(gate, composition.IndexOf(piece, StringComparison.Ordinal), piece);
        }
        StringAssert.Contains(composition, "AdvisoryAiBuildPolicy.PaidRequests");
        StringAssert.Contains(composition, "AdvisoryAiModelProfiles.Reviewed");

        string page = Source("PCSteward.Desktop", "MainWindow.AiVersionCheck.cs");
        foreach (string forbidden in new[] { "HttpClient", "VersionPageFetcher", "AnthropicVersionLookupClient", "ReadForDispatchAsync", "UpdateJob", "ManualMapping", "ApprovedUpdateJob", "Process." })
            Assert.IsFalse(page.Contains(forbidden, StringComparison.Ordinal), forbidden);
        // A run sends only inside the exclusive data-operation lease, after the owner approved the preview.
        StringAssert.Contains(page, "DataOperationLease.RunAsync(token => check.RunAsync(preview, Asking, stop.Token, token)");
        StringAssert.Contains(page, "DataOperationLease.RunAsync(token => check.RunComparisonAsync(comparison, Asking, stop.Token, token)");

        // FR-AIV-09: the WinGet comparison saves scores only; it never saves a finding, so it can't reach the results or the CE notes.
        string service = Source("PCSteward.Application", "AiVersionCheckService.cs");
        int comparison = service.IndexOf("RunComparisonAsync(AiVersionComparisonRun comparison, Action", StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, comparison);
        string body = service[comparison..service.IndexOf("\n    }", comparison, StringComparison.Ordinal)];
        StringAssert.Contains(body, "SaveShadowResultsAsync(");
        Assert.IsFalse(body.Contains("SaveFindingsAsync(", StringComparison.Ordinal));
    }

    private static readonly string[] ForbiddenInStore =
        ["IAiVersionPageFetcher", "IAiVersionModelClient", "HttpClient", "ApprovedUpdateJob", "UpdateJob", "ManualMapping", "update_jobs", "manual_mappings", "approved_update_jobs"];
}

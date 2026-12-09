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
            Path.Combine(src, "PCSteward.Domain", "AiVersionCeRules.cs"),
            Path.Combine(src, "PCSteward.Application", "AiVersionLookupWorkflow.cs"),
            // FR-AIV-03 and FR-AIV-08: where findings are kept, and the read-back checks. Neither names a fetcher, a model or a job.
            Path.Combine(src, "PCSteward.Application", "AiVersionLookupStore.cs"),
            Path.Combine(src, "PCSteward.Persistence.Sqlite", "SqliteAiVersionLookup.cs"),
            Path.Combine(src, "PCSteward.AdvisoryAi.Windows", "VersionPageFetcher.cs"),
            Path.Combine(src, "PCSteward.AdvisoryAi.Windows", "AnthropicVersionLookupClient.cs"),
            // FR-AIV-10: the evidence report shows findings as notes under the apps to confirm; it acts on nothing.
            Path.Combine(src, "PCSteward.Application", "CyberEssentialsEvidenceReport.cs"),
        ];
        foreach (string file in Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                           !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            bool names = Regex.IsMatch(File.ReadAllText(file), @"\b(AiVersionFinding|IAiVersionPageFetcher|IAiVersionModelClient|AiVersionLookupWorkflow)\b");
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

    private static readonly string[] ForbiddenInStore =
        ["IAiVersionPageFetcher", "IAiVersionModelClient", "HttpClient", "ApprovedUpdateJob", "UpdateJob", "ManualMapping", "update_jobs", "manual_mappings", "approved_update_jobs"];
}

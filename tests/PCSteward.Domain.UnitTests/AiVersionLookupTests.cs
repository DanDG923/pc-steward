using System.Net;
using System.Text;
using System.Text.Json;
using PCSteward.Domain;

// Expected values are written inline beside each assertion for readability; the tests run once each.
#pragma warning disable CA1861

namespace PCSteward.Domain.UnitTests;

/// <summary>FR-AIV-01 to FR-AIV-09 (ADR-038): the rules of the AI-assisted version lookup, each decided in code.</summary>
[TestClass]
public sealed class AiVersionLookupTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 8, 21, 0, 0, TimeSpan.Zero);
    internal static AdvisoryAiModelProfile Claude => AiVersionLookupModels.ClaudeOpus56Candidate;

    internal static AdvisoryAiTariff ClaudeTariff { get; } = new(1, "claude-opus-5-6", "standard", new(4_000_000), new(400_000), new(20_000_000), Now);

    internal static AiVersionLookupRequest RequestFor(string page, string appName = "Example Editor", AiVersionPageKind kind = AiVersionPageKind.Html)
    {
        string visible = AiVersionPageText.VisibleText(page, kind);
        IReadOnlyList<string> excerpts = AiVersionPageText.Excerpts(visible, appName);
        AiVersionLookupInput input = AiVersionLookupInput.Create(appName, "Example Ltd", new Uri("https://www.example.com/download"), excerpts, null)
            ?? throw new AssertFailedException("No input was built.");
        Assert.AreEqual(AiVersionRequestProblem.None, AiVersionLookupRequest.TryBuildFitting("app-key", input, Claude, AiVersionLookupLimits.Defaults, new(2_000_000), out AiVersionLookupRequest? request));
        return request!;
    }

    internal static AiVersionPageEvidence Evidence { get; } = new(new(new Uri("https://www.example.com/download"), AiVersionSourceOrigin.AppUpdateInfoUrl),
        new Uri("https://www.example.com/download"), Now, 200, new string('a', 64));

    // ---- FR-AIV-02: source URLs ----

    [TestMethod]
    [DataRow("https://www.example.com/download", AiVersionUrlProblem.None)]
    [DataRow("https://example.co.uk/releases#latest", AiVersionUrlProblem.None)]
    [DataRow("http://www.example.com/download", AiVersionUrlProblem.NotHttps)]
    [DataRow("ftp://example.com/x", AiVersionUrlProblem.NotHttps)]
    [DataRow("file:///C:/Users/dan/page.html", AiVersionUrlProblem.NotAbsolute)]
    [DataRow("\\\\server\\share\\page.html", AiVersionUrlProblem.NotAbsolute)]
    [DataRow("https://user:pass@example.com/", AiVersionUrlProblem.HasUserInfo)]
    [DataRow("https://example.com:8443/", AiVersionUrlProblem.NotDefaultPort)]
    [DataRow("https://192.168.1.10/", AiVersionUrlProblem.IpLiteral)]
    [DataRow("https://[::1]/", AiVersionUrlProblem.IpLiteral)]
    [DataRow("https://2130706433/", AiVersionUrlProblem.IpLiteral)]
    [DataRow("https://localhost/", AiVersionUrlProblem.NotPublicName)]
    [DataRow("https://printer.local/", AiVersionUrlProblem.NotPublicName)]
    [DataRow("https://intranet/", AiVersionUrlProblem.NotPublicName)]
    [DataRow("https://router.home.arpa/", AiVersionUrlProblem.NotPublicName)]
    [DataRow("https://build.corp.internal/", AiVersionUrlProblem.NotPublicName)]
    [DataRow("www.example.com", AiVersionUrlProblem.NotAbsolute)]
    [DataRow("", AiVersionUrlProblem.Missing)]
    public void SourceUrlsMustBePublicHttpsOnTheDefaultPort(string url, AiVersionUrlProblem expected)
    {
        AiVersionUrlProblem problem = AiVersionSourcePolicy.Check(url, out Uri? admitted);
        Assert.AreEqual(expected, problem);
        if (expected == AiVersionUrlProblem.None) Assert.AreEqual(string.Empty, admitted!.Fragment);
    }

    [TestMethod]
    public void TheOwnersSavedUrlWinsThenTheAppsUpdateUrlThenItsInfoUrl()
    {
        AiVersionSource? chosen = AiVersionSourcePolicy.Choose([
            new("https://example.com/about", AiVersionSourceOrigin.AppInfoAboutUrl),
            new("http://example.com/updates", AiVersionSourceOrigin.AppUpdateInfoUrl),
            new("https://vendor.example.org/latest", AiVersionSourceOrigin.OwnerSaved),
        ]);
        Assert.AreEqual(AiVersionSourceOrigin.OwnerSaved, chosen!.Origin);

        chosen = AiVersionSourcePolicy.Choose([
            new("https://example.com/about", AiVersionSourceOrigin.AppInfoAboutUrl),
            new("http://example.com/updates", AiVersionSourceOrigin.AppUpdateInfoUrl),
        ]);
        Assert.AreEqual(AiVersionSourceOrigin.AppInfoAboutUrl, chosen!.Origin, "An update URL that fails the rules is skipped, not fetched.");
        Assert.IsNull(AiVersionSourcePolicy.Choose([new("http://example.com/", AiVersionSourceOrigin.OwnerSaved)]));
    }

    [TestMethod]
    [DataRow("https://example.com/a", "https://example.com/b", true)]
    [DataRow("https://www.example.com/a", "https://example.com/b", true)]
    [DataRow("https://example.com/a", "https://www.example.com/b", true)]
    [DataRow("https://example.com/a", "https://downloads.example.com/b", true)]
    [DataRow("https://www.example.com/a", "https://cdn.example.com/b", true)]
    [DataRow("https://downloads.example.com/a", "https://example.com/b", false)]
    [DataRow("https://tool.github.io/a", "https://github.io/b", false)]
    [DataRow("https://example.com/a", "https://example.com.evil.net/b", false)]
    [DataRow("https://example.com/a", "https://notexample.com/b", false)]
    [DataRow("https://example.com/a", "http://example.com/b", false)]
    [DataRow("https://example.com/a", "https://localhost/b", false)]
    [DataRow("https://example.com/a", "https://10.0.0.1/b", false)]
    public void RedirectsStayOnTheSameSiteOrMoveDownToASubdomain(string from, string to, bool allowed) =>
        Assert.AreEqual(allowed, AiVersionSourcePolicy.IsAllowedRedirect(new Uri(from), new Uri(to)));

    [TestMethod]
    [DataRow("93.184.216.34", true)]
    [DataRow("2606:2800:220:1:248:1893:25c8:1946", true)]
    [DataRow("127.0.0.1", false)]
    [DataRow("10.1.2.3", false)]
    [DataRow("172.20.0.1", false)]
    [DataRow("192.168.0.1", false)]
    [DataRow("169.254.169.254", false)]
    [DataRow("100.64.0.1", false)]
    [DataRow("0.0.0.0", false)]
    [DataRow("224.0.0.1", false)]
    [DataRow("255.255.255.255", false)]
    [DataRow("192.0.2.1", false)]
    [DataRow("198.18.0.1", false)]
    [DataRow("::1", false)]
    [DataRow("fe80::1", false)]
    [DataRow("fd00::1", false)]
    [DataRow("::ffff:192.168.0.1", false)]
    [DataRow("::ffff:93.184.216.34", true)]
    [DataRow("2001:db8::1", false)]
    [DataRow("2002:c0a8:0001::1", false)]
    [DataRow("ff02::1", false)]
    public void OnlyPublicAddressesMayBeConnectedTo(string address, bool isPublic) =>
        Assert.AreEqual(isPublic, AiVersionSourcePolicy.IsPublicAddress(IPAddress.Parse(address)));

    // ---- FR-AIV-04/05: page text ----

    [TestMethod]
    public void HiddenContentNeverReachesTheExcerpts()
    {
        const string page = """
            <html><head><title>Example Editor downloads</title><meta name="description" content="Version 8.8.8"><style>.v:after{content:"9.9.9"}</style></head>
            <body>
            <!-- latest 7.7.7 -->
            <script>var latest = "6.6.6";</script>
            <noscript>Version 5.5.5</noscript>
            <div hidden>Version 4.4.4</div>
            <div aria-hidden="true">Version 3.3.3</div>
            <p style="display: none">Version 2.2.2</p>
            <span style="visibility:hidden">Version 2.3.4</span>
            <span style="font-size:0px">Version 2.4.5</span>
            <span style="opacity:0">Version 2.5.6</span>
            <template><p>Version 2.6.7</p></template>
            <div hidden><div>nested <b>Version 2.7.8</b></div> still hidden 2.8.9</div>
            <h1>Example Editor 1.4.2 is the latest release</h1>
            </body></html>
            """;
        string visible = AiVersionPageText.VisibleText(page, AiVersionPageKind.Html);
        StringAssert.Contains(visible, "Example Editor 1.4.2 is the latest release");
        StringAssert.Contains(visible, "Example Editor downloads");
        foreach (string hidden in new[] { "8.8.8", "9.9.9", "7.7.7", "6.6.6", "5.5.5", "4.4.4", "3.3.3", "2.2.2", "2.3.4", "2.4.5", "2.5.6", "2.6.7", "2.7.8", "2.8.9" })
            Assert.IsFalse(visible.Contains(hidden, StringComparison.Ordinal), $"{hidden} is hidden and must not be visible text.");
        IReadOnlyList<string> excerpts = AiVersionPageText.Excerpts(visible, "Example Editor");
        Assert.HasCount(1, excerpts);
    }

    [TestMethod]
    public void EntitiesAreDecodedAndBlocksBecomeLines()
    {
        string visible = AiVersionPageText.VisibleText("<ul><li>Version&nbsp;3.1.0 &ndash; stable</li><li>Version 3.0.9</li></ul>", AiVersionPageKind.Html);
        CollectionAssert.AreEqual(new[] { "Version 3.1.0 – stable", "Version 3.0.9" }, visible.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [TestMethod]
    public void XmlFeedsKeepTheirEntryText()
    {
        const string feed = "<?xml version=\"1.0\"?><feed><entry><title>Release 2.3.1</title><updated>2026-11-30</updated></entry><entry><title><![CDATA[Release 2.3.0]]></title></entry></feed>";
        string visible = AiVersionPageText.VisibleText(feed, AiVersionPageKind.Xml);
        StringAssert.Contains(visible, "Release 2.3.1");
        StringAssert.Contains(visible, "Release 2.3.0");
    }

    [TestMethod]
    public void APageWithNoVersionLikeNumberIsNotSent()
    {
        string visible = AiVersionPageText.VisibleText("<p>Download the latest Example Editor today.</p>", AiVersionPageKind.Html);
        Assert.IsFalse(AiVersionPageText.HasVersionLikeNumber(visible));
        Assert.IsEmpty(AiVersionPageText.Excerpts(visible, "Example Editor"));
    }

    [TestMethod]
    public void ExcerptsAreBoundedAndPreferLinesNamingTheAppOrALatestRelease()
    {
        StringBuilder page = new();
        for (int i = 0; i < 200; i++) page.Append(CultureInvariant($"<p>Changelog entry {i}.0.{i}: fixed things</p>"));
        page.Append("<p>Example Editor 9.1.0 is the latest version</p>");
        string visible = AiVersionPageText.VisibleText(page.ToString(), AiVersionPageKind.Html);
        IReadOnlyList<string> excerpts = AiVersionPageText.Excerpts(visible, "Example Editor");
        Assert.IsLessThanOrEqualTo(AiVersionPageText.MaximumExcerpts, excerpts.Count);
        Assert.IsLessThanOrEqualTo(AiVersionPageText.MaximumExcerptTotalScalars, excerpts.Sum(excerpt => excerpt.Length));
        Assert.IsTrue(excerpts.All(excerpt => excerpt.Length <= AiVersionPageText.MaximumExcerptScalars));
        CollectionAssert.Contains(excerpts.ToList(), "Example Editor 9.1.0 is the latest version");
    }

    [TestMethod]
    public void ALongLineIsCutIntoWindowsAroundItsVersions()
    {
        string line = string.Join(' ', Enumerable.Repeat("lorem", 200)) + " Example Editor 4.2.1 " + string.Join(' ', Enumerable.Repeat("ipsum", 200));
        IReadOnlyList<string> excerpts = AiVersionPageText.Excerpts(AiVersionPageText.VisibleText(line, AiVersionPageKind.PlainText), "Example Editor");
        Assert.HasCount(1, excerpts);
        StringAssert.Contains(excerpts[0], "Example Editor 4.2.1");
        Assert.IsLessThanOrEqualTo(AiVersionPageText.MaximumExcerptScalars, excerpts[0].Length);
    }

    [TestMethod]
    public void ExcerptsAreRedactedLikeAnyOtherTextThatLeavesThePc()
    {
        DiagnosticRedactionContext context = new(["dandesk"]);
        string visible = AiVersionPageText.VisibleText("<p>Version 2.0.1 for dandesk, mail support@example.com or see https://example.com/x</p>", AiVersionPageKind.Html);
        string excerpt = AiVersionPageText.Excerpts(visible, "Example", context).Single();
        Assert.IsFalse(excerpt.Contains("dandesk", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(excerpt.Contains("support@example.com", StringComparison.Ordinal));
        Assert.IsFalse(excerpt.Contains("https://", StringComparison.Ordinal));
        StringAssert.Contains(excerpt, "2.0.1");
    }

    // ---- FR-AIV-04/06: the request ----

    [TestMethod]
    public void TheRequestCarriesOnlyTheNamePublisherHostAndExcerpts()
    {
        DiagnosticRedactionContext context = new(["DANS-PC", "dan", "WORKGROUP"]);
        AiVersionLookupInput input = AiVersionLookupInput.Create("Example Editor (dan)", "Example Ltd", new Uri("https://Downloads.Example.com/path?q=1"),
            ["Example Editor 1.4.2 is the latest release"], context)!;
        AiVersionRequestProblem problem = AiVersionLookupRequest.TryBuild("key", input, Claude, AiVersionLookupLimits.Defaults, new(2_000_000), out AiVersionLookupRequest? request);
        Assert.AreEqual(AiVersionRequestProblem.None, problem);

        using JsonDocument body = JsonDocument.Parse(request!.BodyText);
        JsonElement root = body.RootElement;
        CollectionAssert.AreEquivalent(new[] { "model", "max_tokens", "system", "messages", "output_config" }, root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.AreEqual("claude-opus-5-6", root.GetProperty("model").GetString());
        Assert.AreEqual(2048, root.GetProperty("max_tokens").GetInt32());
        Assert.AreEqual(AiVersionLookupInstructions.Text, root.GetProperty("system").GetString());
        Assert.AreEqual("high", root.GetProperty("output_config").GetProperty("effort").GetString());
        JsonElement message = root.GetProperty("messages").EnumerateArray().Single();
        Assert.AreEqual("user", message.GetProperty("role").GetString());

        using JsonDocument input2 = JsonDocument.Parse(message.GetProperty("content").GetString()!);
        Assert.AreEqual("""{"task":"latest_stable_version","app":{"name":"Example Editor ([redacted])","publisher":"Example Ltd"},"page":{"host":"downloads.example.com","excerpts":["Example Editor 1.4.2 is the latest release"]}}""",
            message.GetProperty("content").GetString());
        string all = request.BodyText;
        foreach (string forbidden in new[] { "DANS-PC", "WORKGROUP", "path?q", "C:\\", "Users", "installed" })
            Assert.IsFalse(all.Contains(forbidden, StringComparison.Ordinal), $"{forbidden} must never be sent.");
        foreach (string absent in new[] { "\"tools\"", "\"tool_choice\"", "\"metadata\"", "\"stream\"", "cache_control", "\"thinking\"" })
            Assert.IsFalse(all.Contains(absent, StringComparison.Ordinal), $"{absent} is never written.");
    }

    [TestMethod]
    public void TheRequestIsShrunkToFitTheInputLimitAndRefusedWhenNothingFits()
    {
        string[] many = [.. Enumerable.Range(0, 40).Select(i => CultureInvariant($"Release {i}.0.0 ") + new string('x', 250))];
        AiVersionLookupInput input = AiVersionLookupInput.Create("Example", null, new Uri("https://example.com"), many, null)!;
        AiVersionLookupLimits tight = new(8_192 + 1_200 + 1_000, 1024);
        Assert.AreEqual(AiVersionRequestProblem.None, AiVersionLookupRequest.TryBuildFitting("key", input, Claude, tight, new(2_000_000), out AiVersionLookupRequest? request));
        Assert.IsLessThan(40, request!.Excerpts.Count);
        Assert.IsLessThanOrEqualTo(tight.MaximumInputTokens, request.InputTokenUpperBound);
        Assert.AreEqual(AiVersionRequestProblem.LimitsNotUsable, AiVersionLookupRequest.TryBuild("key", input, Claude, new(9_000, 1024), new(2_000_000), out _));
    }

    [TestMethod]
    public void AModelThatIsNotCoherentIsRefused() =>
        Assert.AreEqual(AiVersionRequestProblem.NoReviewedModel,
            AiVersionLookupRequest.TryBuild("key", AiVersionLookupInput.Create("App", null, new Uri("https://example.com"), ["1.0.0"], null)!, Claude with { ModelId = "" },
                AiVersionLookupLimits.Defaults, new(2_000_000), out _));

    // ---- FR-AIV-06: reading the answer strictly ----

    [TestMethod]
    [DataRow("""{"result":"found","version":"1.4.2","quote":"Example Editor 1.4.2 is the latest release"}""", AiVersionAnswerKind.Found, AiVersionAnswerProblem.None)]
    [DataRow("```json\n{\"result\":\"found\",\"version\":\"v1.4.2\",\"quote\":\"1.4.2\"}\n```", AiVersionAnswerKind.Found, AiVersionAnswerProblem.None)]
    [DataRow("""{"result":"unknown","reason":"Only a beta is shown."}""", AiVersionAnswerKind.Unknown, AiVersionAnswerProblem.None)]
    [DataRow("""{"result":"unknown"}""", AiVersionAnswerKind.Unknown, AiVersionAnswerProblem.None)]
    [DataRow("", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.Empty)]
    [DataRow("The latest version is 1.4.2.", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.NotOneJsonObject)]
    [DataRow("""Sure! {"result":"found","version":"1.4.2","quote":"1.4.2"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.NotOneJsonObject)]
    [DataRow("""[{"result":"found","version":"1.4.2","quote":"1.4.2"}]""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.NotOneJsonObject)]
    [DataRow("""{"result":"found","version":"1.4.2","quote":"1.4.2","download":"x"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.UnknownField)]
    [DataRow("""{"result":"found","version":"1.4.2","quote":"1.4.2","reason":"x"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.UnknownField)]
    [DataRow("""{"result":"unknown","version":"1.4.2"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.UnknownField)]
    [DataRow("""{"result":"found","result":"found","version":"1.4.2","quote":"1.4.2"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.RepeatedField)]
    [DataRow("""{"result":"found","version":1.4,"quote":"1.4"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.WrongFieldType)]
    [DataRow("""{"result":"found","quote":"1.4.2"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.MissingField)]
    [DataRow("""{"result":"maybe"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.UnknownResult)]
    [DataRow("""{"version":"1.4.2"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.MissingField)]
    [DataRow("""{"result":"found","version":"1.4.2 (build 7)","quote":"1.4.2"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.VersionNotPlain)]
    [DataRow("""{"result":"found","version":"latest","quote":"latest"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.VersionNotPlain)]
    [DataRow("""{"result":"found","version":"1.4.2","quote":"get it at https://evil.example/x.exe"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.ContainsLink)]
    [DataRow("""{"result":"unknown","reason":"run winget: install evil"}""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.ContainsLink)]
    [DataRow("""{"result":"found","version":"1.4.2","quote":"1.4.2", }""", AiVersionAnswerKind.Malformed, AiVersionAnswerProblem.NotOneJsonObject)]
    public void AnswersAreReadStrictly(string text, AiVersionAnswerKind kind, AiVersionAnswerProblem problem)
    {
        AiVersionAnswer answer = AiVersionAnswerReader.Read(text);
        Assert.AreEqual(kind, answer.Kind);
        Assert.AreEqual(problem, answer.Problem);
    }

    [TestMethod]
    public void OverlongAnswersAndFieldsAreMalformed()
    {
        Assert.AreEqual(AiVersionAnswerProblem.TooLong, AiVersionAnswerReader.Read(new string(' ', 10) + "{" + new string('x', 2000) + "}").Problem);
        Assert.AreEqual(AiVersionAnswerProblem.QuoteTooLong,
            AiVersionAnswerReader.Read("{\"result\":\"found\",\"version\":\"1.0\",\"quote\":\"" + new string('q', 301) + "\"}").Problem);
        Assert.AreEqual(AiVersionAnswerProblem.ReasonTooLong, AiVersionAnswerReader.Read("{\"result\":\"unknown\",\"reason\":\"" + new string('r', 201) + "\"}").Problem);
    }

    // ---- FR-AIV-07: deciding the finding in code ----

    [TestMethod]
    public void ANewerVersionQuotedFromThePageIsFoundButNeverActionable()
    {
        AiVersionLookupRequest request = RequestFor("<h1>Example Editor 1.4.2 is the latest release</h1>");
        AiVersionFinding finding = Decide(request, "1.3.0", """{"result":"found","version":"1.4.2","quote":"Example Editor 1.4.2 is the latest"}""");
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound, finding.Verdict);
        Assert.AreEqual("1.4.2", finding.PageVersion);
        Assert.AreEqual("https://www.example.com/download", finding.RequestedUrl!.AbsoluteUri);
        Assert.AreEqual(Now, finding.FetchedAtUtc);
        Assert.AreEqual(new string('a', 64), finding.PageSha256);
        Assert.AreEqual("claude-opus-5-6", finding.ModelId);
        Assert.IsFalse(finding.IsActionable);
    }

    [TestMethod]
    [DataRow("1.4.2", AiVersionVerdict.MatchesVendorPage, AiVersionReason.None)]
    [DataRow("1.4.2.0", AiVersionVerdict.MatchesVendorPage, AiVersionReason.None)]
    [DataRow("1.5.0", AiVersionVerdict.Unknown, AiVersionReason.PageVersionOlderThanInstalled)]
    [DataRow("1.4.2 (64-bit)", AiVersionVerdict.Unknown, AiVersionReason.VersionNotComparable)]
    [DataRow("", AiVersionVerdict.Unknown, AiVersionReason.InstalledVersionMissing)]
    public void VersionsAreComparedInCode(string installed, AiVersionVerdict verdict, AiVersionReason reason)
    {
        AiVersionFinding finding = Decide(RequestFor("<p>Example Editor 1.4.2 is the latest release</p>"), installed,
            """{"result":"found","version":"1.4.2","quote":"Example Editor 1.4.2"}""");
        Assert.AreEqual(verdict, finding.Verdict);
        Assert.AreEqual(reason, finding.Reason);
    }

    [TestMethod]
    public void APrereleaseIsUnknown()
    {
        AiVersionFinding finding = Decide(RequestFor("<p>Example Editor 2.0.0-beta.1 preview</p><p>Example Editor 1.4.2</p>"), "1.4.2",
            """{"result":"found","version":"2.0.0-beta.1","quote":"Example Editor 2.0.0-beta.1"}""");
        Assert.AreEqual(AiVersionReason.PrereleaseOnly, finding.Reason);
    }

    [TestMethod]
    [DataRow("1.0-beta")]
    [DataRow("2.0-rc")]
    [DataRow("2.0")]
    public void APrereleaseIsUnknownWhateverIsInstalled(string installed)
    {
        AiVersionFinding finding = Decide(RequestFor("<p>Example Editor 2.0-beta is out for testing</p>"), installed,
            """{"result":"found","version":"2.0-beta","quote":"Example Editor 2.0-beta"}""");
        Assert.AreEqual(AiVersionVerdict.Unknown, finding.Verdict);
        Assert.AreEqual(AiVersionReason.PrereleaseOnly, finding.Reason);
    }

    [TestMethod]
    public void AQuoteThatIsNotOnThePageIsUnknown()
    {
        AiVersionLookupRequest request = RequestFor("<p>Example Editor 1.4.2 is the latest release</p>");
        Assert.AreEqual(AiVersionReason.QuoteNotOnPage, Decide(request, "1.3.0", """{"result":"found","version":"1.5.0","quote":"Example Editor 1.5.0 is the latest release"}""").Reason);
        Assert.AreEqual(AiVersionReason.AnswerMalformed, Decide(request, "1.3.0", """{"result":"found","version":"1.4.2","quote":"   "}""").Reason);
    }

    [TestMethod]
    public void TheVersionMustBeAWholeTokenOfTheQuote()
    {
        AiVersionLookupRequest request = RequestFor("<p>Example Editor 11.4.25 is the latest release</p>");
        Assert.AreEqual(AiVersionReason.VersionNotInQuote, Decide(request, "1.0", """{"result":"found","version":"1.4.2","quote":"Example Editor 11.4.25"}""").Reason);
        Assert.AreEqual(AiVersionReason.VersionNotInQuote, Decide(request, "1.0", """{"result":"found","version":"11.4","quote":"Example Editor 11.4.25"}""").Reason);
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound, Decide(request, "1.0", """{"result":"found","version":"11.4.25","quote":"Editor 11.4.25"}""").Verdict);
        Assert.IsTrue(AiVersionFindingRules.ContainsVersionToken("Download v3.2.1 now", "3.2.1"));
        Assert.IsFalse(AiVersionFindingRules.ContainsVersionToken("Download 3.2.1-rc.1 now", "3.2.1"));
    }

    [TestMethod]
    public void QuotesAreComparedAfterWhitespaceIsNormalised() =>
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound,
            Decide(RequestFor("<p>Example   Editor\t1.4.2 is the latest</p>"), "1.0", "{\"result\":\"found\",\"version\":\"1.4.2\",\"quote\":\"Example Editor\\n 1.4.2\"}").Verdict);

    [TestMethod]
    public void AnUnknownOrMalformedAnswerIsUnknown()
    {
        AiVersionLookupRequest request = RequestFor("<p>Example Editor 1.4.2</p>");
        Assert.AreEqual(AiVersionReason.ModelSaidUnknown, Decide(request, "1.0", """{"result":"unknown","reason":"not sure"}""").Reason);
        Assert.AreEqual(AiVersionReason.AnswerMalformed, Decide(request, "1.0", "1.4.2").Reason);
    }

    // ---- FR-AIV-08: model choice and cost per run ----

    [TestMethod]
    public void OnlyReviewedModelsWithASavedKeyAreOfferedAndClaudeOpusIsTheDefault()
    {
        AdvisoryAiModelProfile gpt = AdvisoryAiFirstLiveTestBuild.Candidate;
        AdvisoryAiModelProfile sonnet = Claude with { ModelId = "claude-sonnet-5-5" };
        IReadOnlyList<AdvisoryAiModelProfile> both = AiVersionLookupModels.Available([gpt, sonnet, Claude], [AdvisoryAiProviderId.OpenAI, AdvisoryAiProviderId.Anthropic]);
        CollectionAssert.AreEqual(new[] { "claude-opus-5-6", "claude-sonnet-5-5", "gpt-6.1-sol" }, both.Select(model => model.ModelId).ToArray());
        Assert.AreEqual("claude-opus-5-6", AiVersionLookupModels.Choose(both, null)!.ModelId);
        Assert.AreEqual("gpt-6.1-sol", AiVersionLookupModels.Choose(both, "gpt-6.1-sol")!.ModelId);
        Assert.AreEqual("claude-opus-5-6", AiVersionLookupModels.Choose(both, "a-model-no-longer-reviewed")!.ModelId);

        IReadOnlyList<AdvisoryAiModelProfile> openAiOnly = AiVersionLookupModels.Available([gpt, Claude], [AdvisoryAiProviderId.OpenAI]);
        Assert.AreEqual("gpt-6.1-sol", AiVersionLookupModels.Choose(openAiOnly, null)!.ModelId);
        Assert.IsNull(AiVersionLookupModels.Choose(AiVersionLookupModels.Available([gpt, Claude], []), null));
        Assert.IsEmpty(AiVersionLookupModels.Available([], [AdvisoryAiProviderId.Anthropic]));
    }

    [TestMethod]
    public void TheClaudeCandidateIsCoherentAndReviewedOnlyInTheClaudeTestBuild()
    {
        Assert.IsTrue(Claude.IsCoherent);
        Assert.AreEqual(AdvisoryAiProviderId.Anthropic, Claude.Provider);
#if PCSTEWARD_AI_FIRST_LIVE_TEST_CLAUDE
        // ADR-038 "First use": the Claude test build reviews it, for the first live test only.
        CollectionAssert.AreEqual(new[] { Claude }, AdvisoryAiModelProfiles.Reviewed.ToArray());
        Assert.AreEqual(AdvisoryAiPaidRequestMode.FirstLiveTest, AdvisoryAiBuildPolicy.PaidRequests);
#else
        CollectionAssert.DoesNotContain(AdvisoryAiModelProfiles.Reviewed.ToList(), Claude, "Offered only in the Claude test build until the owner ends first-live-test mode.");
#endif
    }

    [TestMethod]
    public void ARunStopsAtItsCapAndListsWhatWasLeftOut()
    {
        AiVersionLookupRequest one = RequestFor("<p>Example Editor 1.4.2</p>");
        MicroUsd worst = AdvisoryAiCost.Reservation(one.InputTokenUpperBound, one.Limits.MaximumOutputTokens, ClaudeTariff);
        Assert.IsLessThan(100_000, worst.Value, "One Claude Opus 5.6 lookup's worst case stays under 10 cents.");

        AiVersionRunPlan plan = AiVersionRunPlan.Create(Enumerable.Repeat(one, 5), ClaudeTariff, AiVersionRunSettings.Defaults with { RunCap = new(worst.Value * 3) });
        // The cap is a running one: every app is planned, the run's worst case is the cap, and RunAsync stops once a request could pass it.
        Assert.HasCount(5, plan.Included);
        Assert.AreEqual(worst.Value * 3, plan.WorstCase.Value);
        Assert.IsTrue(plan.StaysUnderCap(new(worst.Value * 2), worst));
        Assert.IsFalse(plan.StaysUnderCap(new(worst.Value * 2 + 1), worst));

        AiVersionRunPlan capped = AiVersionRunPlan.Create(Enumerable.Repeat(one, 5), ClaudeTariff, AiVersionRunSettings.Defaults with { MaximumApps = 2 });
        Assert.HasCount(2, capped.Included);
        Assert.HasCount(3, capped.LeftOutOverCap);
        Assert.HasCount(0, AiVersionRunPlan.Create(Enumerable.Repeat(one, 2), ClaudeTariff, AiVersionRunSettings.Defaults with { RunCap = MicroUsd.Zero }).Included);
    }

    // ---- FR-AIV-01: eligibility ----

    [TestMethod]
    public void OnlyAppsNoTrustedSourceKnowsAreEligible()
    {
        Assert.IsTrue(AiVersionLookupEligibility.IsEligible(new("k", UpdateIntelligenceStatus.Unmanaged, null, "No update source")));
        Assert.IsFalse(AiVersionLookupEligibility.IsEligible(new("k", UpdateIntelligenceStatus.ReviewRequired, null, "Check the match")));
        Assert.IsFalse(AiVersionLookupEligibility.IsEligible(new("k", UpdateIntelligenceStatus.Current, null, "Up to date")));
        SourceCandidateObservation observation = new("winget", "Example.Editor", "1.4.2", null, "User", "x64", null, SourceSnapshotState.Live, Now, default, []);
        Assert.IsFalse(AiVersionLookupEligibility.IsEligible(new("k", UpdateIntelligenceStatus.Unmanaged, null, "x", SourceCandidates: [observation])));
    }

    // ---- FR-AIV-09: shadow accuracy ----

    [TestMethod]
    public void TheShadowCheckScoresAgainstWinGet()
    {
        Assert.AreEqual(AiVersionShadowOutcome.Agrees, AiVersionShadowScore.Score("1.4.2", "1.4.2.0"));
        Assert.AreEqual(AiVersionShadowOutcome.Disagrees, AiVersionShadowScore.Score("1.4.1", "1.4.2"));
        Assert.AreEqual(AiVersionShadowOutcome.Unknown, AiVersionShadowScore.Score(null, "1.4.2"));
        AiVersionShadowScore score = AiVersionShadowScore.Of([AiVersionShadowOutcome.Agrees, AiVersionShadowOutcome.Agrees, AiVersionShadowOutcome.Agrees, AiVersionShadowOutcome.Disagrees, AiVersionShadowOutcome.Unknown]);
        Assert.AreEqual(5, score.Total);
        Assert.AreEqual(75, score.AgreementPercent);
        Assert.IsNull(AiVersionShadowScore.Of([AiVersionShadowOutcome.Unknown]).AgreementPercent);
        // The shared accuracy harness gives the same figure, so the Cyber Essentials page reports accuracy one way.
        Assert.AreEqual(AccuracyScore.Of([AccuracyOutcome.Agrees, AccuracyOutcome.Agrees, AccuracyOutcome.Agrees, AccuracyOutcome.Disagrees, AccuracyOutcome.Unknown]), score.ToAccuracyScore());
        Assert.AreEqual(AccuracyOutcome.Agrees, AccuracyScoring.CompareVersions("1.4.2", "1.4.2.0"));
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void OnlyAppsWhoseLatestVersionCameFromWinGetAreInTheComparisonSample()
    {
        static UpdateIntelligenceItem Item(UpdateIntelligenceStatus status, string source, string? version) =>
            new("app", status, new(source, "Example.App", version, MappingConfidence.High, MappingOrigin.Automatic, "Test", false, [], VersionComparison.Compare(new("1.0", "1.0"))), "Test");

        Assert.AreEqual("1.4.2", AiVersionShadowSample.WingetVersion(Item(UpdateIntelligenceStatus.Current, "winget", " 1.4.2 ")));
        Assert.AreEqual("1.4.2", AiVersionShadowSample.WingetVersion(Item(UpdateIntelligenceStatus.VerifiedUpdate, "winget", "1.4.2")));
        Assert.IsNull(AiVersionShadowSample.WingetVersion(Item(UpdateIntelligenceStatus.Unmanaged, "winget", "1.4.2")), "A mapping PC Steward didn't trust is no reference.");
        Assert.IsNull(AiVersionShadowSample.WingetVersion(Item(UpdateIntelligenceStatus.Current, "chocolatey", "1.4.2")));
        Assert.IsNull(AiVersionShadowSample.WingetVersion(Item(UpdateIntelligenceStatus.Current, "winget", " ")));
        Assert.IsNull(AiVersionShadowSample.WingetVersion(Item(UpdateIntelligenceStatus.Current, "winget", new string('1', 129))));
        Assert.IsNull(AiVersionShadowSample.WingetVersion(new("app", UpdateIntelligenceStatus.Unmanaged, null, "No update source")));
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void AComparisonScoresWhatWasAskedAndLeavesOutWhatWasNot()
    {
        AiVersionFinding unknown = AiVersionFinding.UnknownFor("app", AiVersionReason.ModelSaidUnknown, "1.0", Now);
        AiVersionFinding found = unknown with { Verdict = AiVersionVerdict.NewerVersionFound, Reason = AiVersionReason.None, PageVersion = "1.4.2", ModelId = Claude.ModelId, ModelOutputTokens = 700 };

        AiVersionShadowResult agrees = AiVersionShadowResult.Score(found, "1.4.2.0")!;
        Assert.AreEqual(AiVersionShadowOutcome.Agrees, agrees.Outcome);
        Assert.AreEqual(700, agrees.OutputTokens);
        Assert.AreEqual(AiVersionShadowOutcome.Disagrees, AiVersionShadowResult.Score(found, "1.5")!.Outcome);
        Assert.AreEqual(AiVersionShadowOutcome.Unknown, AiVersionShadowResult.Score(unknown, "1.4.2")!.Outcome);
        Assert.AreEqual(AiVersionShadowOutcome.Unknown, AiVersionShadowResult.Score(found with { Verdict = AiVersionVerdict.Unknown, Reason = AiVersionReason.PageVersionOlderThanInstalled }, "1.4.2")!.Outcome,
            "A version the check rejected never counts as agreeing.");
        Assert.IsNull(AiVersionShadowResult.Score(unknown with { Reason = AiVersionReason.ModelNotAsked }, "1.4.2"), "A request that wasn't sent measured nothing.");
        Assert.IsNull(AiVersionShadowResult.Score(unknown with { Reason = AiVersionReason.OverRunCap }, "1.4.2"), "Nor did an app over the cap.");

        AiVersionShadowScore score = AiVersionShadowResult.ScoreOf([agrees with { Outcome = AiVersionShadowOutcome.Disagrees, CheckedAtUtc = Now.AddDays(-1) }, agrees]);
        Assert.AreEqual(new AiVersionShadowScore(1, 0, 0), score, "Only each app's newest result counts.");
    }

    internal static AiVersionFinding Decide(AiVersionLookupRequest request, string? installed, string answer) =>
        AiVersionFindingRules.Decide(request, installed, Evidence, AiVersionAnswerReader.Read(answer), Now);

    private static string CultureInvariant(FormattableString text) => FormattableString.Invariant(text);
}

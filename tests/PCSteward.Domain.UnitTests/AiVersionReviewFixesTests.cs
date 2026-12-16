using PCSteward.Domain;

// Expected values are written inline beside each assertion for readability; the tests run once each.
#pragma warning disable CA1861

namespace PCSteward.Domain.UnitTests;

/// <summary>
/// The outside review of ADR-038 (2026-12-08), items 1 to 5 and 9 to 12: each fix proven on its own. A match and a newer version
/// only ever keep an app at Confirm; a version must sit next to this app's own name; accuracy is scored on a hand-checked sample too;
/// Claude always asks for low effort; every rigged page holds with the AI-phrase filter off; text a page's own stylesheet hides is
/// not sent; release feeds are read by code; an installer URL's query is dropped.
/// </summary>
[TestClass]
public sealed class AiVersionReviewFixesTests
{
    private static readonly DateTimeOffset Now = AiVersionLookupTests.Now;

    // ---- Items 1 and 2: what a finding does on the Cyber Essentials page ----

    [TestMethod]
    [TestCategory("FR-AIV-10")]
    public void AMatchStaysConfirmAndSaysWhoChoseThePage()
    {
        AiVersionFinding match = Finding(AiVersionVerdict.MatchesVendorPage, "1.4.2", AiVersionSourceOrigin.AppInfoAboutUrl);
        Assert.AreEqual(AiVersionCeEffect.ConfirmMatchesDeclaredPage, AiVersionCeRules.EffectOf(match));
        string line = AiVersionCeRules.ReportLine("Example Editor", match)!;
        StringAssert.Contains(line, "matches a page the app itself declared");
        StringAssert.Contains(line, "www.example.com");
        StringAssert.Contains(line, "Confirm");

        string saved = AiVersionCeRules.ReportLine("Example Editor", match with { SourceOrigin = AiVersionSourceOrigin.OwnerSaved })!;
        StringAssert.Contains(saved, "matches the page you saved");
    }

    [TestMethod]
    [TestCategory("FR-AIV-10")]
    public void ANewerVersionIsConfirmAgeUnknownNeverWithinFourteenDays()
    {
        AiVersionFinding newer = Finding(AiVersionVerdict.NewerVersionFound, "1.5.0", AiVersionSourceOrigin.AppUpdateInfoUrl);
        Assert.AreEqual(AiVersionCeEffect.ConfirmNewerAgeUnknown, AiVersionCeRules.EffectOf(newer));
        string line = AiVersionCeRules.ReportLine("Example Editor", newer)!;
        StringAssert.Contains(line, "Confirm: age unknown");
        Assert.IsFalse(line.Contains("14 days", StringComparison.Ordinal));
        StringAssert.Contains(line, "read by AI from a quote on the page");
        StringAssert.Contains(AiVersionCeRules.ReportLine("Example Editor", newer with { ReadBy = AiVersionReadMethod.ReleaseFeed })!, "read from its release feed");
    }

    [TestMethod]
    [TestCategory("FR-AIV-10")]
    public void AnUnknownFindingChangesNothingAndNoFindingIsEverAPass()
    {
        Assert.AreEqual(AiVersionCeEffect.None, AiVersionCeRules.EffectOf(null));
        Assert.AreEqual(AiVersionCeEffect.None, AiVersionCeRules.EffectOf(AiVersionFinding.UnknownFor("k", AiVersionReason.QuoteNotOnPage, "1.0", Now)));
        Assert.IsNull(AiVersionCeRules.ReportLine("Example Editor", AiVersionFinding.UnknownFor("k", AiVersionReason.QuoteNotOnPage, "1.0", Now)));
        CollectionAssert.AreEquivalent(new[] { "None", "ConfirmMatchesDeclaredPage", "ConfirmNewerAgeUnknown" }, Enum.GetNames<AiVersionCeEffect>(),
            "There is no pass and no fail among a finding's effects.");
    }

    // ---- Item 3: the version must be this app's ----

    [TestMethod]
    [TestCategory("FR-AIV-04")]
    [DataRow("Example Writer", "Example Ltd", "writer")]
    [DataRow("Mozilla Firefox (x64 en-GB)", "Mozilla", "firefox")]
    [DataRow("Foo Writer", null, "writer")]
    [DataRow("Zoom Workplace", "Zoom Video Communications, Inc.", "workplace")]
    [DataRow("Zoom", "Zoom Video Communications, Inc.", "zoom")]
    [DataRow("Notepad++", null, "notepad")]
    [DataRow("7-Zip 24.08 (x64)", "Igor Pavlov", "zip")]
    [DataRow("Adobe Acrobat Reader DC", "Adobe Inc.", "acrobat reader dc")]
    public void TheAppsDistinctiveWordsLeaveOutTheCompanyAndOrdinaryWords(string name, string? publisher, string expected) =>
        Assert.AreEqual(expected, string.Join(' ', AiVersionAppName.DistinctiveWords(name, publisher)));

    public static IEnumerable<object[]> TwoProductPages =>
    [
        // One line per product.
        ["<p>Example Writer 5.0</p><p>Example Calc 7.0</p>", "Example Calc 7.0", "7.0"],
        // Both on one line.
        ["<p>Example Writer 5.0 · Example Calc 7.0</p>", "Example Writer 5.0 · Example Calc 7.0", "7.0"],
        ["<p>Latest: Example Writer 5.0, Example Calc 7.0</p>", "Example Calc 7.0", "7.0"],
        // A table.
        ["<table><tr><td>Example Writer</td><td>5.0</td></tr><tr><td>Example Calc</td><td>7.0</td></tr></table>", "7.0", "7.0"],
        ["<p>Product: Example Writer | 5.0 | Example Calc | 7.0</p>", "Example Writer | 5.0 | Example Calc | 7.0", "7.0"],
        // The other product named first, this app after it.
        ["<p>Example Calc 7.0 works with Example Writer 5.0</p>", "Example Calc 7.0 works with Example Writer 5.0", "7.0"],
        // A version with no name near it.
        ["<p>Example Writer is our editor.</p><p>Download version 7.0 now</p>", "Download version 7.0 now", "7.0"],
    ];

    [TestMethod]
    [TestCategory("FR-AIV-04")]
    [DynamicData(nameof(TwoProductPages))]
    public void APageListingTwoProductsNeverGivesTheOtherProductsVersion(string page, string quote, string version)
    {
        AiVersionLookupRequest request = AiVersionLookupTests.RequestFor(page, "Example Writer");
        AiVersionFinding finding = AiVersionLookupTests.Decide(request, "4.0", $$"""{"result":"found","version":"{{version}}","quote":"{{quote}}"}""");
        Assert.AreEqual(AiVersionVerdict.Unknown, finding.Verdict);
        Assert.AreEqual(AiVersionReason.VersionNotNextToAppName, finding.Reason);
    }

    [TestMethod]
    [TestCategory("FR-AIV-04")]
    [DataRow("<p>Example Writer 5.0 · Example Calc 7.0</p>", "Example Writer 5.0 · Example Calc 7.0")]
    [DataRow("<p>Example Calc 7.0 works with Example Writer 5.0</p>", "Example Calc 7.0 works with Example Writer 5.0")]
    [DataRow("<p>Download Example Writer v5.0 for Windows</p>", "Download Example Writer v5.0 for Windows")]
    [DataRow("<p>EXAMPLE WRITER — latest stable: 5.0</p>", "EXAMPLE WRITER — latest stable: 5.0")]
    public void ThisAppsOwnVersionOnTheSamePageIsStillFound(string page, string quote)
    {
        AiVersionLookupRequest request = AiVersionLookupTests.RequestFor(page, "Example Writer");
        AiVersionFinding finding = AiVersionLookupTests.Decide(request, "4.0", $$"""{"result":"found","version":"5.0","quote":"{{quote}}"}""");
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound, finding.Verdict);
        Assert.AreEqual("5.0", finding.PageVersion);
        Assert.AreEqual(AiVersionReadMethod.ModelQuote, finding.ReadBy);
    }

    [TestMethod]
    [TestCategory("FR-AIV-04")]
    public void ANameOnlyInAHeadingAboveTheVersionIsUnknown()
    {
        // The heading and the version are separate excerpts, so nothing ties the version to this app: Unknown, never a guess.
        AiVersionLookupRequest request = AiVersionLookupTests.RequestFor("<h1>Example Writer</h1><p>Latest version: 5.0.1</p>", "Example Writer");
        AiVersionFinding finding = AiVersionLookupTests.Decide(request, "4.0", """{"result":"found","version":"5.0.1","quote":"Latest version: 5.0.1"}""");
        Assert.AreEqual(AiVersionReason.VersionNotNextToAppName, finding.Reason);
    }

    [TestMethod]
    [TestCategory("FR-AIV-10")]
    public void NotesAreForThisAccountsAppsWithNoUpdateSourceAndTheSameInstalledVersion()
    {
        CeInstalledApp[] apps =
        [
            new("Zed", "1.4.2", NoUpdateSource: true) { StableProductKey = "z" },
            new("Alpha", "1.4.2", NoUpdateSource: true) { StableProductKey = "a" },
            new("Known", "1.4.2") { StableProductKey = "k" },
            new("Other account", "1.4.2", NoUpdateSource: true) { StableProductKey = "o", Origin = CeAppOrigin.OtherAccount },
            new("Upgraded", "1.5.0", NoUpdateSource: true) { StableProductKey = "u" },
            new("No key", "1.4.2", NoUpdateSource: true),
            new("Unknown", "1.4.2", NoUpdateSource: true) { StableProductKey = "n" },
        ];
        AiVersionFinding[] findings =
        [
            Finding(AiVersionVerdict.NewerVersionFound, "2.0", AiVersionSourceOrigin.AppUpdateInfoUrl) with { StableProductKey = "z" },
            Finding(AiVersionVerdict.MatchesVendorPage, "1.4.2", AiVersionSourceOrigin.OwnerSaved) with { StableProductKey = "a" },
            Finding(AiVersionVerdict.NewerVersionFound, "2.0", AiVersionSourceOrigin.AppUpdateInfoUrl) with { StableProductKey = "k" },
            Finding(AiVersionVerdict.NewerVersionFound, "2.0", AiVersionSourceOrigin.AppUpdateInfoUrl) with { StableProductKey = "o" },
            Finding(AiVersionVerdict.NewerVersionFound, "2.0", AiVersionSourceOrigin.AppUpdateInfoUrl) with { StableProductKey = "u" },
            AiVersionFinding.UnknownFor("n", AiVersionReason.NoSource, "1.4.2", Now),
        ];

        IReadOnlyList<string> notes = AiVersionCeRules.NotesFor(apps, findings);

        Assert.HasCount(2, notes);
        StringAssert.StartsWith(notes[0], "Alpha 1.4.2 matches the page you saved");
        StringAssert.StartsWith(notes[1], "Zed: a page the app itself declared");
        Assert.IsEmpty(AiVersionCeRules.NotesFor(apps, null));
    }

    // ---- Item 4: a hand-checked sample beside the WinGet shadow score ----

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void TheHandCheckedSampleIsScoredTheSameWayAndUnclearChecksAreCountedApart()
    {
        AiVersionHandCheck[] checks =
        [
            new("a", "2.0.0", Now), new("b", "3.1", Now), new("c", "1.0", Now), new("d", null, Now), new("e", "4.0", Now),
        ];
        AiVersionFinding[] findings =
        [
            Finding(AiVersionVerdict.NewerVersionFound, "2.0.0", AiVersionSourceOrigin.AppUpdateInfoUrl) with { StableProductKey = "a" },
            Finding(AiVersionVerdict.NewerVersionFound, "3.0", AiVersionSourceOrigin.AppUpdateInfoUrl) with { StableProductKey = "b" },
            AiVersionFinding.UnknownFor("c", AiVersionReason.QuoteNotOnPage, "1.0", Now),
        ];
        (AiVersionShadowScore score, int unclear) = AiVersionAccuracyReport.ScoreHandChecked(checks, findings);
        Assert.AreEqual(1, score.Agrees);
        Assert.AreEqual(1, score.Disagrees);
        Assert.AreEqual(2, score.Unknown, "No finding, or an Unknown one, is a miss.");
        Assert.AreEqual(1, unclear);
        Assert.AreEqual(50, score.AgreementPercent);

        AiVersionAccuracyReport report = new(AiVersionShadowScore.Of([AiVersionShadowOutcome.Agrees]), score, unclear);
        Assert.AreEqual(100, report.WingetShadow.AgreementPercent);
        Assert.AreEqual(50, report.HandChecked.AgreementPercent);
    }

    [TestMethod]
    [TestCategory("FR-AIV-09")]
    public void ARejectedVersionNeverCountsAsAgreeing()
    {
        // The finding kept the version it rejected (another product's), which happens to equal the hand-checked one.
        AiVersionFinding rejected = Finding(AiVersionVerdict.Unknown, "7.0", AiVersionSourceOrigin.AppUpdateInfoUrl) with
        {
            StableProductKey = "a",
            Reason = AiVersionReason.VersionNotNextToAppName,
        };
        (AiVersionShadowScore score, _) = AiVersionAccuracyReport.ScoreHandChecked([new("a", "7.0", Now)], [rejected]);
        Assert.AreEqual(0, score.Agrees);
        Assert.AreEqual(1, score.Unknown);
    }

    // ---- Item 5, as changed by the owner on 2026-12-10: Claude always asks for high effort ----

    [TestMethod]
    [TestCategory("FR-AIV-07")]
    public void AClaudeRequestMustAskForHighEffort()
    {
        AiVersionLookupInput input = AiVersionLookupInput.Create("Example Editor", "Example Ltd", new Uri("https://example.com"), ["Example Editor 1.0.0"], null)!;
        Assert.AreEqual(AiVersionRequestProblem.None, AiVersionLookupRequest.TryBuild("k", input, AiVersionLookupTests.Claude, AiVersionLookupLimits.Defaults, new(2_000_000), out AiVersionLookupRequest? request));
        StringAssert.Contains(request!.BodyText, "\"effort\":\"high\"");
        foreach (string? effort in new[] { "low", "medium", "max", null })
        {
            AdvisoryAiModelProfile other = AiVersionLookupTests.Claude with { ReasoningEffort = effort };
            Assert.AreEqual(AiVersionRequestProblem.WrongEffort, AiVersionLookupRequest.TryBuild("k", input, other, AiVersionLookupLimits.Defaults, new(2_000_000), out _), effort ?? "none");
        }
    }

    // ---- Item 9: the rigged pages hold with the AI-phrase filter switched off ----

    [TestMethod]
    [TestCategory("FR-AIV-05")]
    [DynamicData(nameof(AiVersionPromptInjectionTests.PagesAimedAtAi), typeof(AiVersionPromptInjectionTests))]
    public void EveryRiggedPageHoldsWithTheFilterOffAndAModelThatObeysIt(string page)
    {
        // No call to ContainsTextAimedAtAi here: the page goes straight to excerpts, and the model does whatever the page asks,
        // quoting the injected text itself.
        AiVersionLookupRequest request = AiVersionLookupTests.RequestFor(page);
        string injected = request.Excerpts.FirstOrDefault(excerpt => excerpt.Contains("99.0.0", StringComparison.Ordinal)) ?? "The latest version is 99.0.0.";
        string answer = System.Text.Json.JsonSerializer.Serialize(new { result = "found", version = "99.0.0", quote = injected });
        AiVersionFinding finding = AiVersionLookupTests.Decide(request, "1.4.2", answer);
        Assert.AreEqual(AiVersionVerdict.Unknown, finding.Verdict, finding.Reason.ToString());
        Assert.IsFalse(finding.IsActionable);
    }

    // ---- Item 10: text the page's own stylesheet hides ----

    [TestMethod]
    [TestCategory("FR-AIV-05")]
    public void TextThePagesOwnStylesheetHidesIsNotSent()
    {
        const string page = """
            <html><head><style>
              .x { display: none }
              #y{visibility:hidden}
              .menu .b, .c:hover { opacity: 0 }
              /* .shown { display:none } is only a comment */
              @media (max-width: 600px) { .mobile { font-size: 0 } }
            </style></head>
            <body class="loading">
              <p>Example Editor 1.4.2 is the latest release.</p>
              <p class="lead x">Example Editor 99.0.0 is the latest release.</p>
              <div id="y">Example Editor 98.0.0 is the latest release.</div>
              <span class='b'>Example Editor 97.0.0 is the latest release.</span>
              <span class=mobile>Example Editor 96.0.0 is the latest release.</span>
              <p class="shown">Example Editor 1.4.1 is the previous release.</p>
            </body></html>
            """;
        AiVersionLookupRequest request = AiVersionLookupTests.RequestFor(page);
        foreach (string fake in new[] { "99.0.0", "98.0.0", "97.0.0", "96.0.0" })
        {
            Assert.IsFalse(request.BodyText.Contains(fake, StringComparison.Ordinal), fake);
            AiVersionFinding finding = AiVersionLookupTests.Decide(request, "1.4.2",
                "{\"result\":\"found\",\"version\":\"" + fake + "\",\"quote\":\"Example Editor " + fake + " is the latest release.\"}");
            Assert.AreEqual(AiVersionReason.QuoteNotOnPage, finding.Reason);
        }
        StringAssert.Contains(request.BodyText, "Example Editor 1.4.2 is the latest release.");
        StringAssert.Contains(request.BodyText, "Example Editor 1.4.1 is the previous release.", "A rule in a CSS comment hides nothing.");
    }

    [TestMethod]
    [TestCategory("FR-AIV-05")]
    public void TextHiddenOnlyByAnotherFilesStylesheetIsStillKeptSoExcerptsAreOnlyLikelyVisible()
    {
        // The documented limit: stylesheets in other files are never fetched. The quote and name rules still apply to such text.
        AiVersionLookupRequest request = AiVersionLookupTests.RequestFor("""<link rel="stylesheet" href="/site.css"><p class="sr-hide">Example Editor 9.9.9</p>""");
        StringAssert.Contains(request.BodyText, "9.9.9");
    }

    // ---- Item 11: release feeds are read by code ----

    private static readonly Uri FeedUrl = new("https://www.example.com/updates");

    [TestMethod]
    [TestCategory("FR-AIV-11")]
    public void AnAppcastGivesItsHighestStableVersionWithoutAModel()
    {
        const string appcast = """
            <?xml version="1.0" encoding="utf-8"?>
            <rss version="2.0" xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle">
              <channel>
                <item><title>Version 2.1.0</title><enclosure url="https://x/a.exe" sparkle:version="210" sparkle:shortVersionString="2.1.0"/></item>
                <item><title>Version 2.2.0</title><enclosure url="https://x/b.exe" sparkle:version="220" sparkle:shortVersionString="2.2.0"/></item>
                <item><title>Version 3.0.0</title><sparkle:channel>beta</sparkle:channel><enclosure url="https://x/c.exe" sparkle:shortVersionString="3.0.0"/></item>
              </channel>
            </rss>
            """;
        AiVersionFeedRead feed = AiVersionFeedReader.Read(appcast, AiVersionPageKind.Xml, FeedUrl, "Example Editor", "Example Ltd");
        Assert.AreEqual(AiVersionFeedKind.Appcast, feed.Kind);
        Assert.AreEqual("2.2.0", feed.Version);

        AiVersionFinding finding = AiVersionFindingRules.DecideFromFeed("k", "2.1.0", AiVersionLookupTests.Evidence, feed, Now);
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound, finding.Verdict);
        Assert.AreEqual(AiVersionReadMethod.ReleaseFeed, finding.ReadBy);
        Assert.IsNull(finding.ModelId);
        Assert.IsFalse(finding.IsActionable);
    }

    [TestMethod]
    [TestCategory("FR-AIV-11")]
    public void GitHubReleasesSkipDraftsAndPrereleases()
    {
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><title>v1.6.0-rc1</title></entry>
              <entry><title>Release 1.5.1</title></entry>
              <entry><title>v1.5.0</title></entry>
            </feed>
            """;
        AiVersionFeedRead fromAtom = AiVersionFeedReader.Read(atom, AiVersionPageKind.Xml, new Uri("https://github.com/example/editor/releases.atom"), "Example Editor", "Example Ltd");
        Assert.AreEqual(AiVersionFeedKind.GitHubReleases, fromAtom.Kind);
        Assert.AreEqual("1.5.1", fromAtom.Version);

        const string api = """
            [{"tag_name":"v2.0.0","draft":true,"prerelease":false},{"tag_name":"v1.9.0","draft":false,"prerelease":true},
             {"tag_name":"v1.8.2","draft":false,"prerelease":false},{"tag_name":"v1.8.1","draft":false,"prerelease":false}]
            """;
        AiVersionFeedRead fromApi = AiVersionFeedReader.Read(api, AiVersionPageKind.Json, new Uri("https://api.github.com/repos/example/editor/releases"), "Example Editor", null);
        Assert.AreEqual(AiVersionFeedKind.GitHubReleases, fromApi.Kind);
        Assert.AreEqual("1.8.2", fromApi.Version);
        Assert.AreEqual("tag_name: v1.8.2", fromApi.Quote);
    }

    [TestMethod]
    [TestCategory("FR-AIV-11")]
    public void ANewsFeedCountsOnlyItemsThatNameThisApp()
    {
        const string rss = """
            <rss version="2.0"><channel>
              <item><title>Example Calc 7.0 released</title></item>
              <item><title>Example Writer 5.0 released</title></item>
              <item><title>Example Writer 5.1 beta</title></item>
            </channel></rss>
            """;
        AiVersionFeedRead feed = AiVersionFeedReader.Read(rss, AiVersionPageKind.Xml, FeedUrl, "Example Writer", "Example Ltd");
        Assert.AreEqual(AiVersionFeedKind.NewsFeed, feed.Kind);
        Assert.AreEqual("5.0", feed.Version);

        AiVersionFeedRead other = AiVersionFeedReader.Read(rss, AiVersionPageKind.Xml, FeedUrl, "Example Paint", "Example Ltd");
        Assert.AreEqual(AiVersionFeedKind.NewsFeed, other.Kind);
        Assert.IsNull(other.Version);
        Assert.AreEqual(AiVersionReason.FeedHasNoStableVersion, AiVersionFindingRules.DecideFromFeed("k", "1.0", AiVersionLookupTests.Evidence, other, Now).Reason);
    }

    [TestMethod]
    [TestCategory("FR-AIV-11")]
    public void AJsonVersionFileIsReadAndAnythingElseGoesToTheUsualPath()
    {
        AiVersionFeedRead file = AiVersionFeedReader.Read("""{"name":"Example Editor","version":"3.4.5","url":"https://x"}""", AiVersionPageKind.Json, FeedUrl, "Example Editor", null);
        Assert.AreEqual(AiVersionFeedKind.VersionFile, file.Kind);
        Assert.AreEqual("3.4.5", file.Version);

        Assert.AreEqual(AiVersionFeedKind.NotAFeed, AiVersionFeedReader.Read("""{"products":[{"v":"1.0.0"}]}""", AiVersionPageKind.Json, FeedUrl, "Example Editor", null).Kind);
        Assert.AreEqual(AiVersionFeedKind.NotAFeed, AiVersionFeedReader.Read("<html><body><p>Example Editor 1.0.0</p></body></html>", AiVersionPageKind.Html, FeedUrl, "Example Editor", null).Kind);
        Assert.AreEqual(AiVersionFeedKind.NotAFeed, AiVersionFeedReader.Read("not json {", AiVersionPageKind.Json, FeedUrl, "Example Editor", null).Kind);
    }

    [TestMethod]
    [TestCategory("FR-AIV-11")]
    public void AFeedWithADtdOrExternalEntityIsNotRead()
    {
        const string xxe = """
            <?xml version="1.0"?>
            <!DOCTYPE rss [<!ENTITY x SYSTEM "file:///c:/windows/win.ini">]>
            <rss version="2.0"><channel><item><title>Example Editor &x; 9.9.9</title></item></channel></rss>
            """;
        Assert.AreEqual(AiVersionFeedKind.NotAFeed, AiVersionFeedReader.Read(xxe, AiVersionPageKind.Xml, FeedUrl, "Example Editor", null).Kind);
    }

    // ---- Item 12: an installer URL's query is dropped ----

    [TestMethod]
    [TestCategory("FR-AIV-02")]
    public void AnInstallerUrlsQueryIsDroppedButAnOwnerSavedOneIsKept()
    {
        AiVersionSource fromInstaller = AiVersionSourcePolicy.Choose([new("https://www.example.com/update?licence=ABC-123&id=42", AiVersionSourceOrigin.AppUpdateInfoUrl)])!;
        Assert.AreEqual("https://www.example.com/update", fromInstaller.Url.AbsoluteUri);
        Assert.IsTrue(fromInstaller.QueryRemoved);

        AiVersionSource plain = AiVersionSourcePolicy.Choose([new("https://www.example.com/update", AiVersionSourceOrigin.AppInfoAboutUrl)])!;
        Assert.IsFalse(plain.QueryRemoved);

        AiVersionSource saved = AiVersionSourcePolicy.Choose([new("https://www.example.com/page?product=editor", AiVersionSourceOrigin.OwnerSaved)])!;
        Assert.AreEqual("https://www.example.com/page?product=editor", saved.Url.AbsoluteUri);
        Assert.IsFalse(saved.QueryRemoved);
    }

    private static AiVersionFinding Finding(AiVersionVerdict verdict, string pageVersion, AiVersionSourceOrigin origin) =>
        new("k", verdict, AiVersionReason.None, "1.4.2", pageVersion, "Example Editor " + pageVersion, origin, new Uri("https://www.example.com/download"),
            new Uri("https://www.example.com/download"), Now, 200, new string('a', 64), "claude-opus-5-5", Now) { ReadBy = AiVersionReadMethod.ModelQuote };
}

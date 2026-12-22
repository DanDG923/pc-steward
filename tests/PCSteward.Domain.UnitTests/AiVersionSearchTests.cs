using System.Text;
using System.Text.Json;
using PCSteward.Domain;

// Expected values are written inline beside each assertion for readability; the tests run once each.
#pragma warning disable CA1861

namespace PCSteward.Domain.UnitTests;

/// <summary>FR-AIV-12 (ADR-038 revision 5): what a web-search version check sends, how its reply is read and priced, and how code decides.</summary>
[TestClass]
[TestCategory("FR-AIV-12")]
public sealed class AiVersionSearchTests
{
    private static readonly DateTimeOffset Now = AiVersionLookupTests.Now;
    private static readonly AdvisoryAiModelProfile Claude = AiVersionLookupTests.Claude;
    private static readonly AdvisoryAiTariff Tariff = AiVersionLookupTests.ClaudeTariff;
    private static readonly AiVersionSearchResult[] News = [new("https://viewer.example.org/news", "Example Viewer news")];

    private static AiVersionLookupRequest Request(string name = "Example Viewer", string? publisher = "Example Ltd", Uri? site = null)
    {
        AiVersionLookupInput input = AiVersionSearchInput.Create(name, publisher, site, null) ?? throw new AssertFailedException("No input was built.");
        Assert.AreEqual(AiVersionRequestProblem.None, AiVersionSearchInput.TryBuild("viewer", input, Claude, AiVersionSearchTerms.Limits, out AiVersionLookupRequest? request));
        return request!;
    }

    // ---- What is sent ----

    [TestMethod]
    [DataRow("Sketchpad 5.3.1", "Sketchpad")]
    [DataRow("Example Viewer v2.1 (x64)", "Example Viewer")]
    [DataRow("Example Viewer version 1.0.0.Stable", "Example Viewer")]
    [DataRow("Example Viewer - 12.0.30501", "Example Viewer")]
    [DataRow("Example Viewer (64-bit)", "Example Viewer")]
    [DataRow("7-Zip 26.01 (x64)", "7-Zip")]
    [DataRow("Office 2021", "Office 2021")]
    [DataRow("Example Viewer (Beta)", "Example Viewer (Beta)")]
    [DataRow("3.2.1", "3.2.1")]
    public void TheInstalledVersionIsTakenOutOfTheName(string installedName, string sent) => Assert.AreEqual(sent, AiVersionSearchInput.NameWithoutVersion(installedName));

    [TestMethod]
    public void OnlyTheNamePublisherAndWebsiteHostAreSent()
    {
        AiVersionLookupRequest request = Request("Example Viewer 2.0.0 (x64)", site: new Uri("https://Viewer.Example.org/update?licence=ABC-123"));
        using JsonDocument body = JsonDocument.Parse(request.Body.ToArray());
        string content = body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.AreEqual("""{"task":"find_latest_stable_version","app":{"name":"Example Viewer","publisher":"Example Ltd","website":"viewer.example.org"}}""", content);
        Assert.IsFalse(request.BodyText.Contains("ABC-123", StringComparison.Ordinal));
        Assert.IsFalse(request.BodyText.Contains("2.0.0", StringComparison.Ordinal));
        Assert.AreEqual("""{"task":"find_latest_stable_version","app":{"name":"Example Viewer"}}""",
            Encoding.UTF8.GetString(AiVersionSearchInput.SerializeToUtf8(Request(publisher: null).Input)), "What isn't known is left out.");
    }

    [TestMethod]
    public void TheBodyHasOneCappedSearchToolTheClosedSchemaAndNothingElse()
    {
        AiVersionLookupRequest request = Request();
        using JsonDocument body = JsonDocument.Parse(request.Body.ToArray());
        JsonElement root = body.RootElement;
        CollectionAssert.AreEqual(new[] { "model", "max_tokens", "system", "messages", "tools", "output_config" }, root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("claude-opus-5-6", root.GetProperty("model").GetString());
        Assert.AreEqual(8_192, root.GetProperty("max_tokens").GetInt32());
        Assert.AreEqual(AiVersionSearchTerms.Instructions, root.GetProperty("system").GetString());
        JsonElement tool = root.GetProperty("tools").EnumerateArray().Single();
        CollectionAssert.AreEqual(new[] { "type", "name", "max_uses", "blocked_domains" }, tool.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("web_search_20250305", tool.GetProperty("type").GetString());
        Assert.AreEqual(2, tool.GetProperty("max_uses").GetInt32());
        CollectionAssert.AreEqual(AiVersionSearchTerms.BlockedDomains.ToArray(), tool.GetProperty("blocked_domains").EnumerateArray().Select(domain => domain.GetString()).ToArray());
        JsonElement output = root.GetProperty("output_config");
        Assert.AreEqual("high", output.GetProperty("effort").GetString());
        Assert.AreEqual("json_schema", output.GetProperty("format").GetProperty("type").GetString());
        Assert.IsFalse(output.GetProperty("format").GetProperty("schema").GetProperty("additionalProperties").GetBoolean());
        Assert.IsTrue(request.IsSearch);
        Assert.IsFalse(AiVersionLookupTests.RequestFor("<p>Example Editor 1.4.2</p>").IsSearch, "A page request still carries no tool.");
    }

    [TestMethod]
    public void OnlyAnthropicsReviewedModelAtHighEffortCanSearch()
    {
        AiVersionLookupInput input = AiVersionSearchInput.Create("Example Viewer", null, null, null)!;
        Assert.AreEqual(AiVersionRequestProblem.NoReviewedModel, AiVersionSearchInput.TryBuild("viewer", input, null, AiVersionSearchTerms.Limits, out AiVersionLookupRequest? none));
        Assert.IsNull(none);
        Assert.AreEqual(AiVersionRequestProblem.WrongEffort, AiVersionSearchInput.TryBuild("viewer", input, Claude with { ReasoningEffort = "low" }, AiVersionSearchTerms.Limits, out _));
        Assert.AreEqual(AiVersionRequestProblem.LimitsNotUsable, AiVersionSearchInput.TryBuild("viewer", input, Claude, new(150_000, 0), out _));
        Assert.AreEqual(AiVersionRequestProblem.InputTooLarge, AiVersionSearchInput.TryBuild("viewer", input, Claude, new(1_000, 8_192), out _));
    }

    [TestMethod]
    public void TheWorstCaseCoversEveryTokenAndBothSearches()
    {
        // 150,000 input at $4, 8,192 output at $20 and two searches at one cent.
        Assert.AreEqual(600_000 + 163_840 + 20_000, Request().WorstCase(Tariff).Value);
        AiVersionRunPlan plan = AiVersionRunPlan.Create(Enumerable.Repeat(Request(), 40), Tariff, AiVersionRunSettings.Defaults);
        Assert.HasCount(40, plan.Included);
        Assert.AreEqual(8_000_000, plan.WorstCase.Value, "The run can't cost more than its cap.");
        Assert.IsTrue(plan.StaysUnderCap(new(8_000_000 - 783_840), new(783_840)), "Exactly at the cap is allowed.");
        Assert.IsFalse(plan.StaysUnderCap(new(8_000_000 - 783_839), new(783_840)));
    }

    // ---- The reply ----

    private static AdvisoryAiResponse Read(string content, string usage, string stop = "end_turn") => AnthropicMessagesReader.ReadSearch(Encoding.UTF8.GetBytes(
        "{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-opus-5-6\",\"content\":[" + content + "],\"stop_reason\":\"" + stop + "\",\"usage\":{" + usage + "}}"),
        "claude-opus-5-6", AdvisoryAiResourcePolicy.MaximumResponseBytes, 8_192, 2);

    private const string Search = """{"type":"server_tool_use","id":"s1","name":"web_search","input":{"query":"q"}}""";
    private const string Found = """{"type":"web_search_tool_result","tool_use_id":"s1","content":[{"type":"web_search_result","url":"https://viewer.example.org/news","title":"Example Viewer news","encrypted_content":"e","page_age":"1 day ago"}]}""";
    private const string OneSearch = "\"input_tokens\":100,\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":1}";

    [TestMethod]
    public void TheAnswerIsTheLastTextAfterTheSearchAndItsPagesAreListed()
    {
        AdvisoryAiResponse response = Read("""{"type":"thinking","thinking":"","signature":"s"},{"type":"text","text":"Looking."},""" + Search + "," + Found + """,{"type":"text","text":"Done."},{"type":"text","text":"{}"}""", OneSearch);
        Assert.AreEqual(AdvisoryAiAnswerStatus.Completed, response.Status);
        Assert.AreEqual("{}", response.Text);
        Assert.AreEqual(News[0], response.SearchResults.Single());
        Assert.IsTrue(response.UsageReliable);
        Assert.AreEqual(new AdvisoryAiExtraUse(1, 0, 0), response.Extra);

        AdvisoryAiResponse remark = Read("""{"type":"text","text":"{\"result\":\"found\"}"},""" + Search + "," + Found, OneSearch);
        Assert.AreEqual(string.Empty, remark.Text, "Text before a search is never the answer.");
    }

    [TestMethod]
    public void AFailedSearchAddsNoPageAndAnyOtherToolIsRefused()
    {
        AdvisoryAiResponse failed = Read(Search + """,{"type":"web_search_tool_result","tool_use_id":"s1","content":{"type":"web_search_tool_result_error","error_code":"unavailable"}},{"type":"text","text":"{}"}""",
            "\"input_tokens\":100,\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":0}");
        Assert.AreEqual(AdvisoryAiAnswerStatus.Completed, failed.Status);
        Assert.IsEmpty(failed.SearchResults);
        Assert.AreEqual(0, failed.Extra.WebSearches);

        Assert.AreEqual(AdvisoryAiMalformedReason.ToolsPresent, Read("""{"type":"server_tool_use","id":"s1","name":"web_fetch","input":{}}""", OneSearch).MalformedReason);
        Assert.AreEqual(AdvisoryAiMalformedReason.ToolsPresent, Read("""{"type":"tool_use","id":"s1","name":"web_search","input":{}}""", OneSearch).MalformedReason);
        Assert.AreEqual(AdvisoryAiMalformedReason.UnexpectedOutputItem, Read("""{"type":"code_execution_tool_result","content":[]}""", OneSearch).MalformedReason);
        Assert.AreEqual(AdvisoryAiMalformedReason.UnexpectedOutputItem, Read("""{"type":"web_search_tool_result","content":[{"type":"other","url":"https://x.example.org"}]}""", OneSearch).MalformedReason);
        Assert.AreEqual(AdvisoryAiMalformedReason.UnexpectedOutputItem, Read("""{"type":"web_search_tool_result","content":"text"}""", OneSearch).MalformedReason);
    }

    [TestMethod]
    [DataRow("pause_turn", AdvisoryAiIncompleteReason.Other)]
    [DataRow("schema_enforcement_failed", AdvisoryAiIncompleteReason.Other)]
    [DataRow("max_tokens", AdvisoryAiIncompleteReason.OutputLimit)]
    public void AReplyThatStoppedEarlyIsIncompleteAndStillPriced(string stop, AdvisoryAiIncompleteReason reason)
    {
        AdvisoryAiResponse response = Read(Search + "," + Found, OneSearch, stop);
        Assert.AreEqual(AdvisoryAiAnswerStatus.Incomplete, response.Status);
        Assert.AreEqual(reason, response.IncompleteReason);
        Assert.IsTrue(response.UsageReliable);
        Assert.AreEqual(1, response.Extra.WebSearches);
    }

    [TestMethod]
    public void ThePageReaderStillRefusesASearch()
    {
        byte[] body = Encoding.UTF8.GetBytes("""{"id":"msg_1","type":"message","model":"claude-opus-5-6","content":[""" + Search + """],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""");
        Assert.AreEqual(AdvisoryAiMalformedReason.ToolsPresent, AnthropicMessagesReader.Read(body, "claude-opus-5-6", 100_000, 1_000, 1_000).MalformedReason);
    }

    [TestMethod]
    public void UsageCountsEveryInputTokenOnceAndPricesCacheWritesAndSearches()
    {
        AdvisoryAiResponse response = Read(Search + "," + Found, """
            "input_tokens":100,"cache_creation_input_tokens":3000,"cache_read_input_tokens":500,"cache_creation":{"ephemeral_5m_input_tokens":2000,"ephemeral_1h_input_tokens":1000},
            "output_tokens":20,"server_tool_use":{"web_search_requests":2,"web_fetch_requests":0}
            """);
        Assert.IsTrue(response.UsageReliable);
        Assert.AreEqual(3_600, response.Usage!.InputTokens);
        Assert.AreEqual(500, response.Usage.CachedInputTokens);
        Assert.AreEqual(new AdvisoryAiExtraUse(2, 2_000, 1_000), response.Extra);
        // Two searches, 2,000 tokens at a quarter of $4 and 1,000 at the whole $4 again.
        Assert.AreEqual(20_000 + 2_000 + 4_000, AdvisoryAiCost.ExtraCharge(response.Extra, Tariff).Value);

        AdvisoryAiResponse unstated = Read(Search + "," + Found, "\"input_tokens\":1,\"cache_creation_input_tokens\":3000,\"output_tokens\":1,\"server_tool_use\":{\"web_search_requests\":1}");
        Assert.AreEqual(3_000, unstated.Extra.LongCacheWriteTokens, "A cache write whose lifetime isn't stated is priced as the dearer one.");
        Assert.AreEqual(1, AdvisoryAiCost.ExtraCharge(new(0, 1, 0), Tariff with { InputPerMillion = new(4) }).Value, "A part of a micro-dollar rounds up.");
        Assert.AreEqual(0, AdvisoryAiCost.ExtraCharge(AdvisoryAiExtraUse.None, Tariff).Value);
    }

    [TestMethod]
    [DataRow("\"input_tokens\":100,\"output_tokens\":20", DisplayName = "searched, no count")]
    [DataRow("\"input_tokens\":100,\"output_tokens\":20,\"server_tool_use\":{}", DisplayName = "empty count")]
    [DataRow("\"input_tokens\":100,\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":-1}", DisplayName = "negative")]
    [DataRow("\"input_tokens\":100,\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":1,\"code_execution_requests\":1}", DisplayName = "another tool")]
    [DataRow("\"input_tokens\":100,\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":3}", DisplayName = "more searches than allowed")]
    [DataRow("\"input_tokens\":100,\"output_tokens\":8193,\"server_tool_use\":{\"web_search_requests\":1}", DisplayName = "more output than allowed")]
    [DataRow("\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":1}", DisplayName = "no input count")]
    [DataRow("\"input_tokens\":100,\"cache_creation_input_tokens\":\"9\",\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":1}", DisplayName = "text as a count")]
    public void UsageThatCantBePricedIsNotTrusted(string usage) => Assert.IsFalse(Read(Search + "," + Found, usage).UsageReliable);

    [TestMethod]
    public void AChargeAboveTheReservationIsRecordedInFullAndNeedsReview()
    {
        MicroUsd reservation = Request().WorstCase(Tariff);
        AdvisoryAiSettlement dear = AdvisoryAiSettlementRule.Decide(AdvisoryAiDispatchOutcome.ResponseReceived,
            Read(Search + "," + Found, "\"input_tokens\":400000,\"output_tokens\":20,\"server_tool_use\":{\"web_search_requests\":2}"), reservation, Tariff);
        Assert.AreEqual(1_600_000 + 400 + 20_000, dear.Committed.Value);
        Assert.IsTrue(dear.NeedsReview);
        Assert.AreEqual(AdvisoryAiReviewCause.ChargeAboveReservation, dear.ReviewCauses);
        Assert.AreEqual(2, dear.Extra.WebSearches);
    }

    [TestMethod]
    [TestCategory("FR-BUD-02")]
    public void OnlyClaudesTestHasTheLargerEnvelope()
    {
        Assert.AreEqual(1_000_000, AdvisoryAiReservationRule.TestEnvelopeFor(AdvisoryAiProviderId.OpenAI).Value);
        Assert.AreEqual(10_000_000, AdvisoryAiReservationRule.TestEnvelopeFor(AdvisoryAiProviderId.Anthropic).Value);

        AdvisoryAiReservationProblem Check(long spentInTest) => AdvisoryAiReservationRule.Check(new(783_840), AdvisoryAiLimits.Defaults with { RequestCap = new(1_000_000), MonthlyBudget = new(50_000_000) },
            new(MicroUsd.Zero, MicroUsd.Zero, new(spentInTest), MicroUsd.Zero, false, false, false, AdvisoryAiContinuity.DeclaredNoPriorUse, AdvisoryAiClockVerdict.Accepted),
            AdvisoryAiPaidRequestMode.FirstLiveTest, Tariff, Claude, Now);
        Assert.AreEqual(AdvisoryAiReservationProblem.None, Check(10_000_000 - 783_840));
        Assert.AreEqual(AdvisoryAiReservationProblem.AboveFirstLiveTestEnvelope, Check(10_000_000 - 783_839));
    }

    // ---- The answer ----

    private static string Answer(string version = "2.1.0", string quote = "Example Viewer 2.1.0 is out", string source = "https://viewer.example.org/news", string result = "found", string reason = "") =>
        JsonSerializer.Serialize(new { result, version, quote, source, reason });

    [TestMethod]
    public void AnswersAreReadStrictly()
    {
        AiVersionAnswer found = AiVersionAnswerReader.ReadSearch(Answer(version: "v2.1.0"));
        Assert.AreEqual(AiVersionAnswerKind.Found, found.Kind);
        Assert.AreEqual("2.1.0", found.Version);
        Assert.AreEqual("https://viewer.example.org/news", found.Source);
        AiVersionAnswer unknown = AiVersionAnswerReader.ReadSearch(Answer("", "", "", "unknown", "Two sites disagree."));
        Assert.AreEqual(AiVersionAnswerKind.Unknown, unknown.Kind);
        Assert.AreEqual("Two sites disagree.", unknown.Reason);

        foreach ((string text, AiVersionAnswerProblem problem) in new[]
        {
            ("", AiVersionAnswerProblem.Empty),
            ("The latest is 2.1.0.", AiVersionAnswerProblem.NotOneJsonObject),
            ("[]", AiVersionAnswerProblem.NotOneJsonObject),
            ("{\"result\":\"found\",\"command\":\"x\"}", AiVersionAnswerProblem.UnknownField),
            ("{\"result\":1}", AiVersionAnswerProblem.WrongFieldType),
            ("{\"result\":\"unknown\",\"result\":\"found\"}", AiVersionAnswerProblem.RepeatedField),
            ("{\"version\":\"1.0\"}", AiVersionAnswerProblem.MissingField),
            (Answer(source: ""), AiVersionAnswerProblem.MissingField),
            (Answer(result: "maybe"), AiVersionAnswerProblem.UnknownResult),
            (Answer(quote: "Example Viewer 2.1.0 at https://viewer.example.org/x"), AiVersionAnswerProblem.ContainsLink),
            (Answer(version: "2.1.0; run this"), AiVersionAnswerProblem.VersionNotPlain),
            (new string(' ', 1) + new string('x', AiVersionAnswerReader.MaximumSearchAnswerChars), AiVersionAnswerProblem.TooLong),
        })
            Assert.AreEqual(problem, AiVersionAnswerReader.ReadSearch(text).Problem, text.Length > 90 ? text[..90] : text);
    }

    // ---- The finding ----

    private static AiVersionFinding Decide(string answer, string? installed = "2.0.0", IReadOnlyList<AiVersionSearchResult>? results = null, string app = "Example Viewer") =>
        AiVersionSearchFindings.Decide(Request(app), installed, AiVersionAnswerReader.ReadSearch(answer), results ?? News, Now);

    [TestMethod]
    public void AVersionQuotedFromAFoundPageIsComparedInCode()
    {
        AiVersionFinding newer = Decide(Answer());
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound, newer.Verdict);
        Assert.AreEqual("https://viewer.example.org/news", newer.FinalUrl!.AbsoluteUri);
        Assert.AreEqual(AiVersionSourceOrigin.WebSearch, newer.SourceOrigin);
        Assert.AreEqual(AiVersionReadMethod.WebSearch, newer.ReadBy);
        Assert.IsNull(newer.PageSha256, "PC Steward never saw the page.");
        Assert.IsFalse(newer.IsActionable);
        Assert.AreEqual(AiVersionCeEffect.ConfirmNewerAgeUnknown, AiVersionCeRules.EffectOf(newer), "Never more than Confirm.");
        StringAssert.Contains(AiVersionCeRules.ReportLine("Example Viewer", newer), "a page AI found by web search");
        StringAssert.Contains(AiVersionCeRules.ReportLine("Example Viewer", newer), "not checked by PC Steward");

        AiVersionFinding same = Decide(Answer(), "2.1.0");
        Assert.AreEqual(AiVersionVerdict.MatchesVendorPage, same.Verdict);
        Assert.AreEqual(AiVersionCeEffect.ConfirmMatchesDeclaredPage, AiVersionCeRules.EffectOf(same));
        Assert.AreEqual(AiVersionVerdict.NewerVersionFound, Decide(Answer(source: "https://viewer.example.org/news/")).Verdict, "A trailing slash is the same page.");
    }

    [TestMethod]
    public void AnythingInDoubtIsUnknown()
    {
        AiVersionSearchResult[] portal = [new("https://en.softonic.com/viewer", "Example Viewer")];
        AiVersionSearchResult[] insecure = [new("http://viewer.example.org/news", "Example Viewer news")];
        AiVersionSearchResult[] other = [new("https://calc.example.org/news", "Sample Calc news")];
        foreach ((AiVersionFinding finding, AiVersionReason reason) in new[]
        {
            (Decide("not json"), AiVersionReason.AnswerMalformed),
            (Decide(Answer(), results: []), AiVersionReason.SearchFoundNothing),
            (Decide(Answer("", "", "", "unknown", "No page.")), AiVersionReason.ModelSaidUnknown),
            (Decide(Answer(source: "https://viewer.example.org/other")), AiVersionReason.SourceNotInSearch),
            (Decide(Answer(source: "https://evil.example.net/news")), AiVersionReason.SourceNotInSearch),
            (Decide(Answer(source: portal[0].Url), results: portal), AiVersionReason.SourceNotInSearch),
            (Decide(Answer(source: insecure[0].Url), results: insecure), AiVersionReason.SourceNotInSearch),
            (Decide(Answer(quote: "Example Viewer 2.1.01 is out")), AiVersionReason.VersionNotInQuote),
            (Decide(Answer(quote: "Version 2.1.0 is out", source: other[0].Url), results: other), AiVersionReason.SearchPageNotAboutApp),
            (Decide(Answer("2.1.0-beta", "Example Viewer 2.1.0-beta is out")), AiVersionReason.PrereleaseOnly),
            (Decide(Answer(), "3.0.0"), AiVersionReason.PageVersionOlderThanInstalled),
            (Decide(Answer(), null), AiVersionReason.InstalledVersionMissing),
        })
        {
            Assert.AreEqual(AiVersionVerdict.Unknown, finding.Verdict, reason.ToString());
            Assert.AreEqual(reason, finding.Reason);
            Assert.AreEqual(AiVersionCeEffect.None, AiVersionCeRules.EffectOf(finding));
        }
    }

    [TestMethod]
    public void BlockedSitesCoverTheirSubdomainsOnly()
    {
        Assert.IsTrue(AiVersionSearchTerms.IsBlocked("softonic.com"));
        Assert.IsTrue(AiVersionSearchTerms.IsBlocked("Example.EN.Softonic.com."));
        Assert.IsFalse(AiVersionSearchTerms.IsBlocked("notsoftonic.com"));
        CollectionAssert.AreEqual(AiVersionSearchTerms.BlockedDomains.Order(StringComparer.Ordinal).ToArray(), AiVersionSearchTerms.BlockedDomains.ToArray());
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCSteward.Domain;

/// <summary>FR-AIV-06 (ADR-038 rule 13): the model's answer, read strictly. Anything that isn't one of the two closed shapes is <see cref="Malformed"/>.</summary>
public enum AiVersionAnswerKind
{
    Malformed,
    Found,
    Unknown,
}

/// <summary>Why an answer was read as malformed. Closed values only: the answer's text is never echoed.</summary>
public enum AiVersionAnswerProblem
{
    None,
    Empty,
    TooLong,
    NotOneJsonObject,
    UnknownField,
    RepeatedField,
    MissingField,
    WrongFieldType,
    UnknownResult,
    VersionNotPlain,
    QuoteTooLong,
    ReasonTooLong,
    ContainsLink,
}

/// <summary>One strictly read answer. <see cref="Version"/> has any leading <c>v</c> removed.</summary>
public sealed record AiVersionAnswer(AiVersionAnswerKind Kind, AiVersionAnswerProblem Problem, string? Version, string? Quote, string? Reason)
{
    /// <summary>For a search answer: the address of the page it says shows the version, unchecked.</summary>
    public string? Source { get; init; }

    public static AiVersionAnswer Malformed(AiVersionAnswerProblem problem) => new(AiVersionAnswerKind.Malformed, problem, null, null, null);
}

/// <summary>
/// FR-AIV-06 (ADR-038 rule 13): reads the model's answer text. It must be exactly one JSON object, optionally inside one
/// <c>```json</c> fence, with only the closed fields: <c>result</c> and, for <c>found</c>, <c>version</c> and <c>quote</c>, or for
/// <c>unknown</c>, an optional <c>reason</c>. No link may appear anywhere. Lengths are bounded.
/// </summary>
public static partial class AiVersionAnswerReader
{
    public const int MaximumAnswerChars = 1024;
    public const int MaximumVersionChars = 64;
    public const int MaximumQuoteChars = 300;
    public const int MaximumReasonChars = 200;

    [GeneratedRegex(@"^[vV]?\d{1,9}(\.\d{1,9}){0,7}(-(alpha|beta|preview|rc)(\.\d{1,9})?)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PlainVersion();

    [GeneratedRegex(@"(?i)\b(https?|ftp|file|javascript|data|ms-[a-z\-]+|ms|winget|choco)\s*:|\bwww\.|\\\\", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    public static AiVersionAnswer Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.Empty);
        if (text.Length > MaximumAnswerChars) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.TooLong);
        string json = Unfence(text.Trim());
        if (Link().IsMatch(json)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.ContainsLink);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.NotOneJsonObject);
            Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Name is not ("result" or "version" or "quote" or "reason")) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.UnknownField);
                if (!fields.TryAdd(property.Name, property.Value)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.RepeatedField);
                if (property.Value.ValueKind != JsonValueKind.String) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.WrongFieldType);
            }
            if (!fields.TryGetValue("result", out JsonElement result)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.MissingField);
            switch (result.GetString())
            {
                case "found":
                {
                    if (fields.ContainsKey("reason")) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.UnknownField);
                    if (!fields.TryGetValue("version", out JsonElement versionElement) || !fields.TryGetValue("quote", out JsonElement quoteElement))
                        return AiVersionAnswer.Malformed(AiVersionAnswerProblem.MissingField);
                    string version = (versionElement.GetString() ?? string.Empty).Trim();
                    string quote = quoteElement.GetString() ?? string.Empty;
                    if (version.Length is 0 or > MaximumVersionChars || !PlainVersion().IsMatch(version)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.VersionNotPlain);
                    if (quote.Trim().Length == 0) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.MissingField);
                    if (quote.Length > MaximumQuoteChars) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.QuoteTooLong);
                    return new(AiVersionAnswerKind.Found, AiVersionAnswerProblem.None, version.TrimStart('v', 'V'), quote, null);
                }
                case "unknown":
                {
                    if (fields.ContainsKey("version") || fields.ContainsKey("quote")) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.UnknownField);
                    string? reason = fields.TryGetValue("reason", out JsonElement reasonElement) ? reasonElement.GetString() : null;
                    if (reason is not null && reason.Length > MaximumReasonChars) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.ReasonTooLong);
                    return new(AiVersionAnswerKind.Unknown, AiVersionAnswerProblem.None, null, null, reason);
                }
                default:
                    return AiVersionAnswer.Malformed(AiVersionAnswerProblem.UnknownResult);
            }
        }
        catch (JsonException)
        {
            return AiVersionAnswer.Malformed(AiVersionAnswerProblem.NotOneJsonObject);
        }
    }

    /// <summary>The most characters a search answer may have: its other fields and one address.</summary>
    public const int MaximumSearchAnswerChars = MaximumAnswerChars + AiVersionSourcePolicy.MaximumUrlLength;

    /// <summary>
    /// FR-AIV-12 (ADR-038 rule 13a): reads a search answer: one JSON object with exactly the closed text fields <c>result</c>,
    /// <c>version</c>, <c>quote</c>, <c>source</c> and <c>reason</c>. A link may appear only in <c>source</c>.
    /// </summary>
    public static AiVersionAnswer ReadSearch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.Empty);
        if (text.Length > MaximumSearchAnswerChars) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.TooLong);
        try
        {
            using JsonDocument document = JsonDocument.Parse(Unfence(text.Trim()), new JsonDocumentOptions { MaxDepth = 2, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.NotOneJsonObject);
            Dictionary<string, string> fields = new(StringComparer.Ordinal);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Name is not ("result" or "version" or "quote" or "source" or "reason")) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.UnknownField);
                if (property.Value.ValueKind != JsonValueKind.String) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.WrongFieldType);
                string value = property.Value.GetString() ?? string.Empty;
                if (property.Name != "source" && Link().IsMatch(value)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.ContainsLink);
                if (!fields.TryAdd(property.Name, value.Trim())) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.RepeatedField);
            }
            if (!fields.TryGetValue("result", out string? result)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.MissingField);
            string reason = fields.GetValueOrDefault("reason", string.Empty);
            if (reason.Length > MaximumReasonChars) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.ReasonTooLong);
            if (result == "unknown") return new(AiVersionAnswerKind.Unknown, AiVersionAnswerProblem.None, null, null, reason.Length == 0 ? null : reason);
            if (result != "found") return AiVersionAnswer.Malformed(AiVersionAnswerProblem.UnknownResult);
            string version = fields.GetValueOrDefault("version", string.Empty), quote = fields.GetValueOrDefault("quote", string.Empty), source = fields.GetValueOrDefault("source", string.Empty);
            if (version.Length == 0 || quote.Length == 0 || source.Length == 0) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.MissingField);
            if (version.Length > MaximumVersionChars || !PlainVersion().IsMatch(version)) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.VersionNotPlain);
            if (quote.Length > MaximumQuoteChars) return AiVersionAnswer.Malformed(AiVersionAnswerProblem.QuoteTooLong);
            return new(AiVersionAnswerKind.Found, AiVersionAnswerProblem.None, version.TrimStart('v', 'V'), quote, null) { Source = source };
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return AiVersionAnswer.Malformed(AiVersionAnswerProblem.NotOneJsonObject);
        }
    }

    private static string Unfence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;
        int firstLineEnd = text.IndexOf('\n', StringComparison.Ordinal);
        if (firstLineEnd < 0 || !text.EndsWith("```", StringComparison.Ordinal) || text.Length < firstLineEnd + 4) return text;
        string label = text[3..firstLineEnd].Trim();
        if (label.Length != 0 && !label.Equals("json", StringComparison.OrdinalIgnoreCase)) return text;
        return text[(firstLineEnd + 1)..^3].Trim();
    }
}

/// <summary>FR-AIV-07 (ADR-038 rules 14–16): what a version check concluded about one app.</summary>
public enum AiVersionVerdict
{
    /// <summary>Nothing could be established. The expected, safe result.</summary>
    Unknown = 0,

    /// <summary>The vendor's page shows a newer stable version than the one installed. Advisory: never actionable.</summary>
    NewerVersionFound = 1,

    /// <summary>The vendor's page shows the installed version as the latest.</summary>
    MatchesVendorPage = 2,
}

/// <summary>Why a check ended as it did. Stored as its number, so values are only appended.</summary>
public enum AiVersionReason
{
    None = 0,
    NoSource = 1,
    SourceRefused = 2,
    FetchFailed = 3,
    ContentNotText = 4,
    PageTooLarge = 5,
    PageHasTextAimedAtAi = 6,
    NoVersionOnPage = 7,
    RequestNotBuilt = 8,
    OverRunCap = 9,
    ModelNotAsked = 10,
    ModelCallFailed = 11,
    ModelSaidUnknown = 12,
    AnswerMalformed = 13,
    QuoteNotOnPage = 14,
    VersionNotInQuote = 15,
    PrereleaseOnly = 16,
    VersionNotComparable = 17,
    PageVersionOlderThanInstalled = 18,
    InstalledVersionMissing = 19,
    NotEligible = 20,

    /// <summary>Outside review item 3: the version on the page isn't next to this app's name, so it may be another product's.</summary>
    VersionNotNextToAppName = 21,

    /// <summary>The app's name has no word that could be looked for on the page.</summary>
    AppNameNotCheckable = 22,

    /// <summary>Outside review item 11: the page is a release feed, read by code, and it lists no stable version of this app.</summary>
    FeedHasNoStableVersion = 23,

    /// <summary>ADR-038 "First use": the model used its whole output limit, thinking included, before it finished answering.</summary>
    OutputLimitReached = 24,

    /// <summary>Not sent: paid AI requests are paused (earlier use unknown, a review, the clock, a new month or a full record).</summary>
    SpendingPaused = 25,

    /// <summary>Not sent: the most it could cost is over one of the owner's spending limits.</summary>
    AboveSpendingLimit = 26,

    /// <summary>Not sent: it would take the first live test over its fixed total (ADR-029 D5).</summary>
    TestAllowanceUsed = 27,

    /// <summary>Not sent: the AI connection, settings or prices changed after the owner approved the preview.</summary>
    ApprovalOutdated = 28,

    /// <summary>Not sent: no saved key could be read.</summary>
    KeyNotRead = 29,

    /// <summary>FR-AIV-12: Claude's web search returned no page, so there is nothing its answer could rest on.</summary>
    SearchFoundNothing = 30,

    /// <summary>FR-AIV-12: the page the answer names isn't one its own search returned, or isn't one that may be used.</summary>
    SourceNotInSearch = 31,

    /// <summary>FR-AIV-12: neither the page's title or address nor the quote names this app, so it may be another product's.</summary>
    SearchPageNotAboutApp = 32,
}

/// <summary>What a reason says about whether the app was ever asked about.</summary>
public static class AiVersionReasons
{
    /// <summary>True when the request was ready but never left the PC, so the result says nothing about the check itself.</summary>
    public static bool WasNotAsked(AiVersionReason reason) => reason is AiVersionReason.ModelNotAsked or AiVersionReason.OverRunCap or AiVersionReason.SpendingPaused or
        AiVersionReason.AboveSpendingLimit or AiVersionReason.TestAllowanceUsed or AiVersionReason.ApprovalOutdated or AiVersionReason.KeyNotRead;

    /// <summary>The reason stored for a request the spending ledger refused.</summary>
    public static AiVersionReason For(AdvisoryAiReservationProblem problem) => problem switch
    {
        AdvisoryAiReservationProblem.None or AdvisoryAiReservationProblem.PaidRequestsDisabledInThisBuild => AiVersionReason.ModelNotAsked,
        AdvisoryAiReservationProblem.PaidRequestsDisabledBySettings or AdvisoryAiReservationProblem.AboveRequestCap or
            AdvisoryAiReservationProblem.AboveMonthlyBudget or AdvisoryAiReservationProblem.AmountTooLarge => AiVersionReason.AboveSpendingLimit,
        AdvisoryAiReservationProblem.AboveFirstLiveTestEnvelope => AiVersionReason.TestAllowanceUsed,
        AdvisoryAiReservationProblem.ApprovalOutdated or AdvisoryAiReservationProblem.TariffNotCurrent or
            AdvisoryAiReservationProblem.TariffInvalid => AiVersionReason.ApprovalOutdated,
        _ => AiVersionReason.SpendingPaused,
    };
}

/// <summary>How a finding's page version was read. Stored as its number.</summary>
public enum AiVersionReadMethod
{
    /// <summary>No version was read.</summary>
    None = 0,

    /// <summary>A model pointed at a quote, which code checked against the excerpts sent.</summary>
    ModelQuote = 1,

    /// <summary>Code read it from a release feed (appcast, RSS, Atom, GitHub releases or a JSON version file). No model was asked.</summary>
    ReleaseFeed = 2,

    /// <summary>
    /// FR-AIV-12: Claude found it with a web search and quoted a page its search returned. PC Steward never saw that page, so the
    /// quote is Claude's word; code checked only the page's address, that the app is named, and the version in the quote.
    /// </summary>
    WebSearch = 3,
}

/// <summary>
/// FR-AIV-03/07 (ADR-038 rules 8 and 14–16): one check's result, with the evidence a person can check: the URL asked for, the final
/// URL, the UTC fetch time, the HTTP status, the SHA-256 of the body, the exact quote and the model that read it. It is never
/// actionable: nothing converts it into an update job, a download or a package mapping.
/// </summary>
public sealed record AiVersionFinding(
    string StableProductKey,
    AiVersionVerdict Verdict,
    AiVersionReason Reason,
    string? InstalledVersion,
    string? PageVersion,
    string? Quote,
    AiVersionSourceOrigin? SourceOrigin,
    Uri? RequestedUrl,
    Uri? FinalUrl,
    DateTimeOffset? FetchedAtUtc,
    int? HttpStatus,
    string? PageSha256,
    string? ModelId,
    DateTimeOffset CheckedAtUtc)
{
    /// <summary>How <see cref="PageVersion"/> was read.</summary>
    public AiVersionReadMethod ReadBy { get; init; }

    /// <summary>
    /// Outside review item 5: the output tokens the provider reported for this request (thinking included), when its usage could be
    /// trusted. The host test sizes the output limit from these.
    /// </summary>
    public long? ModelOutputTokens { get; init; }

    /// <summary>ADR-038 rule 16: always false.</summary>
#pragma warning disable CA1822 // Kept as an instance member so every finding answers the question itself.
    public bool IsActionable => false;
#pragma warning restore CA1822

    public static AiVersionFinding UnknownFor(string stableProductKey, AiVersionReason reason, string? installedVersion, DateTimeOffset checkedAtUtc) =>
        new(stableProductKey, AiVersionVerdict.Unknown, reason, installedVersion, null, null, null, null, null, null, null, null, null, checkedAtUtc);
}

/// <summary>FR-AIV-03: the evidence of one fetched page, recorded whether or not a model is asked.</summary>
public sealed record AiVersionPageEvidence(AiVersionSource Source, Uri FinalUrl, DateTimeOffset FetchedAtUtc, int HttpStatus, string Sha256Hex);

/// <summary>
/// FR-AIV-07 (ADR-038 rules 14–15): turns a strictly read answer into a finding. Every decision is made here, in code: the quote must
/// be on the page as sent, the version must be in the quote as a whole token and must parse, pre-releases are refused, and the
/// installed and page versions are compared with <see cref="VersionComparison"/>. Anything in doubt is <see cref="AiVersionVerdict.Unknown"/>.
/// </summary>
public static class AiVersionFindingRules
{
    public static AiVersionFinding Decide(AiVersionLookupRequest request, string? installedVersion, AiVersionPageEvidence page, AiVersionAnswer answer, DateTimeOffset checkedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(answer);
        AiVersionFinding Result(AiVersionVerdict verdict, AiVersionReason reason, string? version = null, string? quote = null) =>
            new(request.StableProductKey, verdict, reason, installedVersion, version, quote, page.Source.Origin, page.Source.Url, page.FinalUrl, page.FetchedAtUtc,
                page.HttpStatus, page.Sha256Hex, request.Model.ModelId, checkedAtUtc);

        switch (answer.Kind)
        {
            case AiVersionAnswerKind.Malformed:
                return Result(AiVersionVerdict.Unknown, AiVersionReason.AnswerMalformed);
            case AiVersionAnswerKind.Unknown:
                return Result(AiVersionVerdict.Unknown, AiVersionReason.ModelSaidUnknown);
        }

        string version = answer.Version!;
        string quote = AiVersionPageText.NormalizeForComparison(answer.Quote);
        string[] holding = quote.Length == 0
            ? []
            : [.. request.Excerpts.Select(AiVersionPageText.NormalizeForComparison).Where(excerpt => excerpt.Contains(quote, StringComparison.Ordinal))];
        if (holding.Length == 0) return Result(AiVersionVerdict.Unknown, AiVersionReason.QuoteNotOnPage);
        if (!ContainsVersionToken(quote, version)) return Result(AiVersionVerdict.Unknown, AiVersionReason.VersionNotInQuote, version, quote);

        // Outside review item 3: the version must be this app's. Its name must come just before the quoted version, inside the
        // excerpt that holds the quote, with no other version between them.
        IReadOnlyList<string> words = AiVersionAppName.DistinctiveWords(request.Input.AppName, request.Input.Publisher);
        if (words.Count == 0) return Result(AiVersionVerdict.Unknown, AiVersionReason.AppNameNotCheckable, version, quote);
        if (!holding.Any(excerpt => QuoteVersionFollowsName(excerpt, quote, version, words)))
            return Result(AiVersionVerdict.Unknown, AiVersionReason.VersionNotNextToAppName, version, quote);

        return Compare(Result, installedVersion, version, quote) with { ReadBy = AiVersionReadMethod.ModelQuote };
    }

    /// <summary>
    /// Outside review item 11 (ADR-038 rule 21): a finding from a release feed that code read, with no model. The feed reader has
    /// already applied the name rule where a feed can list other products.
    /// </summary>
    public static AiVersionFinding DecideFromFeed(string stableProductKey, string? installedVersion, AiVersionPageEvidence page, AiVersionFeedRead feed, DateTimeOffset checkedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stableProductKey);
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(feed);
        AiVersionFinding Result(AiVersionVerdict verdict, AiVersionReason reason, string? version = null, string? quote = null) =>
            new(stableProductKey, verdict, reason, installedVersion, version, quote, page.Source.Origin, page.Source.Url, page.FinalUrl, page.FetchedAtUtc,
                page.HttpStatus, page.Sha256Hex, null, checkedAtUtc) { ReadBy = feed.Version is null ? AiVersionReadMethod.None : AiVersionReadMethod.ReleaseFeed };

        if (feed.Version is null) return Result(AiVersionVerdict.Unknown, AiVersionReason.FeedHasNoStableVersion);
        return Compare(Result, installedVersion, feed.Version, feed.Quote);
    }

    /// <summary>
    /// FR-AIV-12: true when code could compare <paramref name="installedVersion"/> with an answer. When it couldn't, no answer would
    /// help, so nothing is asked or paid for.
    /// </summary>
    public static bool HasComparableVersion(string? installedVersion) =>
        !string.IsNullOrWhiteSpace(installedVersion) && VersionComparison.Compare(new(installedVersion, installedVersion)).Outcome == VersionComparisonOutcome.Equal;

    internal static AiVersionFinding Compare(Func<AiVersionVerdict, AiVersionReason, string?, string?, AiVersionFinding> result, string? installedVersion, string version, string? quote)
    {
        if (string.IsNullOrWhiteSpace(installedVersion)) return result(AiVersionVerdict.Unknown, AiVersionReason.InstalledVersionMissing, version, quote);
        // ADR-038 rule 14: stable versions only, whatever is installed. The shared comparison allows a prerelease candidate when the
        // installed version is itself a prerelease, so the page version is checked on its own first.
        if (VersionComparison.IsPrerelease(version)) return result(AiVersionVerdict.Unknown, AiVersionReason.PrereleaseOnly, version, quote);
        VersionComparisonResult comparison = VersionComparison.Compare(new(installedVersion, version));
        return comparison.Outcome switch
        {
            VersionComparisonOutcome.Newer => result(AiVersionVerdict.NewerVersionFound, AiVersionReason.None, version, quote),
            VersionComparisonOutcome.Equal => result(AiVersionVerdict.MatchesVendorPage, AiVersionReason.None, version, quote),
            VersionComparisonOutcome.Older => result(AiVersionVerdict.Unknown, AiVersionReason.PageVersionOlderThanInstalled, version, quote),
            _ => result(AiVersionVerdict.Unknown, AiVersionReason.VersionNotComparable, version, quote),
        };
    }

    private static bool QuoteVersionFollowsName(string excerpt, string quote, string version, IReadOnlyList<string> words)
    {
        string pattern = @"(?<![0-9A-Za-z.\-])[vV]?" + Regex.Escape(version) + @"(?![0-9A-Za-z]|[.\-][0-9A-Za-z])";
        Match[] inQuote = [.. Regex.Matches(quote, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Cast<Match>()];
        int at = 0;
        while ((at = excerpt.IndexOf(quote, at, StringComparison.Ordinal)) >= 0)
        {
            if (inQuote.Any(match => AiVersionAppName.NameComesJustBefore(excerpt, at + match.Index, words))) return true;
            at++;
        }
        return false;
    }

    /// <summary>True when <paramref name="version"/> appears in <paramref name="quote"/> as a whole token, optionally after a <c>v</c>.</summary>
    public static bool ContainsVersionToken(string quote, string version)
    {
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentNullException.ThrowIfNull(version);
        if (version.Length == 0) return false;
        string pattern = @"(?<![0-9A-Za-z.\-])[vV]?" + Regex.Escape(version) + @"(?![0-9A-Za-z]|[.\-][0-9A-Za-z])";
        return Regex.IsMatch(quote, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}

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
        if (quote.Length == 0 || !request.Excerpts.Any(excerpt => AiVersionPageText.NormalizeForComparison(excerpt).Contains(quote, StringComparison.Ordinal)))
            return Result(AiVersionVerdict.Unknown, AiVersionReason.QuoteNotOnPage);
        if (!ContainsVersionToken(quote, version)) return Result(AiVersionVerdict.Unknown, AiVersionReason.VersionNotInQuote, version, quote);
        if (string.IsNullOrWhiteSpace(installedVersion)) return Result(AiVersionVerdict.Unknown, AiVersionReason.InstalledVersionMissing, version, quote);

        VersionComparisonResult comparison = VersionComparison.Compare(new(installedVersion, version));
        return comparison.Outcome switch
        {
            VersionComparisonOutcome.Newer => Result(AiVersionVerdict.NewerVersionFound, AiVersionReason.None, version, quote),
            VersionComparisonOutcome.Equal => Result(AiVersionVerdict.MatchesVendorPage, AiVersionReason.None, version, quote),
            VersionComparisonOutcome.Older => Result(AiVersionVerdict.Unknown, AiVersionReason.PageVersionOlderThanInstalled, version, quote),
            _ when comparison.Explanation == VersionComparisonExplanation.CandidatePrereleaseDisallowed => Result(AiVersionVerdict.Unknown, AiVersionReason.PrereleaseOnly, version, quote),
            _ => Result(AiVersionVerdict.Unknown, AiVersionReason.VersionNotComparable, version, quote),
        };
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

using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>
/// FR-AIV-03 and FR-AIV-08: where the AI version check keeps the page addresses the owner saved and its findings, with every field
/// of evidence (ADR-038 rule 8). Rows are untrusted on read: a row that doesn't parse, or whose verdict its own versions don't
/// support, is left out.
/// </summary>
public interface IAiVersionLookupStore
{
    /// <summary>Saves the owner's page for an app when the source policy admits it, and returns why not otherwise.</summary>
    Task<AiVersionUrlProblem> SaveOwnerUrlAsync(string stableProductKey, string url, DateTimeOffset savedAtUtc, CancellationToken cancellationToken);

    Task RemoveOwnerUrlAsync(string stableProductKey, CancellationToken cancellationToken);

    /// <summary>The saved pages by app, each one admitted again by the source policy as it is read.</summary>
    Task<IReadOnlyDictionary<string, string>> GetOwnerUrlsAsync(CancellationToken cancellationToken);

    Task SaveFindingsAsync(IReadOnlyList<AiVersionFinding> findings, CancellationToken cancellationToken);

    /// <summary>Each app's newest finding.</summary>
    Task<IReadOnlyList<AiVersionFinding>> GetLatestFindingsAsync(CancellationToken cancellationToken);

    Task ClearFindingsAsync(CancellationToken cancellationToken);

    /// <summary>FR-AIV-09: saves the WinGet comparison run's scored results, kept apart from findings.</summary>
    Task SaveShadowResultsAsync(IReadOnlyList<AiVersionShadowResult> results, CancellationToken cancellationToken);

    /// <summary>FR-AIV-09: each app's newest WinGet comparison result.</summary>
    Task<IReadOnlyList<AiVersionShadowResult>> GetLatestShadowResultsAsync(CancellationToken cancellationToken);
}

/// <summary>The checks a stored finding must pass when it is read back, kept pure so they are tested without a database.</summary>
public static class AiVersionStoredFindings
{
    /// <summary>
    /// True when a row read back may be shown. A verdict other than Unknown must carry its page evidence, and the installed and page
    /// versions must still compare the way the verdict says, so an edited row can't claim a newer version or a match.
    /// </summary>
    public static bool IsConsistent(AiVersionFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (!Enum.IsDefined(finding.Verdict) || !Enum.IsDefined(finding.Reason) || !Enum.IsDefined(finding.ReadBy)) return false;
        if (finding.SourceOrigin is { } origin && !Enum.IsDefined(origin)) return false;
        if (finding.PageSha256 is { } sha && (sha.Length != 64 || !sha.All(Uri.IsHexDigit))) return false;
        if (finding.RequestedUrl is { } requested && !IsHttps(requested)) return false;
        if (finding.FinalUrl is { } final && !IsHttps(final)) return false;
        if (finding.Verdict == AiVersionVerdict.Unknown) return true;
        // A page a web search returned was never opened by PC Steward, so it has no hash; the search origin and read method go together.
        bool search = finding.ReadBy == AiVersionReadMethod.WebSearch;
        if (finding.Reason != AiVersionReason.None || finding.ReadBy == AiVersionReadMethod.None || finding.SourceOrigin is null || finding.RequestedUrl is null ||
            finding.FinalUrl is null || finding.FetchedAtUtc is null || finding.PageSha256 is null != search || string.IsNullOrWhiteSpace(finding.PageVersion) ||
            finding.SourceOrigin == AiVersionSourceOrigin.WebSearch != search || VersionComparison.IsPrerelease(finding.PageVersion))
            return false;
        if (finding.ReadBy is AiVersionReadMethod.ModelQuote or AiVersionReadMethod.WebSearch && (string.IsNullOrWhiteSpace(finding.ModelId) || string.IsNullOrWhiteSpace(finding.Quote) ||
            !AiVersionFindingRules.ContainsVersionToken(finding.Quote, finding.PageVersion)))
            return false;
        VersionComparisonOutcome outcome = VersionComparison.Compare(new(finding.InstalledVersion, finding.PageVersion)).Outcome;
        return finding.Verdict switch
        {
            AiVersionVerdict.NewerVersionFound => outcome == VersionComparisonOutcome.Newer,
            AiVersionVerdict.MatchesVendorPage => outcome == VersionComparisonOutcome.Equal,
            _ => false,
        };
    }

    private static bool IsHttps(Uri url) => url.IsAbsoluteUri && string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
}

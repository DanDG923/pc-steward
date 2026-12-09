namespace PCSteward.Domain;

/// <summary>What one AI page-check finding may do on the Cyber Essentials page (ADR-038 rule 16, outside review items 1 and 2).</summary>
public enum AiVersionCeEffect
{
    /// <summary>Nothing changes: the app stays "No update source", which is Confirm, never a pass.</summary>
    None = 0,

    /// <summary>
    /// The page shows the installed version. Still Confirm, never a pass: the page was chosen by the app's own installer (or saved by
    /// the owner), so a match is weak evidence. The report says what the match was against.
    /// </summary>
    ConfirmMatchesDeclaredPage = 1,

    /// <summary>
    /// The page shows a newer version. Confirm: age unknown. The page gives no release date PC Steward trusts, so the 14-day clock
    /// never starts from it: never "within 14 days", never a pass, and never overdue on this finding alone.
    /// </summary>
    ConfirmNewerAgeUnknown = 2,
}

/// <summary>
/// ADR-038 rule 16 as amended by the outside review (2026-12-08): an AI page-check finding can only ever keep an app at Confirm. No
/// finding is a pass, none starts a first-seen clock, and none is a fail by itself. The words follow the Cyber Essentials page's own
/// ("Confirm: age unknown").
/// </summary>
public static class AiVersionCeRules
{
    public const string AgeUnknownText = "Confirm: age unknown";

    public static AiVersionCeEffect EffectOf(AiVersionFinding? finding) => finding?.Verdict switch
    {
        AiVersionVerdict.NewerVersionFound => AiVersionCeEffect.ConfirmNewerAgeUnknown,
        AiVersionVerdict.MatchesVendorPage => AiVersionCeEffect.ConfirmMatchesDeclaredPage,
        _ => AiVersionCeEffect.None,
    };

    /// <summary>
    /// The evidence-report line for a finding with an effect, or null. A match names who chose the page: "a page the app itself
    /// declared" for the installer's own URLs, "the page you saved" for the owner's.
    /// </summary>
    public static string? ReportLine(string appName, AiVersionFinding finding)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);
        ArgumentNullException.ThrowIfNull(finding);
        string host = finding.FinalUrl?.Host ?? finding.RequestedUrl?.Host ?? "the page";
        string read = finding.ReadBy == AiVersionReadMethod.ReleaseFeed ? "read from its release feed" : "read by AI from a quote on the page";
        string day = finding.FetchedAtUtc is { } at ? at.UtcDateTime.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : "an unknown date";
        string page = finding.SourceOrigin == AiVersionSourceOrigin.OwnerSaved ? "the page you saved" : "a page the app itself declared";
        return EffectOf(finding) switch
        {
            AiVersionCeEffect.ConfirmMatchesDeclaredPage =>
                $"{appName} {finding.InstalledVersion} matches {page} ({host}, {read}, {day}). Confirm: this isn't proof it's the latest.",
            AiVersionCeEffect.ConfirmNewerAgeUnknown =>
                $"{appName}: {page} ({host}, {read}, {day}) shows {finding.PageVersion}; {finding.InstalledVersion} is installed. {AgeUnknownText}.",
            _ => null,
        };
    }
}

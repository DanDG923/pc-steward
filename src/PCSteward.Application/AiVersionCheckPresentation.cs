using System.Globalization;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>One app the owner is about to send, as the preview shows it before it is expanded to its exact bytes (outside review item 13).</summary>
public sealed record AiVersionPreviewRow(string StableProductKey, string AppName, string Page, string Detail, string WorstCase);

/// <summary>One app that will not be sent, and why, in plain words.</summary>
public sealed record AiVersionNotSentRow(string AppName, string Why);

/// <summary>FR-AIV-08 (ADR-038 rule 17): the whole preview the owner approves, in words.</summary>
public sealed record AiVersionPreviewView(string Heading, string Cost, string Coverage, IReadOnlyList<AiVersionPreviewRow> ToSend, IReadOnlyList<AiVersionNotSentRow> NotSent, bool CanSend)
{
    /// <summary>ADR-028 "Provider storage disclosure": how long the provider keeps what is sent; null when nothing will be sent.</summary>
    public string? Storage { get; init; }
}

/// <summary>One app's result after a run, with the evidence it rests on.</summary>
public sealed record AiVersionResultRow(string AppName, string Result, string? Evidence, AiVersionCeEffect Effect);

/// <summary>
/// FR-AIV-08 to FR-AIV-10: the words the AI check's page shows. Pure: the desktop page only lays these out. Nothing here can start a
/// fetch or a request; approving the preview is the desktop's single action, and it sends exactly the plan's bytes.
/// </summary>
public static class AiVersionCheckPresentation
{
    public const string Title = "Check apps with AI";

    public const string Description =
        "For apps no update source knows, PC Steward can read one page the app itself names (or one you save) and ask Claude what version it shows. " +
        "PC Steward compares the versions itself. A result is a guide only: it never offers an update and never passes a Cyber Essentials check.";

    public const string SendLabel = "Send these to Claude";

    public const string NothingToSend = "Nothing needs Claude: every app below was settled without it, or has no page PC Steward may read.";

    /// <summary>Plain words for why an app ended as Unknown. Every reason has words (a test checks the switch covers them all).</summary>
    public static string ReasonText(AiVersionReason reason) => reason switch
    {
        AiVersionReason.None => "Checked.",
        AiVersionReason.NoSource => "The app names no web page, and you haven't saved one.",
        AiVersionReason.SourceRefused => "Its page isn't one PC Steward may read (it must be https on a public web address).",
        AiVersionReason.FetchFailed => "Its page couldn't be read.",
        AiVersionReason.ContentNotText => "Its page isn't a web page or text.",
        AiVersionReason.PageTooLarge => "Its page is too large to read.",
        AiVersionReason.PageHasTextAimedAtAi => "Its page has text aimed at AI, so it wasn't sent.",
        AiVersionReason.NoVersionOnPage => "Its page shows no version number.",
        AiVersionReason.RequestNotBuilt => "Its page couldn't be cut down to a request within your limits.",
        AiVersionReason.OverRunCap => "Not checked: over this run's cap.",
        AiVersionReason.ModelNotAsked => "Not sent.",
        AiVersionReason.ModelCallFailed => "Claude couldn't be reached, or the request failed.",
        AiVersionReason.ModelSaidUnknown => "Claude couldn't tell from the page.",
        AiVersionReason.AnswerMalformed => "Claude's answer didn't follow the rules, so it was ignored.",
        AiVersionReason.OutputLimitReached => "Claude used its whole output limit (thinking included) before it answered, so nothing was found.",
        AiVersionReason.QuoteNotOnPage => "Claude quoted text that isn't on the page, so it was ignored.",
        AiVersionReason.VersionNotInQuote => "The version Claude gave isn't in its quote, so it was ignored.",
        AiVersionReason.PrereleaseOnly => "The page only shows a test (beta or preview) version.",
        AiVersionReason.VersionNotComparable => "The versions can't be compared.",
        AiVersionReason.PageVersionOlderThanInstalled => "The page shows an older version than the one installed.",
        AiVersionReason.InstalledVersionMissing => "Windows doesn't record which version is installed.",
        AiVersionReason.NotEligible => "An update source already knows this app.",
        AiVersionReason.VersionNotNextToAppName => "The version on the page isn't next to this app's name, so it may be another product's.",
        AiVersionReason.AppNameNotCheckable => "The app's name is too general to find on the page.",
        AiVersionReason.FeedHasNoStableVersion => "Its release feed lists no finished (stable) version.",
        _ => "Unknown.",
    };

    /// <summary>Where the page comes from, in words.</summary>
    public static string OriginText(AiVersionSourceOrigin origin) => origin switch
    {
        AiVersionSourceOrigin.OwnerSaved => "the page you saved",
        AiVersionSourceOrigin.AppUpdateInfoUrl => "the app's own update page",
        AiVersionSourceOrigin.AppInfoAboutUrl => "the app's own about page",
        _ => "a page",
    };

    /// <summary>The preview, for apps by key (names are the inventory's, shown to the owner; the request carries the redacted name).</summary>
    public static AiVersionPreviewView Preview(AiVersionRunPreview preview, AiVersionSourceCoverage coverage, IReadOnlyDictionary<string, string> appNames)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(coverage);
        ArgumentNullException.ThrowIfNull(appNames);
        string Name(string key) => appNames.TryGetValue(key, out string? name) && !string.IsNullOrWhiteSpace(name) ? name : "An app";

        List<AiVersionPreviewRow> toSend = [];
        foreach (AiVersionPreviewLine line in preview.Summary)
        {
            string page = $"{line.PageHost}, {OriginText(line.Origin)}" + (line.QueryRemoved ? " (the part after \"?\" was left off)" : string.Empty);
            string detail = $"Sent as \"{line.AppNameAsSent}\" with {Count(line.ExcerptCount, "short extract", "short extracts")} from the page ({Bytes(line.BodyBytes)}).";
            toSend.Add(new(line.StableProductKey, Name(line.StableProductKey), page, detail, "Up to " + line.WorstCase.ToDollarString()));
        }
        List<AiVersionNotSentRow> notSent = [.. preview.SettledWithoutModel
            .Where(finding => finding.Verdict == AiVersionVerdict.Unknown)
            .Select(finding => new AiVersionNotSentRow(Name(finding.StableProductKey), ReasonText(finding.Reason)))
            .OrderBy(row => row.AppName, StringComparer.CurrentCultureIgnoreCase)];
        int fromFeeds = preview.SettledWithoutModel.Count(finding => finding.Verdict != AiVersionVerdict.Unknown);

        string heading = toSend.Count == 0
            ? NothingToSend
            : $"{Count(toSend.Count, "app", "apps")} will be sent to {preview.Model.ModelId}." + (fromFeeds == 0 ? string.Empty : $" {Count(fromFeeds, "app was", "apps were")} read from a release feed without AI.");
        string cost = $"Worst case for this run: {preview.Plan.WorstCase.ToDollarString()} of your {preview.Plan.Cap.ToDollarString()} cap. Each request is reserved from your AI spending limits before it is sent.";
        string coverageText = $"Of {Count(coverage.Apps, "app", "apps")} no update source knows, {coverage.WithPage} {(coverage.WithPage == 1 ? "has" : "have")} a page PC Steward may read " +
            $"({coverage.DeclaredUsable} named by the app itself, {coverage.OwnerSaved} you saved).";
        return new(heading, cost, coverageText, toSend, notSent, toSend.Count != 0)
        {
            Storage = toSend.Count != 0 && AdvisoryAiProviders.Find(preview.Model.Provider) is { } provider ? AdvisoryAiExplainText.Retention(provider) : null,
        };
    }

    /// <summary>The results of a run, one row per app, newest finding each.</summary>
    public static IReadOnlyList<AiVersionResultRow> Results(IReadOnlyList<AiVersionFinding> findings, IReadOnlyDictionary<string, string> appNames)
    {
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(appNames);
        List<AiVersionResultRow> rows = [];
        foreach (AiVersionFinding finding in findings)
        {
            string name = appNames.TryGetValue(finding.StableProductKey, out string? known) && !string.IsNullOrWhiteSpace(known) ? known : "An app";
            AiVersionCeEffect effect = AiVersionCeRules.EffectOf(finding);
            string result = effect switch
            {
                AiVersionCeEffect.ConfirmNewerAgeUnknown => $"The page shows {finding.PageVersion}; {finding.InstalledVersion} is installed. Check the maker's site and update it yourself.",
                AiVersionCeEffect.ConfirmMatchesDeclaredPage => $"The page shows {finding.PageVersion}, the version installed. That isn't proof it's the latest.",
                _ => ReasonText(finding.Reason),
            };
            rows.Add(new(name, result, Evidence(finding), effect));
        }
        return [.. rows.OrderByDescending(row => row.Effect == AiVersionCeEffect.ConfirmNewerAgeUnknown).ThenBy(row => row.AppName, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static string? Evidence(AiVersionFinding finding)
    {
        // ADR-038 "First use": the owner records how much of the output limit high effort used, thinking included, also when the
        // reply ran out or was refused and the finding is Unknown.
        string? tokens = finding.ModelOutputTokens is long used and >= 0
            ? Count(used > int.MaxValue ? int.MaxValue : (int)used, "output token", "output tokens") + " used, thinking included."
            : null;
        if (finding.FinalUrl is not { } url || finding.FetchedAtUtc is not { } fetched) return tokens;
        string day = fetched.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        string how = finding.ReadBy switch
        {
            AiVersionReadMethod.ModelQuote when finding.Quote is { Length: > 0 } quote => $"Claude quoted \"{quote}\"",
            AiVersionReadMethod.ReleaseFeed => "read from its release feed",
            _ => "page read",
        };
        string origin = finding.SourceOrigin is { } source ? OriginText(source) : "a page";
        string evidence = $"{url.Host} ({origin}), {day}: {how}.";
        return tokens is null ? evidence : evidence + " " + tokens;
    }

    private static string Count(int count, string one, string many) => count.ToString(CultureInfo.CurrentCulture) + " " + (count == 1 ? one : many);

    private static string Bytes(int bytes) => bytes < 1024
        ? bytes.ToString(CultureInfo.CurrentCulture) + " bytes"
        : (bytes / 1024.0).ToString("0.#", CultureInfo.CurrentCulture) + " KB";
}

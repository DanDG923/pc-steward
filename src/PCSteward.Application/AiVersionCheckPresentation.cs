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

/// <summary>FR-AIV-09: one app in the WinGet comparison: what the page said beside what WinGet has.</summary>
public sealed record AiVersionComparisonRow(string AppName, string Result, string Detail, AiVersionShadowOutcome Outcome);

/// <summary>FR-AIV-09: the WinGet comparison's score in words, and its apps, disagreements first.</summary>
public sealed record AiVersionComparisonView(string Coverage, string? Summary, IReadOnlyList<AiVersionComparisonRow> Rows);

/// <summary>
/// FR-AIV-08 to FR-AIV-10: the words the AI check's page shows. Pure: the desktop page only lays these out. Nothing here can start a
/// fetch or a request; approving the preview is the desktop's single action, and it sends exactly the plan's bytes.
/// </summary>
public static class AiVersionCheckPresentation
{
    public const string Title = "Check apps with AI";

    public const string Description =
        "For apps no update source knows, Claude can search the web for each app's latest version, and PC Steward says whether a new one is available. " +
        "No web page opens. Claude can be wrong, so a result is a guide only: it never installs or offers an update and never passes a Cyber Essentials check.";

    public const string SendLabel = "Send these to Claude";

    public const string NothingToSend = "Nothing needs Claude: every app below was settled without it.";

    /// <summary>Plain words for why an app ended as Unknown. Every reason has words (a test checks the switch covers them all).</summary>
    public static string ReasonText(AiVersionReason reason) => reason switch
    {
        AiVersionReason.None => "Checked.",
        AiVersionReason.NoSource => "It had no web page to read.",
        AiVersionReason.SourceRefused => "The page you saved isn't one PC Steward may read (it must be https on a public web address).",
        AiVersionReason.FetchFailed => "Its page couldn't be read.",
        AiVersionReason.ContentNotText => "Its page isn't a web page or text.",
        AiVersionReason.PageTooLarge => "Its page is too large to read.",
        AiVersionReason.PageHasTextAimedAtAi => "Its page has text aimed at AI, so it wasn't sent.",
        AiVersionReason.NoVersionOnPage => "Its page shows no version number.",
        AiVersionReason.RequestNotBuilt => "PC Steward couldn't build a request for it within its limits.",
        AiVersionReason.OverRunCap => "Not checked: this run reached its limit. Run the check again to continue with it.",
        AiVersionReason.ModelNotAsked => "Not sent: the check stopped before this app.",
        AiVersionReason.SpendingPaused => "Not sent: paid AI requests are paused. Settings says why.",
        AiVersionReason.AboveSpendingLimit => "Not sent: it could cost more than one of your AI spending limits in Settings.",
        AiVersionReason.TestAllowanceUsed => "Not sent: it could take the test over its fixed total.",
        AiVersionReason.ApprovalOutdated => "Not sent: your AI connection, settings or prices changed after you approved it. Prepare the check again.",
        AiVersionReason.KeyNotRead => "Not sent: PC Steward couldn't read a saved AI key. Check it in Settings.",
        AiVersionReason.ModelCallFailed => "Claude couldn't be reached, or the request failed.",
        AiVersionReason.ModelSaidUnknown => "Claude couldn't find a clear answer.",
        AiVersionReason.AnswerMalformed => "Claude's answer didn't follow the rules, so it was ignored.",
        AiVersionReason.OutputLimitReached => "Claude used its whole output limit (thinking included) before it answered, so nothing was found.",
        AiVersionReason.QuoteNotOnPage => "Claude quoted text that isn't on the page, so it was ignored.",
        AiVersionReason.VersionNotInQuote => "The version Claude gave isn't in its quote, so it was ignored.",
        AiVersionReason.PrereleaseOnly => "Only a test (beta or preview) version was found.",
        AiVersionReason.VersionNotComparable => "The versions can't be compared.",
        AiVersionReason.PageVersionOlderThanInstalled => "The version found is older than the one installed.",
        AiVersionReason.InstalledVersionMissing => "Windows doesn't record which version is installed.",
        AiVersionReason.NotEligible => "An update source already knows this app.",
        AiVersionReason.VersionNotNextToAppName => "The version on the page isn't next to this app's name, so it may be another product's.",
        AiVersionReason.AppNameNotCheckable => "The app's name is too general to match to a page.",
        AiVersionReason.SearchFoundNothing => "Claude's web search found no page.",
        AiVersionReason.SourceNotInSearch => "Claude named a page its search didn't return, or one that can't be used, so its answer was ignored.",
        AiVersionReason.SearchPageNotAboutApp => "The page Claude found doesn't name this app, so it may be another product's.",
        AiVersionReason.FeedHasNoStableVersion => "Its release feed lists no finished (stable) version.",
        _ => "Unknown.",
    };

    /// <summary>Where the page comes from, in words.</summary>
    public static string OriginText(AiVersionSourceOrigin origin) => origin switch
    {
        AiVersionSourceOrigin.OwnerSaved => "the page you saved",
        AiVersionSourceOrigin.AppUpdateInfoUrl => "the app's own update page",
        AiVersionSourceOrigin.AppInfoAboutUrl => "the app's own about page",
        AiVersionSourceOrigin.WebSearch => "found by Claude's web search",
        _ => "a page",
    };

    /// <summary>The preview, for apps by key (names are the inventory's, shown to the owner; the request carries the redacted name).</summary>
    public static AiVersionPreviewView Preview(AiVersionRunPreview preview, AiVersionSourceCoverage coverage, IReadOnlyDictionary<string, string> appNames)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(coverage);
        return Preview(preview, CoverageText(coverage), appNames);
    }

    /// <summary>How many apps the check covers, and which kinds are left out.</summary>
    public static string CoverageText(AiVersionSourceCoverage coverage)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        return $"{Count(coverage.Apps, "app has", "apps have")} no update source. " +
            (coverage.OwnerSaved == 0 ? string.Empty : $"For {coverage.OwnerSaved} of them PC Steward reads the page you saved instead of searching. ") +
            "Microsoft Store apps, parts of Windows and Steam games are left out, because the Store, Windows and Steam update them.";
    }

    private static AiVersionPreviewView Preview(AiVersionRunPreview preview, string coverageText, IReadOnlyDictionary<string, string> appNames)
    {
        ArgumentNullException.ThrowIfNull(appNames);
        string Name(string key) => appNames.TryGetValue(key, out string? name) && !string.IsNullOrWhiteSpace(name) ? name : "An app";

        List<AiVersionPreviewRow> toSend = [];
        foreach (AiVersionPreviewLine line in preview.Summary)
        {
            if (line.Origin == AiVersionSourceOrigin.WebSearch)
            {
                int copies = preview.SameSearch.GetValueOrDefault(line.StableProductKey, []).Count;
                string sent = $"Sent as \"{line.AppNameAsSent}\", with its publisher when known" + (line.PageHost.Length == 0 ? "." : $" and the app's own website ({line.PageHost}).") +
                    " These words go into web searches run by Anthropic. The version you have isn't sent." +
                    (copies == 0 ? string.Empty : $" The answer also covers {Count(copies, "other copy", "other copies")} on this PC.");
                toSend.Add(new(line.StableProductKey, Name(line.StableProductKey), "Web search", sent, "Up to " + line.WorstCase.ToDollarString()));
                continue;
            }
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
        string cost = $"This run stops before it could cost more than {preview.Plan.WorstCase.ToDollarString()}. Each request is reserved from your AI spending limits before it is sent.";
        if (preview.Plan.Included.Any(planned => planned.Request.IsSearch))
            cost += $" An app costs at most {new MicroUsd(preview.Plan.Included.Max(planned => planned.WorstCase.Value)).ToDollarString()}, and usually far less. " +
                $"That includes up to {AiVersionSearchTerms.MaximumSearches} web searches at {AdvisoryAiCost.WebSearchFee.ToDollarString()} each.";
        return new(heading, cost, coverageText, toSend, notSent, toSend.Count != 0)
        {
            Storage = toSend.Count != 0 && AdvisoryAiProviders.Find(preview.Model.Provider) is { } provider ? AdvisoryAiExplainText.Retention(provider) : null,
        };
    }

    /// <summary>
    /// What a finished run says at the top of the section: the newer versions found and, when a request that was ready never left the
    /// PC, how many and why, so "nothing found" is never said of an app that wasn't asked about.
    /// </summary>
    public static string RunSummary(IReadOnlyList<AiVersionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        int newer = findings.Count(finding => AiVersionCeRules.EffectOf(finding) == AiVersionCeEffect.ConfirmNewerAgeUnknown);
        // Only a request that was ready carries its model.
        AiVersionFinding[] ready = [.. findings.Where(finding => finding.ModelId is not null)];
        AiVersionFinding[] unsent = [.. ready.Where(finding => AiVersionReasons.WasNotAsked(finding.Reason))];
        int current = findings.Count(finding => AiVersionCeRules.EffectOf(finding) == AiVersionCeEffect.ConfirmMatchesDeclaredPage);
        string found = $"New version available for {Count(newer, "app", "apps")}, {current} up to date, couldn't tell for {findings.Count - newer - current}.";
        if (unsent.Length == 0) return "Check finished. " + found;
        string why = ReasonText(unsent.GroupBy(finding => finding.Reason).OrderByDescending(group => group.Count()).ThenBy(group => group.Key).First().Key);
        return unsent.Length == ready.Length
            ? $"Nothing was sent to Claude. {why}" + (newer == 0 ? string.Empty : " " + found)
            : $"Check finished, but {unsent.Length} of {Count(ready.Length, "app", "apps")} never reached Claude. {why} {found}";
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
                AiVersionCeEffect.ConfirmNewerAgeUnknown => $"{finding.PageVersion} is available. You have {finding.InstalledVersion}.",
                AiVersionCeEffect.ConfirmMatchesDeclaredPage => $"You have {finding.InstalledVersion}, the latest version found.",
                _ => ReasonText(finding.Reason),
            };
            rows.Add(new(name, result, Evidence(finding), effect));
        }
        return [.. rows.OrderByDescending(row => row.Effect == AiVersionCeEffect.ConfirmNewerAgeUnknown).ThenBy(row => row.AppName, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The three things a result can say, in the owner's words (request 2026-12-22: "state if a new version is available").</summary>
    public static string ResultLabel(AiVersionCeEffect effect) => effect switch
    {
        AiVersionCeEffect.ConfirmNewerAgeUnknown => "New version available",
        AiVersionCeEffect.ConfirmMatchesDeclaredPage => "Up to date",
        _ => "Couldn't tell",
    };

    public const string ComparisonTitle = "How accurate is it?";

    public const string ComparisonDescription =
        "PC Steward can run the same check on apps WinGet already knows and count how often Claude and WinGet agree. It's a test of the check, not a result for those apps: " +
        "nothing changes how they're updated. Apps WinGet knows tend to be easier to find, so expect it to do worse on apps no update source knows.";

    /// <summary>FR-AIV-09: the comparison's preview: the same words as a check's, over the comparison's own apps.</summary>
    public static AiVersionPreviewView ComparisonPreview(AiVersionRunPreview preview, AiVersionComparisonState comparison)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(comparison);
        return Preview(preview, ComparisonCoverage(comparison), comparison.AppNames);
    }

    /// <summary>FR-AIV-09: the comparison's score and apps. The summary is null until something has been compared.</summary>
    public static AiVersionComparisonView Comparison(AiVersionComparisonState comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        AiVersionShadowScore score = AiVersionShadowResult.ScoreOf(comparison.Results);
        int withoutAi = comparison.Results.Count(result => result.Outcome != AiVersionShadowOutcome.Unknown && result.ModelId is null);
        string? summary = score.Total == 0
            ? null
            : $"{Count(score.Total, "app", "apps")} compared: {score.Agrees} agreed with WinGet, {score.Disagrees} disagreed, {score.Unknown} unknown." +
              (score.AgreementPercent is int percent ? $" When the check named a version, it agreed {percent}% of the time." : string.Empty) +
              (withoutAi == 0 ? string.Empty : $" {Count(withoutAi, "version was", "versions were")} read from a release feed without AI.");
        IReadOnlyList<AiVersionComparisonRow> rows = [.. comparison.Results
            .Select(result => new AiVersionComparisonRow(
                comparison.AppNames.TryGetValue(result.StableProductKey, out string? name) && !string.IsNullOrWhiteSpace(name) ? name : "An app no longer in the comparison",
                ComparisonResult(result), ComparisonDetail(result), result.Outcome))
            .OrderBy(row => row.Outcome switch { AiVersionShadowOutcome.Disagrees => 0, AiVersionShadowOutcome.Unknown => 1, _ => 2 })
            .ThenBy(row => row.AppName, StringComparer.CurrentCultureIgnoreCase)];
        return new(ComparisonCoverage(comparison), summary, rows);
    }

    private static string ComparisonCoverage(AiVersionComparisonState comparison) =>
        $"WinGet gives the latest version of {Count(comparison.WingetApps, "app", "apps")} here; {comparison.Apps.Count} can be compared. " +
        $"One run compares up to {AiVersionRunSettings.Comparison.MaximumApps}, starting with those not compared yet.";

    private static string ComparisonResult(AiVersionShadowResult result) => result.Outcome switch
    {
        AiVersionShadowOutcome.Agrees => $"The check found {result.PageVersion}; WinGet had {result.WingetVersion}.",
        AiVersionShadowOutcome.Disagrees => $"The check found {result.PageVersion}; WinGet had {result.WingetVersion}. WinGet can be behind too, so this doesn't say which was right.",
        _ => $"{ReasonText(result.Reason)} WinGet had {result.WingetVersion}.",
    };

    private static string ComparisonDetail(AiVersionShadowResult result)
    {
        string day = result.CheckedAtUtc.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture) + ".";
        if (Tokens(result.OutputTokens) is { } tokens) return day + " " + tokens;
        return result.Outcome != AiVersionShadowOutcome.Unknown && result.ModelId is null ? day + " Read from its release feed, without AI." : day;
    }

    /// <summary>
    /// ADR-038 "First use": the owner records how much of the output limit high effort used, thinking included, also when the reply
    /// ran out or was refused and the result is Unknown.
    /// </summary>
    private static string? Tokens(long? outputTokens) => outputTokens is long used and >= 0
        ? Count(used > int.MaxValue ? int.MaxValue : (int)used, "output token", "output tokens") + " used, thinking included."
        : null;

    private static string? Evidence(AiVersionFinding finding)
    {
        string? tokens = Tokens(finding.ModelOutputTokens);
        if (finding.FinalUrl is not { } url || finding.FetchedAtUtc is not { } fetched) return tokens;
        string day = fetched.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        string how = finding.ReadBy switch
        {
            AiVersionReadMethod.ModelQuote or AiVersionReadMethod.WebSearch when finding.Quote is { Length: > 0 } quote => $"Claude quoted \"{quote}\"",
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

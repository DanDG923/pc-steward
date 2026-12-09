using System.Globalization;
using System.Net;
using System.Text;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>One saved settings fix (ADR-037 review item 3): when, which fix, what the fresh check said, and the values the helper read before and after.</summary>
public sealed record CeFixLogEntry(DateTimeOffset AtUtc, CeFixId Fix, CeFixVerdict Verdict, IReadOnlyList<long?>? Before = null, IReadOnlyList<long?>? After = null);

/// <summary>Everything a report is built from. All values are as PC Steward read them; nothing is looked up again.</summary>
public sealed record CeEvidenceInput(
    string DeviceName,
    string AppVersion,
    CeWindowsFacts? Windows,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<CeCheckResult> Results,
    IReadOnlyList<CeOutstandingUpdate>? OutstandingUpdates,
    IReadOnlyList<CeFixLogEntry> Fixes,
    IReadOnlyList<CeInstalledApp>? InstalledApps = null,
    CeScanReconciliation? Scan = null,
    CeAppCoverage? AppCoverage = null,
    IReadOnlyList<AiVersionFinding>? AiVersionFindings = null);

/// <summary>The finished report: a suggested file name and one self-contained HTML document.</summary>
public sealed record CeEvidenceReport(string SuggestedFileName, string Html);

/// <summary>
/// FR-CE-06: the dated evidence report. One self-contained HTML page (no script, no external file, no network) that the owner can
/// keep, print to PDF or give an assessor: when and on which PC the check ran, every check under its control with its result,
/// finding and the requirement it answers, the 14-day update clock, settings fixes saved on this PC as the fresh check
/// confirmed them, and a space for the owner to confirm what PC Steward can't decide. Every value is HTML-encoded.
/// </summary>
public static class CeEvidenceReportBuilder
{
    public const string ExportLabel = "Export evidence report";
    public const string ExportHelp = "Save a dated report of this check as a web page you can print to PDF or give an assessor.";
    public const string PreviewTitle = "Export evidence report";

    public const string PreviewWarning =
        "The report includes this PC's name, its local account names, the names of apps waiting for updates, out of support or with no update source, and the folders where portable programs were found. Share it only with people who need it, such as your assessor.";

    public const string PreviewBody =
        "PC Steward saves the results of the check shown on this page as a web page. You can open it in any browser and print it to PDF. Nothing is sent anywhere.";

    /// <summary>What Cyber Essentials asks, in plain words, for each check (paraphrased from v3.3; not the official wording).</summary>
    public static string Requirement(CeCheckId id) => id switch
    {
        CeCheckId.FirewallOn => "Every device has a firewall turned on.",
        CeCheckId.FirewallBlocksInbound => "The firewall blocks inbound connections unless they are needed and approved.",
        CeCheckId.AutoPlayOff => "Software doesn't run by itself from removable media (auto-run is disabled).",
        CeCheckId.BuiltInAccountsOff => "Guest and unnecessary accounts are removed or disabled.",
        CeCheckId.LocalAccountsNeeded => "Every user account is still needed.",
        CeCheckId.UnlockCredentialLength => "A PIN or password used only to unlock a device is at least 6 characters long.",
        CeCheckId.UnlockLockout => "Device unlocking is protected against guessing: locked after no more than 10 attempts, or throttled.",
        CeCheckId.WindowsSupported => "The operating system is licensed and still gets security updates.",
        CeCheckId.WindowsAutomaticUpdates => "Updates are installed automatically where possible.",
        CeCheckId.WindowsUpdatesInstalled => "Operating system updates rated critical or high risk, or with no rating, are installed within 14 days of release.",
        CeCheckId.AppUpdatesInstalled => "High and critical updates (and any without a stated severity) are installed within 14 days of release.",
        CeCheckId.UnsupportedSoftwareRemoved => "Software that no longer gets security updates is removed.",
        CeCheckId.DailyAccountNotAdministrator => "Administrator accounts are used only for administration, not for email and web browsing.",
        CeCheckId.UacOn => "Administrative actions need explicit approval.",
        CeCheckId.OnlineServicesMfa => "Multi-factor authentication is on for every cloud service that offers it.",
        CeCheckId.MalwareProtectionOn => "Anti-malware is on and kept up to date, or only approved apps can run.",
        CeCheckId.WebProtectionOn => "Connections to known malicious websites are blocked.",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    /// <summary>
    /// What a report can't vouch for, stated in every report so nobody reads it as covering more than PC Steward looked at.
    /// </summary>
    public static IReadOnlyList<string> NotCovered { get; } =
    [
        "Apps installed only for another account whose apps PC Steward couldn't read (named under \"Where PC Steward looked\"). Windows lets only that account, or an administrator, read them.",
        "Portable programs outside the folders searched, programs in files kept only online (such as OneDrive files not on this PC), and runtimes bundled inside another app's folder.",
        "Apps that neither WinGet nor Chocolatey knows (shown as \"No update source\"). Their updates aren't tracked by the 14-day clock.",
        "Drivers and firmware (including BIOS or UEFI).",
        "Windows updates that Windows Update doesn't list on this PC, for example ones a managed update server hasn't approved.",
        "Vulnerability severity. No severity feed is used: every app update is held to 14 days, counted from its release date where WinGet gives one, otherwise from when PC Steward first saw it, which can be later than its release. An app that skipped versions is counted from the release PC Steward first saw, not the oldest one it missed.",
        $"Software out of support but missing from PC Steward's list ({CeEndOfLifeCatalog.Entries.Count} entries, checked on {CeEndOfLifeCatalog.CheckedOn.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}).",
        "Other devices, network equipment, boundary firewalls and online services, which Cyber Essentials also covers.",
    ];

    public static CeEvidenceReport Build(CeEvidenceInput input, CultureInfo culture, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(zone);
        CeReadinessPresentation readiness = CeReadinessPresenter.Build(input.Results);
        string checkedAt = Local(input.CheckedAtUtc, culture, zone);
        StringBuilder html = new();
        html.Append("<!DOCTYPE html>\n<html lang=\"en-GB\">\n<head>\n<meta charset=\"utf-8\">\n");
        html.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">\n");
        html.Append("<title>").Append(E($"Cyber Essentials self-check: {input.DeviceName}, {checkedAt}")).Append("</title>\n<style>\n").Append(Style).Append("</style>\n</head>\n<body>\n");

        html.Append("<h1>Cyber Essentials self-check</h1>\n");
        html.Append("<p class=\"lead\">").Append(E(CeReadinessPresenter.Disclaimer)).Append("</p>\n");
        if (input.Scan is { } compared)
            html.Append("<p class=\"lead\"><strong>Compared with a vulnerability scan.</strong> ").Append(E(compared.SourceLine(culture))).Append("</p>\n");
        else
            html.Append("<p class=\"lead\"><strong>").Append(E(CeReadinessPresenter.CoverageDisclaimerTitle)).Append(".</strong> ").Append(E(CeReadinessPresenter.CoverageDisclaimer)).Append("</p>\n");
        html.Append("<table class=\"facts\">\n");
        Fact(html, "Device", input.DeviceName);
        Fact(html, "Windows", WindowsText(input.Windows));
        Fact(html, "Checked", checkedAt);
        Fact(html, "Checked by", "PC Steward " + input.AppVersion);
        Fact(html, "Requirements", CeReadinessPresenter.RequirementsVersion);
        Fact(html, "Result", readiness.Headline + " (" + readiness.Summary + ")");
        html.Append("</table>\n");

        foreach (CeControlSection section in readiness.Sections)
        {
            html.Append("<h2>").Append(E(section.Title)).Append("</h2>\n<p>").Append(E(section.Description)).Append("</p>\n");
            html.Append("<table class=\"checks\">\n<thead><tr><th>Check</th><th>Result</th><th>What PC Steward found</th><th>What Cyber Essentials asks</th></tr></thead>\n<tbody>\n");
            foreach (CeCheckRow row in section.Checks)
            {
                html.Append("<tr class=\"").Append(OutcomeClass(row.Outcome)).Append("\"><td>").Append(E(row.Title)).Append("</td><td>")
                    .Append(E(row.OutcomeLabel)).Append("</td><td>").Append(E(row.Finding));
                if (row.HowToFix is { } fix) html.Append("<br><span class=\"fix\">").Append(E(fix)).Append("</span>");
                html.Append("</td><td>").Append(E(Requirement(row.Id))).Append("</td></tr>\n");
            }
            html.Append("</tbody>\n</table>\n");
            if (section.Control == CeControl.SecurityUpdateManagement)
            {
                AppendPatchClock(html, input, culture, zone);
                AppendAppsWithoutUpdateSource(html, input);
            }
        }

        AppendScan(html, input);
        AppendFixes(html, input, culture, zone);
        AppendConfirmations(html, input.Results);

        html.Append("<h2>What this check doesn't cover</h2>\n<p>This report covers only what PC Steward read on this PC. It doesn't cover:</p>\n<ul>\n");
        foreach (string item in NotCovered) html.Append("<li>").Append(E(item)).Append("</li>\n");
        html.Append("</ul>\n");

        html.Append("<p class=\"foot\">").Append(E($"Report made by PC Steward {input.AppVersion} on {checkedAt}. It records what PC Steward read on this PC at that time; settings can change afterwards.")).Append("</p>\n");
        html.Append("</body>\n</html>\n");
        string stamp = input.CheckedAtUtc.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        return new($"cyber-essentials-self-check-{stamp}.html", html.ToString());
    }

    private static void AppendPatchClock(StringBuilder html, CeEvidenceInput input, CultureInfo culture, TimeZoneInfo zone)
    {
        html.Append("<h3>").Append(E(CeReadinessPresenter.PatchClockTitle)).Append("</h3>\n");
        if (input.OutstandingUpdates is null)
        {
            html.Append("<p>App updates weren't checked, so the 14-day clock isn't shown.</p>\n");
            return;
        }
        if (input.OutstandingUpdates.Count == 0)
        {
            html.Append("<p>No app updates were waiting.</p>\n");
            return;
        }
        html.Append("<p>").Append(E(CeReadinessPresenter.PatchClockDescription)).Append("</p>\n");
        html.Append("<table class=\"checks\">\n<thead><tr><th>App</th><th>Versions</th><th>Clock started</th><th>Due</th></tr></thead>\n<tbody>\n");
        foreach (CePatchClockRow row in CeReadinessPresenter.PatchClock(input.OutstandingUpdates, input.CheckedAtUtc, culture, zone))
            html.Append("<tr class=\"").Append(row.State == CePatchState.Overdue ? "fail" : "review").Append("\"><td>").Append(E(row.Name)).Append("</td><td>")
                .Append(E(row.Versions)).Append("</td><td>").Append(E(row.Since)).Append("</td><td>").Append(E(row.OwnerHold is { } held ? row.Due + ". " + held : row.Due)).Append("</td></tr>\n");
        html.Append("</tbody>\n</table>\n");
    }

    /// <summary>Second review item 4: the apps no update source knows or could check, named so the owner can confirm each one.</summary>
    private static void AppendAppsWithoutUpdateSource(StringBuilder html, CeEvidenceInput input)
    {
        html.Append("<h3>Apps PC Steward can't check for updates</h3>\n");
        if (input.InstalledApps is null)
        {
            html.Append("<p>This PC's apps weren't scanned.</p>\n");
            AppendWhereLooked(html, input.AppCoverage);
            return;
        }
        CeInstalledApp[] untracked = [.. input.InstalledApps.Where(app => app.NoUpdateSource)];
        if (untracked.Length == 0)
            html.Append("<p>An update source knows, and has checked, every app PC Steward found.</p>\n");
        else
        {
            html.Append("<p>No update source knows these apps, or their source couldn't be checked, so PC Steward can't tell whether they're up to date. Confirm each one is on its maker's latest version.</p>\n");
            AppendAppList(html, null, untracked.Where(app => app.Origin == CeAppOrigin.ThisAccount), withWhere: false);
            AppendAiVersionNotes(html, AiVersionCeRules.NotesFor(untracked, input.AiVersionFindings));
            AppendAppList(html, "Installed only for another account", untracked.Where(app => app.Origin == CeAppOrigin.OtherAccount), withWhere: true);
            AppendAppList(html, "Portable programs (not installed, found in a folder)", untracked.Where(app => app.Origin == CeAppOrigin.Portable), withWhere: true);
        }
        AppendWhereLooked(html, input.AppCoverage);
    }

    /// <summary>
    /// FR-AIV-10 (ADR-038 rule 16): what the AI page check found for these apps. Shown as notes under the apps to confirm; the check's
    /// result is the same with or without them.
    /// </summary>
    private static void AppendAiVersionNotes(StringBuilder html, IReadOnlyList<string> notes)
    {
        if (notes.Count == 0) return;
        html.Append("<p><strong>What the AI page check found</strong></p>\n");
        html.Append("<p>").Append(E(AiVersionReportNote)).Append("</p>\n<ul>\n");
        foreach (string note in notes) html.Append("<li>").Append(E(note)).Append("</li>\n");
        html.Append("</ul>\n");
    }

    /// <summary>FR-AIV-10: why these notes don't change the result.</summary>
    public const string AiVersionReportNote =
        "Each line is one page read on the date shown. A match isn't proof an app is up to date, and a newer version has no release date PC Steward trusts, so these apps still need you to confirm them.";

    /// <summary>FR-CE-10: names, each once, with the version and (for another account or a portable program) where it was found.</summary>
    private static void AppendAppList(StringBuilder html, string? heading, IEnumerable<CeInstalledApp> apps, bool withWhere)
    {
        string[] lines = [.. apps
            .Select(app => app.Name + (withWhere && app.Version is { Length: > 0 } version ? " " + version : string.Empty) + (withWhere && app.Where is { Length: > 0 } where ? " (" + where + ")" : string.Empty))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        if (lines.Length == 0) return;
        if (heading is not null) html.Append("<p><strong>").Append(E(heading)).Append("</strong></p>\n");
        html.Append("<ul>\n");
        foreach (string line in lines) html.Append("<li>").Append(E(line)).Append("</li>\n");
        html.Append("</ul>\n");
    }

    /// <summary>FR-CE-10: which other accounts' apps were read, and which folders were searched for portable programs.</summary>
    private static void AppendWhereLooked(StringBuilder html, CeAppCoverage? coverage)
    {
        html.Append("<h3>Where PC Steward looked</h3>\n");
        if (coverage is null)
        {
            html.Append("<p>Only apps installed for everyone and for the account that ran the check. Other accounts and portable programs weren't looked at.</p>\n");
            return;
        }
        html.Append("<ul>\n<li>Apps installed for everyone and for the account that ran the check.</li>\n");
        if (coverage.OtherAccounts.Count == 0)
            html.Append("<li>No other account has signed in to this PC.</li>\n");
        foreach (CeOtherAccount account in coverage.OtherAccounts.OrderBy(account => account.Name, StringComparer.OrdinalIgnoreCase))
            html.Append("<li>").Append(E(CeAppCoverageText.Account(account))).Append("</li>\n");
        html.Append("<li>").Append(E(CeAppCoverageText.PortableFolders(coverage))).Append("</li>\n</ul>\n");
    }

    /// <summary>FR-CE-08: the comparison with an imported scanner report, when there is one.</summary>
    private static void AppendScan(StringBuilder html, CeEvidenceInput input)
    {
        if (input.Scan is not { } scan) return;
        html.Append("<h2>Compared with a vulnerability scan</h2>\n<p>").Append(E(scan.Headline)).Append(' ').Append(E(CeScanAccuracy.Line(scan))).Append("</p>\n");
        if (scan.ScannerOnly.Count != 0)
        {
            html.Append("<table class=\"checks\">\n<thead><tr><th>Scanner finding</th><th>Severity</th><th>Detail</th></tr></thead>\n<tbody>\n");
            foreach (CeScanMatch match in scan.ScannerOnly)
                html.Append("<tr class=\"fail\"><td>").Append(E(match.Finding.Title)).Append("</td><td>").Append(E(CeScanText.SeverityLabel(match.Finding.Severity)))
                    .Append("</td><td>").Append(E(CeScanText.Detail(match))).Append("</td></tr>\n");
            html.Append("</tbody>\n</table>\n");
        }
        if (scan.PcStewardOnly.Count != 0)
        {
            html.Append("<p>Waiting updates the scanner didn't report:</p>\n<ul>\n");
            foreach (string item in scan.PcStewardOnly) html.Append("<li>").Append(E(item)).Append("</li>\n");
            html.Append("</ul>\n");
        }
        html.Append("<p>").Append(E(CeScanText.Summary(scan))).Append("</p>\n");
    }

    private static void AppendFixes(StringBuilder html, CeEvidenceInput input, CultureInfo culture, TimeZoneInfo zone)
    {
        html.Append("<h2>Settings changed with PC Steward</h2>\n");
        if (input.Fixes.Count == 0)
        {
            html.Append("<p>No settings were changed with PC Steward before this report was made.</p>\n");
            return;
        }
        html.Append("<p>Each change was confirmed by the owner, applied with administrator permission, and then checked again. Before and After are the values the administrator helper read.</p>\n");
        html.Append("<table class=\"checks\">\n<thead><tr><th>When</th><th>Change</th><th>Before</th><th>After</th><th>Checked again</th><th>To undo</th></tr></thead>\n<tbody>\n");
        foreach (CeFixLogEntry entry in input.Fixes.OrderBy(entry => entry.AtUtc))
        {
            bool done = entry.Verdict is CeFixVerdict.Fixed or CeFixVerdict.FixedAfterRestart;
            html.Append("<tr class=\"").Append(done ? "pass" : "fail").Append("\"><td>").Append(E(Local(entry.AtUtc, culture, zone))).Append("</td><td>")
                .Append(E(CeFixPresenter.Name(entry.Fix))).Append("</td><td>").Append(E(entry.Before is null ? "Not recorded" : CeFixPresenter.Values(entry.Fix, entry.Before)))
                .Append("</td><td>").Append(E(entry.After is null ? "Not changed" : CeFixPresenter.Values(entry.Fix, entry.After)))
                .Append("</td><td>").Append(E(VerdictText(entry.Verdict)))
                .Append("</td><td>").Append(E(entry.After is null ? "Nothing to undo" : CeFixPresenter.Undo(entry.Fix, entry.Before, entry.After))).Append("</td></tr>\n");
        }
        html.Append("</tbody>\n</table>\n");
    }

    private static void AppendConfirmations(StringBuilder html, IReadOnlyList<CeCheckResult> results)
    {
        CeCheckResult[] review = [.. results.Where(result => result.Outcome == CeCheckOutcome.Review).OrderBy(result => result.Id)];
        if (review.Length == 0) return;
        html.Append("<h2>For you to confirm</h2>\n<p>PC Steward can't decide these from this PC. Record your answer and how you checked.</p>\n");
        html.Append("<table class=\"checks confirm\">\n<thead><tr><th>Check</th><th>What Cyber Essentials asks</th><th>Your answer and evidence</th></tr></thead>\n<tbody>\n");
        foreach (CeCheckResult result in review)
            html.Append("<tr><td>").Append(E(CeReadinessPresenter.CheckTitle(result.Id))).Append("</td><td>").Append(E(Requirement(result.Id))).Append("</td><td class=\"blank\"></td></tr>\n");
        html.Append("</tbody>\n</table>\n");
    }

    public static string VerdictText(CeFixVerdict verdict) => verdict switch
    {
        CeFixVerdict.Fixed => "Confirmed",
        CeFixVerdict.FixedAfterRestart => "Confirmed; takes effect after a restart",
        CeFixVerdict.StillFailing => "Still failing",
        CeFixVerdict.NotChanged => "Not changed",
        _ => "Not confirmed"
    };

    private static string WindowsText(CeWindowsFacts? windows)
    {
        if (windows is null) return "Couldn't be read";
        string version = CeWindowsLifecycle.VersionName(windows.Build) ?? windows.DisplayVersion ?? "unknown version";
        string edition = string.IsNullOrWhiteSpace(windows.EditionId) ? "" : windows.EditionId + ", ";
        string product = windows.Build >= 22000 ? "Windows 11" : "Windows";
        return $"{product} {version} ({edition}build {windows.Build.ToString(CultureInfo.InvariantCulture)})";
    }

    private static string OutcomeClass(CeCheckOutcome outcome) => outcome switch
    {
        CeCheckOutcome.Pass => "pass",
        CeCheckOutcome.Fail => "fail",
        CeCheckOutcome.Review => "review",
        _ => "unknown"
    };

    private static void Fact(StringBuilder html, string name, string value) =>
        html.Append("<tr><th>").Append(E(name)).Append("</th><td>").Append(E(value)).Append("</td></tr>\n");

    private static string Local(DateTimeOffset utc, CultureInfo culture, TimeZoneInfo zone)
    {
        DateTimeOffset local = TimeZoneInfo.ConvertTime(utc, zone);
        return local.ToString("d MMMM yyyy, HH:mm", culture) + " (" + (zone.IsDaylightSavingTime(local) ? zone.DaylightName : zone.StandardName) + ")";
    }

    private static string E(string value) => WebUtility.HtmlEncode(value);

    private const string Style =
        "body{font-family:'Segoe UI',system-ui,sans-serif;color:#1b1b1b;max-width:62rem;margin:2rem auto;padding:0 1rem;line-height:1.45}" +
        "h1{font-size:1.6rem;margin-bottom:.25rem}h2{font-size:1.2rem;margin-top:2rem;border-bottom:1px solid #ccc;padding-bottom:.2rem}h3{font-size:1rem;margin-top:1.2rem}" +
        ".lead{color:#444}table{border-collapse:collapse;width:100%;margin:.5rem 0}th,td{text-align:left;vertical-align:top;padding:.35rem .5rem;border:1px solid #d0d0d0}" +
        ".facts th{width:9rem;background:#f4f4f4}.checks thead th{background:#f4f4f4}.fix{color:#444;font-size:.9em}" +
        "tr.pass td:nth-child(2){color:#0e6b0e;font-weight:600}tr.fail td:nth-child(2){color:#a4262c;font-weight:600}" +
        "tr.review td:nth-child(2){color:#005a9e;font-weight:600}tr.unknown td:nth-child(2){color:#8a5a00;font-weight:600}" +
        ".confirm .blank{height:3rem}.foot{color:#555;font-size:.85em;margin-top:2rem}" +
        "@media print{body{margin:0;max-width:none}h2{break-after:avoid}tr{break-inside:avoid}}\n";
}

using System.Globalization;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-CE-06: the dated evidence report. It is one self-contained page (no script, no external file), says when and on which PC
/// the check ran, lists every check with its result and the requirement it answers, shows the 14-day clock and the fixes the
/// fresh check confirmed, leaves room for the owner's confirmations, and encodes every value it was given.
/// </summary>
[TestClass]
public sealed class CeEvidenceReportTests
{
    private static readonly DateTimeOffset CheckedAt = new(2026, 12, 8, 14, 30, 0, TimeSpan.Zero);
    private static readonly CultureInfo British = CultureInfo.GetCultureInfo("en-GB");

    private static CeEvidenceInput Input(IReadOnlyList<CeFixLogEntry>? fixes = null, IReadOnlyList<CeOutstandingUpdate>? updates = null, string device = "DAN-PC") =>
        new(device, "0.1.22-private-beta", new(26200, "Professional", "25H2"), CheckedAt,
            CeReadinessRules.Evaluate(new CeDeviceFacts { AutoPlay = new(null, null, null), LockoutThreshold = 10, OutstandingAppUpdates = updates }, CheckedAt),
            updates, fixes ?? []);

    [TestMethod]
    [TestCategory("FR-CE-06")]
    public void TheReportIsDatedSelfContainedAndCoversEveryCheck()
    {
        CeEvidenceReport report = CeEvidenceReportBuilder.Build(Input(), British, TimeZoneInfo.Utc);
        Assert.AreEqual("cyber-essentials-self-check-20261208-1430.html", report.SuggestedFileName);
        string html = report.Html;
        StringAssert.StartsWith(html, "<!DOCTYPE html>");
        StringAssert.Contains(html, "default-src 'none'");
        foreach (string forbidden in new[] { "<script", "src=", "href=", "http://", "https://", "@import", "url(" })
            Assert.IsFalse(html.Contains(forbidden, StringComparison.OrdinalIgnoreCase), forbidden);
        StringAssert.Contains(html, "DAN-PC");
        StringAssert.Contains(html, "8 December 2026, 14:30");
        StringAssert.Contains(html, "Windows 11 25H2 (Professional, build 26200)");
        StringAssert.Contains(html, "PC Steward 0.1.22-private-beta");
        StringAssert.Contains(html, "Only an assessment by a certification body can certify you");
        foreach (CeCheckId id in Enum.GetValues<CeCheckId>())
        {
            StringAssert.Contains(html, System.Net.WebUtility.HtmlEncode(CeReadinessPresenter.CheckTitle(id)));
            StringAssert.Contains(html, System.Net.WebUtility.HtmlEncode(CeEvidenceReportBuilder.Requirement(id)));
        }
        StringAssert.Contains(html, "App updates weren't checked");
        StringAssert.Contains(html, "No settings were changed with PC Steward");
        StringAssert.Contains(html, "For you to confirm");
        StringAssert.Contains(html, "What this check doesn't cover");
        foreach (string item in CeEvidenceReportBuilder.NotCovered)
            StringAssert.Contains(html, System.Net.WebUtility.HtmlEncode(item));
        StringAssert.Contains(html, "Apps installed only for another account whose apps PC Steward couldn&#39;t read");
        StringAssert.Contains(html, "checked on 8 December 2026");
        StringAssert.Contains(html, System.Net.WebUtility.HtmlEncode(CeReadinessPresenter.CoverageDisclaimer), "always in the report");
        StringAssert.Contains(html, "This PC's apps weren't scanned.");
    }

    [TestMethod]
    [TestCategory("FR-CE-06")]
    public void TheReportNamesAppsNoUpdateSourceKnows()
    {
        CeInstalledApp[] apps = [new("Known App", "1"), new("Acme <Editor>", "2", NoUpdateSource: true)];
        CeEvidenceInput input = Input(updates: []) with { InstalledApps = apps };
        string html = CeEvidenceReportBuilder.Build(input, British, TimeZoneInfo.Utc).Html;
        StringAssert.Contains(html, "Apps PC Steward can't check for updates");
        StringAssert.Contains(html, "<li>Acme &lt;Editor&gt;</li>");
        Assert.IsFalse(html.Contains("<li>Known App</li>", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("FR-AIV-10")]
    public void AiPageCheckFindingsAreNotesThatLeaveTheResultAtConfirm()
    {
        CeInstalledApp[] apps =
        [
            new("Acme <Editor>", "2.0", NoUpdateSource: true) { StableProductKey = "editor" },
            new("Viewer", "3.1", NoUpdateSource: true) { StableProductKey = "viewer" },
            new("Old Tool", "1.0", NoUpdateSource: true) { StableProductKey = "tool" },
        ];
        AiVersionFinding[] findings =
        [
            Finding("editor", AiVersionVerdict.NewerVersionFound, "2.0", "2.1"),
            Finding("viewer", AiVersionVerdict.MatchesVendorPage, "3.1", "3.1"),
            Finding("tool", AiVersionVerdict.NewerVersionFound, "0.9", "1.2"),
        ];
        CeEvidenceInput without = Input(updates: []) with { InstalledApps = apps };
        CeEvidenceInput withFindings = without with { AiVersionFindings = findings };

        string html = CeEvidenceReportBuilder.Build(withFindings, British, TimeZoneInfo.Utc).Html;

        StringAssert.Contains(html, "What the AI page check found");
        StringAssert.Contains(html, "<li>Acme &lt;Editor&gt;: a page the app itself declared (www.example.com, read by AI from a quote on the page, 8 Dec 2026) shows 2.1; 2.0 is installed. Confirm: age unknown.</li>");
        StringAssert.Contains(html, "<li>Viewer 3.1 matches a page the app itself declared");
        Assert.IsFalse(html.Contains("shows 1.2", StringComparison.Ordinal), "A finding made for another installed version isn't shown.");
        Assert.AreEqual(CeCheckOutcome.Review,
            CeReadinessRules.Evaluate(new CeDeviceFacts { AutoPlay = new(null, null, null), LockoutThreshold = 10, OutstandingAppUpdates = [], InstalledApps = apps }, CheckedAt)
                .Single(result => result.Id == CeCheckId.AppUpdatesInstalled).Outcome,
            "The check itself never sees a finding: the apps stay Confirm.");
        Assert.IsFalse(CeEvidenceReportBuilder.Build(without, British, TimeZoneInfo.Utc).Html.Contains("What the AI page check found", StringComparison.Ordinal));
    }

    private static AiVersionFinding Finding(string key, AiVersionVerdict verdict, string installed, string page) =>
        new(key, verdict, AiVersionReason.None, installed, page, "Example " + page, AiVersionSourceOrigin.AppUpdateInfoUrl, new Uri("https://www.example.com/download"),
            new Uri("https://www.example.com/download"), CheckedAt, 200, new string('a', 64), "claude-opus-5-5", CheckedAt) { ReadBy = AiVersionReadMethod.ModelQuote };

    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void TheReportGroupsOtherAccountsAppsAndPortableProgramsAndSaysWhereItLooked()
    {
        CeInstalledApp[] apps =
        [
            new("Acme Editor", "2", NoUpdateSource: true),
            new("Zoom", "5.1", NoUpdateSource: true) { Origin = CeAppOrigin.OtherAccount, Where = "alice" },
            new("PuTTY", "0.76", NoUpdateSource: true) { Origin = CeAppOrigin.Portable, Where = @"Downloads\putty.exe" },
        ];
        CeAppCoverage coverage = new([new("alice", CeAccountAppsRead.Read), new("bob", CeAccountAppsRead.SignedOut), new("carol", CeAccountAppsRead.NoAccess)], ["Desktop", "Downloads"], PortableSearchStopped: true);
        string html = CeEvidenceReportBuilder.Build(Input(updates: []) with { InstalledApps = apps, AppCoverage = coverage }, British, TimeZoneInfo.Utc).Html;
        StringAssert.Contains(html, "<li>Acme Editor</li>");
        StringAssert.Contains(html, "Installed only for another account</strong></p>\n<ul>\n<li>Zoom 5.1 (alice)</li>");
        StringAssert.Contains(html, "<li>PuTTY 0.76 (Downloads\\putty.exe)</li>");
        StringAssert.Contains(html, "Where PC Steward looked");
        StringAssert.Contains(html, "<li>Apps installed only for alice.</li>");
        StringAssert.Contains(html, "Not read: apps installed only for bob, who isn&#39;t signed in.");
        StringAssert.Contains(html, "Not read: apps installed only for carol.");
        StringAssert.Contains(html, "Portable programs in Desktop, Downloads, up to 3 folders deep. The search stopped at its limit");
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void WithoutTheExtraSearchTheReportSaysOnlyThisAccountWasRead()
    {
        string html = CeEvidenceReportBuilder.Build(Input(updates: []) with { InstalledApps = [] }, British, TimeZoneInfo.Utc).Html;
        StringAssert.Contains(html, "Other accounts and portable programs weren't looked at.");
    }

    [TestMethod]
    [TestCategory("FR-CE-06")]
    public void TheReportShowsTheClockAndOnlyWhatTheFreshCheckConfirmed()
    {
        CeOutstandingUpdate overdue = new("winget", "Vendor.App", "Vendor App", "1.0", "1.1", CheckedAt.AddDays(-20));
        CeFixLogEntry[] fixes = [new(CheckedAt.AddMinutes(-5), CeFixId.AutoPlayOff, CeFixVerdict.Fixed, [145], [255]), new(CheckedAt.AddMinutes(-4), CeFixId.UacOn, CeFixVerdict.StillFailing)];
        string html = CeEvidenceReportBuilder.Build(Input(fixes, [overdue]), British, TimeZoneInfo.Utc).Html;
        StringAssert.Contains(html, "Vendor App");
        StringAssert.Contains(html, "Overdue by 6 days");
        // ADR-037 review item 3: each saved fix shows the values the helper read before and after.
        StringAssert.Contains(html, "<th>Before</th><th>After</th>");
        StringAssert.Contains(html, "Turn off AutoPlay</td><td>NoDriveTypeAutoRun is 145 (0x91)</td><td>NoDriveTypeAutoRun is 255 (0xFF)</td><td>Confirmed");
        StringAssert.Contains(html, "Turn on User Account Control</td><td>Not recorded</td><td>Not changed</td><td>Still failing");
        StringAssert.Contains(html, "<th>To undo</th>");
        StringAssert.Contains(html, "Policies\\Explorer back to 145 (DWORD).</td>");
        StringAssert.Contains(html, "Still failing</td><td>Nothing to undo</td>");
    }

    [TestMethod]
    [TestCategory("FR-CE-06")]
    public void EveryValueIsEncoded()
    {
        CeOutstandingUpdate hostile = new("winget", "X", "<script>alert(1)</script>", "1", "2", CheckedAt.AddDays(-1));
        string html = CeEvidenceReportBuilder.Build(Input(updates: [hostile], device: "<b>PC</b>"), British, TimeZoneInfo.Utc).Html;
        Assert.IsFalse(html.Contains("<script>", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("<b>PC</b>", StringComparison.Ordinal));
        StringAssert.Contains(html, "&lt;script&gt;alert(1)&lt;/script&gt;");
    }
}

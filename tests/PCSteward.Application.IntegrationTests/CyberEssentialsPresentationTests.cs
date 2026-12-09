using System.Globalization;
using PCSteward.Domain;
using PCSteward.Readiness.Windows;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-CE-01–03 (ADR-036): the Cyber Essentials page's words and the Windows readers. The page groups checks by the five controls
/// with failures first, says plainly what was found and how to fix it, never claims certification, and the readers decode Windows
/// Security Center's product state. One smoke test reads the CI machine's own settings to prove Windows accepts every read.
/// </summary>
[TestClass]
public sealed class CyberEssentialsPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 20, 0, 0, TimeSpan.Zero);

    /// <summary>A release date <paramref name="days"/> from <see cref="Now"/>'s date.</summary>
    private static DateOnly Day(int days) => DateOnly.FromDateTime(Now.UtcDateTime).AddDays(days);
    private static readonly string[] ClockOrder = ["VLC media player", "7-Zip", "Firefox", "Notepad++"];
    private static readonly string[] ControlTitles = ["Firewalls", "Secure configuration", "Security update management", "User access control", "Malware protection"];

    private static readonly CeDeviceFacts Ready = new()
    {
        Firewall = new([new("Domain", true, true), new("Private", true, true), new("Public", true, true)], []),
        AutoPlay = new(null, null, 1),
        LocalAccounts = [new("Dan", 1001, true, true)],
        LockoutThreshold = 10,
        Windows = new(26200, "Professional", "25H2"),
        WindowsUpdate = new(false, null),
        Unlock = new(6, 8),
        WindowsPatches = new(Now.AddHours(-6), [], Now.AddDays(-20), []),
        OutstandingAppUpdates = [],
        AppUpdatesCheckedUtc = Now.AddHours(-2),
        InstalledApps = [],
        UserAccess = new(false, 1, 5),
        Antimalware = [new("Microsoft Defender Antivirus", true, true)],
        SmartScreen = new(null, null)
    };

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void ThePageGroupsEveryCheckUnderTheFiveControls()
    {
        CeReadinessPresentation page = CeReadinessPresenter.Build(CeReadinessRules.Evaluate(Ready, Now));
        CollectionAssert.AreEqual(ControlTitles, page.Sections.Select(section => section.Title).ToArray());
        Assert.AreEqual(Enum.GetValues<CeCheckId>().Length, page.Sections.Sum(section => section.Checks.Count));
        foreach (CeControlSection section in page.Sections)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(section.Description), section.Title);
            foreach (CeCheckRow row in section.Checks)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(row.Title), row.Id.ToString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(row.Finding), row.Id.ToString());
                Assert.AreEqual(row.Outcome == CeCheckOutcome.Pass, row.HowToFix is null, $"{row.Id}: only a check that didn't pass says how to fix it");
            }
        }
        Assert.AreEqual("Nothing to fix. 3 items need you to confirm them", page.Headline);
        Assert.AreEqual(StatusTone.Information, page.Tone);
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void FailuresComeFirstAndTheHeadlineCountsThem()
    {
        CeDeviceFacts facts = Ready with
        {
            Firewall = new([new("Domain", true, true), new("Private", true, true), new("Public", false, true)], []),
            UserAccess = new(true, 1, 5),
            AutoPlay = null
        };
        CeReadinessPresentation page = CeReadinessPresenter.Build(CeReadinessRules.Evaluate(facts, Now));
        Assert.AreEqual("2 checks need fixing", page.Headline);
        Assert.AreEqual(StatusTone.Critical, page.Tone);
        Assert.AreEqual(2, page.Failed);
        Assert.AreEqual(1, page.NotRead);

        CeControlSection firewalls = page.Sections[0];
        Assert.AreEqual(CeCheckId.FirewallOn, firewalls.Checks[0].Id);
        Assert.AreEqual("Fix needed", firewalls.Checks[0].OutcomeLabel);
        Assert.AreEqual("Windows Firewall is off for Public networks.", firewalls.Checks[0].Finding);
        StringAssert.Contains(firewalls.Checks[0].HowToFix, "Windows Security > Firewall & network protection");

        CeCheckRow access = page.Sections[3].Checks[0];
        Assert.AreEqual(CeCheckId.DailyAccountNotAdministrator, access.Id);
        StringAssert.Contains(access.HowToFix, "separate administrator account");

        CeCheckRow autoPlay = page.Sections[1].Checks[0];
        Assert.AreEqual(CeCheckId.AutoPlayOff, autoPlay.Id, "not read comes before review and pass");
        Assert.AreEqual("Not read", autoPlay.OutcomeLabel);
        StringAssert.StartsWith(autoPlay.HowToFix, "Check again.");
    }

    [TestMethod]
    [TestCategory("FR-CE-02")]
    public void WindowsSupportDatesReadAsDates()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");
        try
        {
            CeCheckResult result = CeReadinessRules.Evaluate(Ready with { Windows = new(26100, "Professional", "24H2") }, Now).Single(check => check.Id == CeCheckId.WindowsSupported);
            Assert.AreEqual("Windows 11 24H2 stopped getting security updates on 13 October 2026.", CeReadinessPresenter.Finding(result));
            StringAssert.Contains(CeReadinessPresenter.HowToFix(result), "Settings > Windows Update");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void WaitingAppUpdatesLinkToUpdatesAndOverdueOnesAreNamed()
    {
        CeOutstandingUpdate fresh = new("winget", "Mozilla.Firefox", "Firefox", "146.0", "146.0.1", Now.AddDays(-4), Day(-4));
        CeCheckRow inTime = CeReadinessPresenter.Row(CeReadinessRules.Evaluate(Ready with { OutstandingAppUpdates = [fresh] }, Now).Single(check => check.Id == CeCheckId.AppUpdatesInstalled));
        Assert.AreEqual("1 app update is waiting, all within 14 days. The next is due in 9 days.", inTime.Finding);
        Assert.AreEqual(ShellPage.Updates, inTime.OpenPage);
        StringAssert.Contains(inTime.HowToFix, "14 days from release");
        StringAssert.Contains(inTime.HowToFix, "real deadline may be sooner");

        CeOutstandingUpdate old = new("winget", "VideoLAN.VLC", "VLC media player", "3.0.20", "3.0.21", Now.AddDays(-16), Day(-16));
        CeCheckRow late = CeReadinessPresenter.Row(CeReadinessRules.Evaluate(Ready with { OutstandingAppUpdates = [fresh, old] }, Now).Single(check => check.Id == CeCheckId.AppUpdatesInstalled));
        Assert.AreEqual("Fix needed", late.OutcomeLabel);
        Assert.AreEqual("Waiting more than 14 days since release (or since PC Steward first saw it, where the release date isn't known): VLC media player.", late.Finding);
    }

    [TestMethod]
    [TestCategory("FR-CE-07")]
    [DataRow("2026-11 Cumulative Update for Windows 11 Version 25H2 for x64-based Systems (KB5070000) (26200.7171)", true)]
    [DataRow("2025-06 Cumulative Update Preview for Windows 11 Version 24H2 for x64-based Systems (KB5060829)", true)]
    [DataRow("2026-11 Cumulative Update Preview for Windows 11 Version 25H2", true)]
    [DataRow("Security Update (KB5060842) (26100.4349)", true)]
    [DataRow("2026-11 Cumulative Update for .NET Framework 3.5 and 4.8.1 for Windows 11 (KB5070001)", false)]
    [DataRow("Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.421.1)", false)]
    [DataRow("Windows Malicious Software Removal Tool x64 - v5.130 (KB890830)", false)]
    [DataRow(null, false)]
    public void OnlyMonthlyWindowsUpdatesCountAsQualityUpdates(string? title, bool expected) =>
        Assert.AreEqual(expected, PCSteward.Readiness.Windows.WindowsUpdatePatchReader.IsQualityUpdateTitle(title), title);

    [TestMethod]
    [TestCategory("FR-CE-07")]
    public void TheWindowsUpdatesCheckSaysWhyItCanNotPass()
    {
        CeCheckRow policy = CeReadinessPresenter.Row(new(CeCheckId.WindowsUpdatesInstalled, CeControl.SecurityUpdateManagement, CeCheckOutcome.Review, CeReason.WindowsUpdatePolicyLimits, ["deferred:7", "server"]));
        Assert.AreEqual("Nothing published more than 14 days ago is waiting, but monthly updates are deferred by 7 days and updates come from an update server your organisation manages, so nothing waiting may only mean nothing offered yet. Confirm this PC is up to date.", policy.Finding);
        CeCheckRow stale = CeReadinessPresenter.Row(new(CeCheckId.WindowsUpdatesInstalled, CeControl.SecurityUpdateManagement, CeCheckOutcome.Review, CeReason.WindowsUpdateSearchStale, ["2026-12-01"]));
        StringAssert.StartsWith(stale.Finding, "Confirm: Windows Update has not checked recently.");
        Assert.AreEqual("Windows updates are installed", stale.Title);
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void APinnedOrIgnoredUpdateStillCountsAndSaysWhoHeldIt()
    {
        CeOutstandingUpdate[] waiting =
        [
            new("winget", "VideoLAN.VLC", "VLC media player", "3.0.20", "3.0.21", Now.AddDays(-16), Day(-16)),
            new("winget", "Mozilla.Firefox", "Firefox", "146.0", "146.0.1", Now.AddDays(-4), Day(-4))
        ];
        UpdateIntelligenceItem[] items =
        [
            Item("vlc", UpdateIntelligenceStatus.Pinned, "WINGET", "videolan.vlc"),
            Item("firefox", UpdateIntelligenceStatus.Current, "winget", "Mozilla.Firefox"),
            Item("other", UpdateIntelligenceStatus.Ignored, "winget", "Other.App")
        ];
        IReadOnlyList<CeOutstandingUpdate> held = CeReadinessPresenter.WithOwnerHolds(waiting, items);
        Assert.HasCount(2, held, "a hold never removes an update");
        Assert.AreEqual(CeOwnerHold.Pinned, held[0].Hold);
        Assert.AreEqual(CeOwnerHold.None, held[1].Hold);
        CeCheckResult result = CeReadinessRules.Evaluate(Ready with { OutstandingAppUpdates = held }, Now).Single(check => check.Id == CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Fail, result.Outcome, "pinned and overdue still fails");
        CePatchClockRow row = CeReadinessPresenter.PatchClock(held, Now, CultureInfo.GetCultureInfo("en-GB"), TimeZoneInfo.Utc)[0];
        Assert.AreEqual("Pinned by you. It still counts for Cyber Essentials.", row.OwnerHold);
    }

    private static SourceSnapshot Source(string id, SourceSnapshotState state) => new(id, null, null, state, [], []);

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void AnEmptyClockCountsOnlyWhenASourceGaveAResult()
    {
        // Codex review on PR #196: a fresh install whose every source failed has nothing saved, so it is "not checked", never a pass.
        Assert.IsFalse(CeReadinessPresenter.AnyUpdateSourceChecked([]));
        Assert.IsFalse(CeReadinessPresenter.AnyUpdateSourceChecked([Source("winget", SourceSnapshotState.Unavailable), Source("chocolatey", SourceSnapshotState.Unavailable)]));
        Assert.IsFalse(CeReadinessPresenter.AnyUpdateSourceChecked([Source("winget", SourceSnapshotState.LocalOnly)]));
        Assert.IsTrue(CeReadinessPresenter.AnyUpdateSourceChecked([Source("winget", SourceSnapshotState.Cached), Source("chocolatey", SourceSnapshotState.Unavailable)]));
        Assert.IsTrue(CeReadinessPresenter.AnyUpdateSourceChecked([Source("winget", SourceSnapshotState.Live)]));
    }

    [TestMethod]
    [TestCategory("FR-CE-04b")]
    public void TheUpdateCheckTimeIsTheOldestSourceWithAResult()
    {
        SourceSnapshot winget = Source("winget", SourceSnapshotState.Live) with { LastSuccessAt = Now.AddHours(-1) };
        SourceSnapshot chocolatey = Source("chocolatey", SourceSnapshotState.Cached) with { LastSuccessAt = Now.AddDays(-9) };
        Assert.AreEqual(Now.AddDays(-9), CeReadinessPresenter.UpdateSourcesCheckedAt([winget, chocolatey]));
        Assert.AreEqual(Now.AddHours(-1), CeReadinessPresenter.UpdateSourcesCheckedAt([winget, Source("chocolatey", SourceSnapshotState.Unavailable)]));
        Assert.IsNull(CeReadinessPresenter.UpdateSourcesCheckedAt([Source("winget", SourceSnapshotState.LocalOnly)]));
        CeCheckResult stale = CeReadinessRules.Evaluate(Ready with { AppUpdatesCheckedUtc = Now.AddDays(-9) }, Now).Single(check => check.Id == CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual("No app updates were waiting when PC Steward last checked, on 29 November 2026. That's more than 3 days ago, so an update released since may be missing.", CeReadinessPresenter.Finding(stale));
        StringAssert.StartsWith(CeReadinessPresenter.HowToFix(stale), "Check for updates on the Updates page");
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void AnAppWhoseSourceCouldNotBeCheckedIsConfirmNeverAPass()
    {
        Assert.IsTrue(CeReadinessPresenter.LacksUpdateEvidence(nameof(UpdateIntelligenceStatus.FailedUnavailable)));
        Assert.IsTrue(CeReadinessPresenter.LacksUpdateEvidence(nameof(UpdateIntelligenceStatus.Unmanaged)));
        Assert.IsFalse(CeReadinessPresenter.LacksUpdateEvidence(nameof(UpdateIntelligenceStatus.Current)));
        Assert.IsFalse(CeReadinessPresenter.LacksUpdateEvidence(nameof(UpdateIntelligenceStatus.VerifiedUpdate)));
        CeInstalledApp[] apps = [new("7-Zip", "24.09", CeReadinessPresenter.LacksUpdateEvidence(nameof(UpdateIntelligenceStatus.FailedUnavailable))), new("Firefox", "146.0")];
        CeCheckResult result = CeReadinessRules.Evaluate(Ready with { OutstandingAppUpdates = [], InstalledApps = apps }, Now).Single(check => check.Id == CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, result.Outcome);
        Assert.AreEqual(CeReason.AppsWithoutUpdateSource, result.Reason);
        StringAssert.Contains(CeReadinessPresenter.Finding(result), "can't tell whether 1 app is up to date");
    }

    private static UpdateIntelligenceItem Item(string key, UpdateIntelligenceStatus status, string source, string package) =>
        new(key, status, new PackageMapping(source, package, "1", MappingConfidence.High, MappingOrigin.Automatic, "", false, [],
            new VersionComparisonResult(VersionComparisonOutcome.Newer, default)), "");

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void TheClockListsTheMostUrgentFirst()
    {
        CeOutstandingUpdate[] waiting =
        [
            new("winget", "A", "Firefox", "146.0", "146.0.1", Now.AddDays(-4), Day(-4)),
            new("winget", "B", "VLC media player", "3.0.20", "3.0.21", Now.AddDays(-16), Day(-16)),
            new("winget", "C", "7-Zip", null, "25.01", Now.AddDays(-13), Day(-13)),
            new("winget", "D", "Notepad++", "8.7", "8.8", Now.AddDays(-2))
        ];
        IReadOnlyList<CePatchClockRow> rows = CeReadinessPresenter.PatchClock(waiting, Now, CultureInfo.GetCultureInfo("en-GB"), TimeZoneInfo.Utc);
        CollectionAssert.AreEqual(ClockOrder, rows.Select(row => row.Name).ToArray());
        Assert.AreEqual("Overdue by 3 days", rows[0].Due);
        Assert.AreEqual(StatusTone.Critical, rows[0].Tone);
        Assert.AreEqual("Due today", rows[1].Due);
        Assert.AreEqual(StatusTone.Attention, rows[1].Tone);
        Assert.AreEqual("Update to 25.01", rows[1].Versions);
        Assert.AreEqual("Due in 9 days", rows[2].Due);
        Assert.AreEqual(CeReadinessPresenter.AgeUnknownText, rows[3].Due, "no release date: never 'due in'");
        Assert.AreEqual(StatusTone.Attention, rows[3].Tone);
        Assert.AreEqual("First seen 6 December 2026", rows[3].Since);
        Assert.AreEqual("3.0.20 to 3.0.21", rows[0].Versions);
        Assert.AreEqual("Released 22 November 2026", rows[0].Since);
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void UnsupportedSoftwareIsNamedAndLinksToInstalledApps()
    {
        CeCheckRow row = CeReadinessPresenter.Row(CeReadinessRules.Evaluate(Ready with { InstalledApps = [new("Adobe Flash Player 32 NPAPI", "32.0")] }, Now).Single(check => check.Id == CeCheckId.UnsupportedSoftwareRemoved));
        Assert.AreEqual("These no longer get security updates from their makers: Adobe Flash Player 32 NPAPI.", row.Finding);
        Assert.AreEqual(ShellPage.InstalledApps, row.OpenPage);
        StringAssert.Contains(row.HowToFix, "Uninstall");
    }

    [TestMethod]
    [TestCategory("FR-CE-03")]
    public void ThePageIsASelfCheckThatChangesNothing()
    {
        StringAssert.Contains(CeReadinessPresenter.PageDescription, "Checking only reads settings: nothing is changed");
        StringAssert.Contains(CeReadinessPresenter.PageDescription, "changes only the settings you confirm", "FR-CE-05: fixes need the owner's confirmation");
        StringAssert.Contains(CeReadinessPresenter.Disclaimer, "Only an assessment by a certification body can certify you");
        StringAssert.Contains(CeReadinessPresenter.RequirementsVersion, "v3.3");
        Assert.AreEqual("Cyber Essentials", ShellNavigation.TitleOf(ShellPage.CyberEssentials));
        ShellPage[] pages = [.. ShellNavigation.Items.Select(item => item.Page)];
        Assert.AreEqual(1, Array.IndexOf(pages, ShellPage.CyberEssentials), "straight after Home");
        Assert.IsFalse(ShellNavigation.IsTransient(ShellPage.CyberEssentials));
        Assert.IsFalse(PageLayout.IsReadingPage(ShellPage.CyberEssentials));
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    [DataRow(397568L, true, true, DisplayName = "Defender on and current (0x061100)")]
    [DataRow(397584L, true, false, DisplayName = "on but out of date (0x061110)")]
    [DataRow(393472L, false, true, DisplayName = "off (0x060100)")]
    [DataRow(266240L, true, true, DisplayName = "third-party on and current (0x041000)")]
    public void SecurityCenterStateIsDecoded(long state, bool enabled, bool upToDate)
    {
        CeAntimalwareProduct product = SecurityCenter.Decode("Product", state);
        Assert.AreEqual(enabled, product.Enabled);
        Assert.AreEqual(upToDate, product.UpToDate);
    }

    /// <summary>
    /// Reads this machine's own settings (the CI runner, as a standard user) only to prove Windows accepts each read: the
    /// firewall policy object, the local-account query, the lockout threshold and the registry. Nothing is changed.
    /// </summary>
    [TestMethod]
    [TestCategory("FR-CE-01")]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task TheReadersWorkOnThisMachine()
    {
        CeDeviceFacts facts = await new WindowsCeDeviceFactsSource().ReadAsync(CancellationToken.None);
        Assert.IsNotNull(facts.Windows, "Windows version");
        Assert.IsGreaterThanOrEqualTo(17763, facts.Windows.Build);
        Assert.IsNotNull(facts.Firewall, "firewall policy");
        Assert.HasCount(3, facts.Firewall.Profiles);
        Assert.IsTrue(facts.Firewall.Profiles.All(profile => profile.Enabled is not null && profile.BlocksInboundByDefault is not null), "every profile was read");
        Assert.IsNotNull(facts.LocalAccounts, "local accounts");
        Assert.IsTrue(facts.LocalAccounts.Any(account => account.IsCurrentUser), "the signed-in account is listed");
        Assert.IsNotNull(facts.LockoutThreshold, "lockout threshold");
        // ADR-037 review items 1 and 5: the full lockout policy and the managed-PC reads. The runner is a workgroup VM, so it
        // must read as not domain-joined; Dan's VM run confirms the same reads from a standard, unelevated account.
        Assert.IsNotNull(facts.Lockout, "lockout policy");
        Assert.AreEqual((uint)facts.LockoutThreshold, facts.Lockout.Threshold);
        Assert.IsNotNull(facts.Management, "management");
        Assert.IsNotNull(facts.Management.DomainJoined, "domain join");
        Assert.IsNotNull(facts.Management.EntraJoined, "Entra join");
        Assert.IsNotNull(facts.Management.DeviceManagement, "device management");
        Console.WriteLine($"Runner management: domain={facts.Management.DomainJoined} ({facts.Management.DomainName}), entra={facts.Management.EntraJoined}, mdm={facts.Management.DeviceManagement}; lockout={facts.Lockout}");
        Assert.IsNotNull(facts.UserAccess, "user access");
        Assert.IsNotNull(facts.AutoPlay, "AutoPlay");
        Assert.IsNotNull(facts.WindowsUpdate, "Windows Update");
        Assert.IsNotNull(facts.SmartScreen, "SmartScreen");
        Assert.IsNull(facts.OutstandingAppUpdates, "the reader never fills PC Steward's own update data");
        Assert.IsNull(facts.InstalledApps, "the reader never fills PC Steward's own inventory");
    }
}

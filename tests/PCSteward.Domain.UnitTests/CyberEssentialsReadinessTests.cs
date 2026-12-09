using PCSteward.Domain;

namespace PCSteward.Domain.UnitTests;

/// <summary>
/// FR-CE-01–03 (ADR-036): the Cyber Essentials readiness rules. A setting that couldn't be read is never a pass, every check
/// belongs to exactly one of the five controls, and the rules only judge: they change nothing.
/// </summary>
[TestClass]
public sealed class CyberEssentialsReadinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 20, 0, 0, TimeSpan.Zero);

    private static readonly CeCheckId[] FirewallChecks = [CeCheckId.FirewallOn, CeCheckId.FirewallBlocksInbound];

    private static readonly CeFirewallFacts FirewallAllOn = new(
        [new("Domain", true, true), new("Private", true, true), new("Public", true, true)], []);

    /// <summary>A PC that meets every check PC Steward can decide.</summary>
    private static readonly CeDeviceFacts Ready = new()
    {
        Firewall = FirewallAllOn,
        AutoPlay = new(null, null, 1),
        LocalAccounts = [new("Dan", 1001, true, true), new("Administrator", 500, false, false), new("Guest", 501, false, false), new("DefaultAccount", 503, false, false), new("WDAGUtilityAccount", 504, false, false)],
        LockoutThreshold = 10,
        Windows = new(26200, "Professional", "25H2"),
        WindowsUpdate = new(false, null),
        Unlock = new(6, 8),
        WindowsPatches = FreshPatches(),
        OutstandingAppUpdates = [],
        AppUpdatesCheckedUtc = Now.AddHours(-2),
        InstalledApps = [new("Microsoft Edge", "143.0.3650.66"), new("Microsoft Windows Desktop Runtime - 10.0.1 (x64)", "10.0.1")],
        UserAccess = new(false, 1, 5),
        Antimalware = [new("Microsoft Defender Antivirus", true, true)],
        SmartScreen = new(null, null)
    };

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void EveryCheckIsEvaluatedOnceInOrderAndBelongsToOneControl()
    {
        IReadOnlyList<CeCheckResult> results = CeReadinessRules.Evaluate(Ready, Now);
        CollectionAssert.AreEqual(Enum.GetValues<CeCheckId>(), results.Select(result => result.Id).ToArray());
        foreach (CeCheckResult result in results) Assert.AreEqual(CeCheckResult.ControlOf(result.Id), result.Control, result.Id.ToString());
        foreach (CeControl control in Enum.GetValues<CeControl>()) Assert.IsTrue(results.Any(result => result.Control == control), $"{control} has at least one check");
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void AReadyPcPassesEveryCheckItCanDecide()
    {
        IReadOnlyList<CeCheckResult> results = CeReadinessRules.Evaluate(Ready, Now);
        CeCheckId[] review = [CeCheckId.UnsupportedSoftwareRemoved, CeCheckId.OnlineServicesMfa, CeCheckId.WebProtectionOn];
        foreach (CeCheckResult result in results)
            Assert.AreEqual(review.Contains(result.Id) ? CeCheckOutcome.Review : CeCheckOutcome.Pass, result.Outcome, result.Id.ToString());
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void NothingReadIsUnknownOrReviewAndNeverAPass()
    {
        IReadOnlyList<CeCheckResult> results = CeReadinessRules.Evaluate(new CeDeviceFacts(), Now);
        foreach (CeCheckResult result in results)
            Assert.IsTrue(result.Outcome is CeCheckOutcome.Unknown or CeCheckOutcome.Review, $"{result.Id} was {result.Outcome}");
        Assert.AreEqual(CeReason.AppUpdatesNotChecked, Find(results, CeCheckId.AppUpdatesInstalled).Reason);
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void AFirewallProfileThatIsOffFailsAndNamesTheProfile()
    {
        CeCheckResult result = Check(Ready with { Firewall = new([new("Domain", true, true), new("Private", true, true), new("Public", false, true)], []) }, CeCheckId.FirewallOn);
        Assert.AreEqual(CeCheckOutcome.Fail, result.Outcome);
        Assert.AreEqual(CeReason.ProfilesOff, result.Reason);
        AssertSubjects(result, "Public");
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void AnotherActiveFirewallCountsWhenWindowsFirewallIsOff()
    {
        CeDeviceFacts facts = Ready with { Firewall = new([new("Domain", false, false), new("Private", false, false), new("Public", false, false)], ["Contoso Firewall"]) };
        foreach (CeCheckId id in FirewallChecks)
        {
            CeCheckResult result = Check(facts, id);
            Assert.AreEqual(CeCheckOutcome.Pass, result.Outcome, id.ToString());
            Assert.AreEqual(CeReason.ThirdPartyFirewall, result.Reason, id.ToString());
            AssertSubjects(result, "Contoso Firewall");
        }
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void AProfileThatAllowsInboundByDefaultFails()
    {
        CeCheckResult result = Check(Ready with { Firewall = new([new("Domain", true, true), new("Private", true, false), new("Public", true, true)], []) }, CeCheckId.FirewallBlocksInbound);
        Assert.AreEqual(CeCheckOutcome.Fail, result.Outcome);
        AssertSubjects(result, "Private");
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void AnUnreadFirewallProfileIsUnknownNotAPass()
    {
        CeCheckResult result = Check(Ready with { Firewall = new([new("Domain", true, true), new("Private", null, null), new("Public", true, true)], []) }, CeCheckId.FirewallOn);
        Assert.AreEqual(CeCheckOutcome.Unknown, result.Outcome);
        AssertSubjects(result, "Private");
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    [DataRow(null, null, null, CeCheckOutcome.Fail, DisplayName = "Windows default: AutoPlay on")]
    [DataRow(null, null, 0, CeCheckOutcome.Fail, DisplayName = "AutoPlay explicitly on")]
    [DataRow(null, null, 1, CeCheckOutcome.Pass, DisplayName = "AutoPlay off for this user")]
    [DataRow(0xFF, null, null, CeCheckOutcome.Pass, DisplayName = "machine policy covers every drive type")]
    [DataRow(null, 0xFF, null, CeCheckOutcome.Pass, DisplayName = "user policy covers every drive type")]
    [DataRow(0x91, null, null, CeCheckOutcome.Fail, DisplayName = "Windows' partial default policy")]
    public void AutoPlayMustBeOff(int? machine, int? user, int? disable, CeCheckOutcome expected) =>
        Assert.AreEqual(expected, Check(Ready with { AutoPlay = new(machine, user, disable) }, CeCheckId.AutoPlayOff).Outcome);

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void EnabledGuestOrBuiltInAdministratorFailsAndOtherAccountsAreForReview()
    {
        CeDeviceFacts facts = Ready with
        {
            LocalAccounts = [new("Dan", 1001, true, true), new("Admin", 500, true, false), new("Guest", 501, true, false), new("old-laptop", 1002, true, false), new("Kid", 1003, false, false)]
        };
        CeCheckResult builtIn = Check(facts, CeCheckId.BuiltInAccountsOff);
        Assert.AreEqual(CeCheckOutcome.Fail, builtIn.Outcome);
        Assert.AreEqual(CeReason.GuestAndBuiltInAdministratorEnabled, builtIn.Reason);
        AssertSubjects(builtIn, "Guest", "Admin");

        CeCheckResult others = Check(facts, CeCheckId.LocalAccountsNeeded);
        Assert.AreEqual(CeCheckOutcome.Review, others.Outcome);
        // Disabled, built-in and the owner's own account are not listed.
        AssertSubjects(others, "old-laptop");
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    [DataRow(0, CeCheckOutcome.Fail, DisplayName = "never locks")]
    [DataRow(5, CeCheckOutcome.Pass)]
    [DataRow(10, CeCheckOutcome.Pass, DisplayName = "Windows 11 default")]
    [DataRow(11, CeCheckOutcome.Fail)]
    [DataRow(-1, CeCheckOutcome.Unknown)]
    public void TheAccountMustLockWithinTenFailedSignIns(int threshold, CeCheckOutcome expected) =>
        Assert.AreEqual(expected, Check(Ready with { LockoutThreshold = threshold }, CeCheckId.UnlockLockout).Outcome);

    [TestMethod]
    [TestCategory("FR-CE-02")]
    [DataRow(26100, "Professional", "2026-12-08", CeCheckOutcome.Fail, CeReason.WindowsOutOfSupport, DisplayName = "24H2 Pro ended 13 Oct 2026")]
    [DataRow(26100, "Core", "2026-10-13", CeCheckOutcome.Review, CeReason.WindowsSupportEndsSoon, DisplayName = "24H2 Home on its last day")]
    [DataRow(26100, "Enterprise", "2026-12-08", CeCheckOutcome.Pass, CeReason.WindowsInSupport, DisplayName = "24H2 Enterprise runs to Oct 2027")]
    [DataRow(26200, "Professional", "2026-12-08", CeCheckOutcome.Pass, CeReason.WindowsInSupport, DisplayName = "25H2 Pro")]
    [DataRow(26200, "Professional", "2027-09-01", CeCheckOutcome.Review, CeReason.WindowsSupportEndsSoon, DisplayName = "25H2 Pro within 60 days of its end")]
    [DataRow(22631, "Education", "2026-12-08", CeCheckOutcome.Fail, CeReason.WindowsOutOfSupport, DisplayName = "23H2 Education ended 10 Nov 2026")]
    [DataRow(26100, "IoTEnterpriseS", "2026-12-08", CeCheckOutcome.Review, CeReason.WindowsVersionNotKnown, DisplayName = "LTSC is not guessed")]
    [DataRow(99999, "Professional", "2026-12-08", CeCheckOutcome.Review, CeReason.WindowsVersionNotKnown, DisplayName = "an unlisted build is not guessed")]
    public void WindowsMustStillGetSecurityUpdates(int build, string edition, string today, CeCheckOutcome expected, CeReason reason)
    {
        DateTimeOffset at = DateTimeOffset.Parse(today + "T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        CeCheckResult result = Check(Ready with { Windows = new(build, edition, null) }, CeCheckId.WindowsSupported, at);
        Assert.AreEqual(expected, result.Outcome);
        Assert.AreEqual(reason, result.Reason);
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void PausedOrDisabledWindowsUpdatesFail()
    {
        Assert.AreEqual(CeReason.AutomaticUpdatesDisabledByPolicy, Check(Ready with { WindowsUpdate = new(true, null) }, CeCheckId.WindowsAutomaticUpdates).Reason);
        CeCheckResult paused = Check(Ready with { WindowsUpdate = new(false, Now.AddDays(20)) }, CeCheckId.WindowsAutomaticUpdates);
        Assert.AreEqual(CeCheckOutcome.Fail, paused.Outcome);
        AssertSubjects(paused, "2026-12-28");
        Assert.AreEqual(CeCheckOutcome.Pass, Check(Ready with { WindowsUpdate = new(false, Now.AddDays(-1)) }, CeCheckId.WindowsAutomaticUpdates).Outcome, "a pause that has ended");
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void UpdatesInsideFourteenDaysAreForReviewAndOlderOnesFail()
    {
        CeOutstandingUpdate fresh = Update("Firefox", Now.AddDays(-2));
        CeOutstandingUpdate nearly = Update("7-Zip", Now.AddDays(-12).AddHours(-1));
        CeCheckResult inTime = Check(Ready with { OutstandingAppUpdates = [fresh, nearly] }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, inTime.Outcome);
        Assert.AreEqual(CeReason.AppUpdatesWithinFourteenDays, inTime.Reason);
        AssertSubjects(inTime, "2", "1");

        CeOutstandingUpdate old = Update("Zoom", Now.AddDays(-20));
        CeOutstandingUpdate older = Update("VLC", Now.AddDays(-30));
        CeCheckResult late = Check(Ready with { OutstandingAppUpdates = [fresh, old, older] }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Fail, late.Outcome);
        Assert.AreEqual(CeReason.AppUpdatesOverdue, late.Reason);
        AssertSubjects(late, "VLC", "Zoom");
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    [DataRow(0.0, CePatchState.InTime, 14, DisplayName = "just seen")]
    [DataRow(10.5, CePatchState.InTime, 3, DisplayName = "3.5 days left")]
    [DataRow(11.0, CePatchState.DueSoon, 3, DisplayName = "exactly 3 days left")]
    [DataRow(13.9, CePatchState.DueSoon, 0, DisplayName = "last day")]
    [DataRow(14.0, CePatchState.DueSoon, 0, DisplayName = "deadline instant")]
    [DataRow(14.01, CePatchState.Overdue, -1, DisplayName = "just past")]
    public void TheClockCountsFourteenDaysFromRelease(double daysAgo, CePatchState state, int daysLeft)
    {
        CeOutstandingUpdate update = Update("App", Now);
        DateTimeOffset at = update.ClockStartUtc.AddDays(daysAgo);
        Assert.AreEqual(state, CePatchClock.State(update, at));
        Assert.AreEqual(daysLeft, CePatchClock.DaysLeft(update, at));
    }

    private static CeWindowsPendingUpdate Pending(string title, DateTimeOffset? published, bool hidden) => new(title, published, hidden);

    private static CeWindowsPatchFacts FreshPatches(params CeWindowsPendingUpdate[] pending) =>
        new(Now.AddHours(-6), pending, Now.AddDays(-20), []);

    [TestMethod]
    [TestCategory("FR-CE-07")]
    public void AWindowsUpdatePublishedTwentyDaysAgoIsOverdueOnTheFirstScan()
    {
        CeCheckResult result = Check(Ready with { WindowsPatches = FreshPatches(Pending("2026-11 Cumulative Update for Windows 11 Version 25H2 (KB5070000)", Now.AddDays(-20), false)) }, CeCheckId.WindowsUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Fail, result.Outcome);
        Assert.AreEqual(CeReason.WindowsUpdatesOverdue, result.Reason);
        CeCheckResult hidden = Check(Ready with { WindowsPatches = FreshPatches(Pending("Hidden one", Now.AddDays(-15), true)) }, CeCheckId.WindowsUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Fail, hidden.Outcome, "a hidden update still counts");
        AssertSubjects(hidden, "Hidden one");
    }

    [TestMethod]
    [TestCategory("FR-CE-07")]
    public void PausedStaleOrPolicyLimitedWindowsUpdateCanNotPass()
    {
        Assert.AreEqual(CeCheckOutcome.Pass, Check(Ready with { WindowsPatches = FreshPatches() }, CeCheckId.WindowsUpdatesInstalled).Outcome);
        Assert.AreEqual(CeReason.WindowsUpdatesStopped, Check(Ready with { WindowsPatches = FreshPatches(), WindowsUpdate = new(false, Now.AddDays(5)) }, CeCheckId.WindowsUpdatesInstalled).Reason);
        Assert.AreEqual(CeReason.WindowsUpdatesStopped, Check(Ready with { WindowsPatches = FreshPatches(), WindowsUpdate = new(true, null) }, CeCheckId.WindowsUpdatesInstalled).Reason);
        CeCheckResult stale = Check(Ready with { WindowsPatches = FreshPatches() with { LastSearchSuccessUtc = Now.AddDays(-4) } }, CeCheckId.WindowsUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, stale.Outcome);
        Assert.AreEqual(CeReason.WindowsUpdateSearchStale, stale.Reason);
        Assert.AreEqual(CeReason.WindowsUpdateSearchStale, Check(Ready with { WindowsPatches = FreshPatches() with { LastSearchSuccessUtc = null } }, CeCheckId.WindowsUpdatesInstalled).Reason);
        CeCheckResult managed = Check(Ready with { WindowsPatches = FreshPatches() with { Policies = [new(CeWindowsUpdatePolicyKind.QualityUpdatesDeferred, 7), new(CeWindowsUpdatePolicyKind.ManagedUpdateServer)] } }, CeCheckId.WindowsUpdatesInstalled);
        Assert.AreEqual(CeReason.WindowsUpdatePolicyLimits, managed.Reason);
        AssertSubjects(managed, "deferred:7", "server");
        Assert.AreEqual(CeReason.WindowsQualityUpdateOld, Check(Ready with { WindowsPatches = FreshPatches() with { LastQualityUpdateUtc = Now.AddDays(-46) } }, CeCheckId.WindowsUpdatesInstalled).Reason);
        Assert.AreEqual(CeReason.WindowsQualityUpdateOld, Check(Ready with { WindowsPatches = FreshPatches() with { LastQualityUpdateUtc = null } }, CeCheckId.WindowsUpdatesInstalled).Reason);
        Assert.AreEqual(CeCheckOutcome.Unknown, Check(Ready with { WindowsPatches = FreshPatches() with { Pending = null } }, CeCheckId.WindowsUpdatesInstalled).Outcome);
        Assert.AreEqual(CeCheckOutcome.Unknown, Check(Ready with { WindowsPatches = null }, CeCheckId.WindowsUpdatesInstalled).Outcome);
        Assert.AreEqual(CeCheckOutcome.Fail, Check(Ready with { WindowsPatches = FreshPatches(Pending("Old", Now.AddDays(-30), false)), WindowsUpdate = new(false, Now.AddDays(5)) }, CeCheckId.WindowsUpdatesInstalled).Outcome, "overdue fails even while paused");
    }

    [TestMethod]
    [TestCategory("FR-CE-07")]
    public void WaitingWindowsUpdatesAreForReviewAndNeverWithinFourteenDaysWithoutADate()
    {
        CeCheckResult inTime = Check(Ready with { WindowsPatches = FreshPatches(Pending("A", Now.AddDays(-3), false), Pending("B", Now.AddDays(-10), false)) }, CeCheckId.WindowsUpdatesInstalled);
        Assert.AreEqual(CeReason.WindowsUpdatesWithinFourteenDays, inTime.Reason);
        AssertSubjects(inTime, "2", "4");
        CeCheckResult unknown = Check(Ready with { WindowsPatches = FreshPatches(Pending("A", Now.AddDays(-3), false), Pending("Undated", null, false)) }, CeCheckId.WindowsUpdatesInstalled);
        Assert.AreEqual(CeReason.WindowsUpdatesAgeUnknown, unknown.Reason);
        AssertSubjects(unknown, "Undated");
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    public void AnUpdateFirstSeenTodayButReleasedThirtyDaysAgoIsOverdue()
    {
        CeOutstandingUpdate released = Update("App", Now) with { ReleasedOn = DateOnly.FromDateTime(Now.AddDays(-30).UtcDateTime) };
        Assert.IsTrue(released.CountsFromRelease);
        Assert.AreEqual(new DateTimeOffset(released.ReleasedOn!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), released.ClockStartUtc);
        Assert.AreEqual(CePatchState.Overdue, CePatchClock.State(released, Now));
        CeCheckResult result = Check(Ready with { OutstandingAppUpdates = [released, Update("Other", Now.AddDays(-1))] }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Fail, result.Outcome);
        AssertSubjects(result, "App");
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    [DataRow(0.0, DisplayName = "seen just now")]
    [DataRow(7.0, DisplayName = "seen a week ago")]
    [DataRow(13.9, DisplayName = "seen 13.9 days ago")]
    public void AnUpdateWithNoReleaseDateIsNeverWithinFourteenDays(double daysAgo)
    {
        CeOutstandingUpdate unknown = Update("App", Now.AddDays(-daysAgo)) with { ReleasedOn = null };
        Assert.AreEqual(CePatchState.AgeUnknown, CePatchClock.State(unknown, Now));
        CeCheckResult result = Check(Ready with { OutstandingAppUpdates = [unknown, Update("Known", Now.AddDays(-1))] }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, result.Outcome);
        Assert.AreEqual(CeReason.AppUpdatesAgeUnknown, result.Reason, "not 'within 14 days'");
        AssertSubjects(result, "App");
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    public void FirstSeenStillProvesAnUpdateWithNoReleaseDateOverdue()
    {
        CeOutstandingUpdate unknown = Update("App", Now.AddDays(-15)) with { ReleasedOn = null };
        Assert.AreEqual(CePatchState.Overdue, CePatchClock.State(unknown, Now));
        Assert.AreEqual(CeReason.AppUpdatesOverdue, Check(Ready with { OutstandingAppUpdates = [unknown] }, CeCheckId.AppUpdatesInstalled).Reason);
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    [DataRow(-3, DisplayName = "dated after first seen")]
    [DataRow(10000, DisplayName = "before 2000")]
    public void AnImplausibleReleaseDateLeavesTheAgeUnknown(int daysBeforeSeen)
    {
        DateTimeOffset seen = Now.AddDays(-5);
        CeOutstandingUpdate update = Update("App", seen) with { ReleasedOn = DateOnly.FromDateTime(seen.UtcDateTime).AddDays(-daysBeforeSeen) };
        Assert.IsFalse(update.CountsFromRelease);
        Assert.AreEqual(seen, update.ClockStartUtc, "a release date can only bring the deadline forward");
        Assert.AreEqual(CePatchState.AgeUnknown, CePatchClock.State(update, Now));
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void AppsWithNoUpdateSourceMakeTheCheckConfirmNeverAPass()
    {
        CeInstalledApp[] apps = [new("Zed Tool", "1"), new("Acme Editor", "2", NoUpdateSource: true), new("Old Thing", null, NoUpdateSource: true), new("acme editor", "2", NoUpdateSource: true)];
        CeCheckResult result = Check(Ready with { OutstandingAppUpdates = [], InstalledApps = apps }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, result.Outcome);
        Assert.AreEqual(CeReason.AppsWithoutUpdateSource, result.Reason);
        AssertSubjects(result, "Acme Editor", "Old Thing");
        Assert.AreEqual(CeCheckOutcome.Pass, Check(Ready with { OutstandingAppUpdates = [], InstalledApps = [apps[0]] }, CeCheckId.AppUpdatesInstalled).Outcome);
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void OtherAccountsWhoseAppsWerentReadMakeTheCheckConfirmNeverAPass()
    {
        CeAppCoverage unread = new([new("alice", CeAccountAppsRead.Read), new("bob", CeAccountAppsRead.SignedOut), new("carol", CeAccountAppsRead.NoAccess)], ["Downloads"], false);
        CeCheckResult result = Check(Ready with { OutstandingAppUpdates = [], InstalledApps = [], AppCoverage = unread }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, result.Outcome);
        Assert.AreEqual(CeReason.OtherAccountsAppsNotRead, result.Reason);
        AssertSubjects(result, "bob", "carol");

        CeAppCoverage allRead = new([new("alice", CeAccountAppsRead.Read)], ["Downloads"], false);
        Assert.AreEqual(CeCheckOutcome.Pass, Check(Ready with { OutstandingAppUpdates = [], InstalledApps = [], AppCoverage = allRead }, CeCheckId.AppUpdatesInstalled).Outcome);

        CeInstalledApp portable = new("PuTTY", "0.76", NoUpdateSource: true) { Origin = CeAppOrigin.Portable, Where = @"Downloads\putty.exe" };
        CeCheckResult untracked = Check(Ready with { OutstandingAppUpdates = [], InstalledApps = [portable], AppCoverage = unread }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeReason.AppsWithoutUpdateSource, untracked.Reason, "apps PC Steward found come before accounts it couldn't read");
    }

    [TestMethod]
    [TestCategory("FR-CE-10")]
    public void APortableOrOtherAccountsProgramOutOfSupportFails()
    {
        CeInstalledApp otherAccount = new("Python 3.8.10 (64-bit)", "3.8.10", NoUpdateSource: true) { Origin = CeAppOrigin.OtherAccount, Where = "alice" };
        CeCheckResult result = Check(Ready with { InstalledApps = [otherAccount] }, CeCheckId.UnsupportedSoftwareRemoved);
        Assert.AreEqual(CeCheckOutcome.Fail, result.Outcome);
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    [DataRow("1.0.0", "1.1.0", true, DisplayName = "newer")]
    [DataRow("1.1.0", "1.1.0", false, DisplayName = "same")]
    [DataRow("1.2.0", "1.1.0", false, DisplayName = "older")]
    [DataRow("1.0.0", null, false, DisplayName = "no available version")]
    [DataRow("2024.1-custom", "2024.2-custom", true, DisplayName = "incomparable but different counts")]
    [DataRow(null, "1.1.0", false, DisplayName = "installed version unknown")]
    public void AnUpdateIsOutstandingWhenTheSourceOffersADifferentNewerVersion(string? installed, string? available, bool expected) =>
        Assert.AreEqual(expected, CePatchClock.IsOutstanding(new("winget", "Id", "App", null, installed, available, "user", "x64", null)));

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void SoftwarePastItsEndOfSupportFailsAndFindingNoneIsForReview()
    {
        CeInstalledApp[] apps =
        [
            new("Microsoft .NET Runtime - 6.0.36 (x64)", "6.0.36"),
            new("Microsoft Windows Desktop Runtime - 8.0.11 (x64)", "8.0.11"),
            new("Microsoft .NET Framework 4.8.1 SDK", "4.8.03928"),
            new("Python 3.12.4 (64-bit)", "3.12.4"),
            new("Node.js", "20.11.1"),
            new("Microsoft Office LTSC Professional Plus 2021", "16.0"),
            new("Microsoft Office Home and Business 2021", "16.0")
        ];
        CeCheckResult found = Check(Ready with { InstalledApps = apps }, CeCheckId.UnsupportedSoftwareRemoved);
        Assert.AreEqual(CeCheckOutcome.Fail, found.Outcome);
        AssertSubjects(found, "Microsoft .NET Runtime - 6.0.36 (x64)", "Microsoft Office Home and Business 2021", "Microsoft Office LTSC Professional Plus 2021", "Microsoft Windows Desktop Runtime - 8.0.11 (x64)", "Node.js");

        CeCheckResult beforeEnd = Check(Ready with { InstalledApps = [new("Microsoft Windows Desktop Runtime - 8.0.11 (x64)", "8.0.11")] }, CeCheckId.UnsupportedSoftwareRemoved, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.AreEqual(CeCheckOutcome.Review, beforeEnd.Outcome, ".NET 8 is still supported until 10 November 2026");
        Assert.AreEqual(CeReason.NoKnownUnsupportedSoftware, beforeEnd.Reason);

        Assert.AreEqual(CeReason.InstalledAppsNotScanned, Check(Ready with { InstalledApps = null }, CeCheckId.UnsupportedSoftwareRemoved).Reason);
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    [DataRow("Python 3.10.11 (64-bit)", "3.10.11", "Python 3.10")]
    [DataRow("Python 3.11.9 (64-bit)", "3.11.9", null)]
    [DataRow("Node.js", "23.11.0", "Node.js 23")]
    [DataRow("Node.js", "25.2.1", "Node.js 25")]
    [DataRow("Node.js", "24.11.0", null)]
    [DataRow("Java(TM) SE Development Kit 22.0.2 (64-bit)", "22.0.2.0", "Java 22 (short-term)")]
    [DataRow("Eclipse Temurin JDK with Hotspot 24.0.1+9 (x64)", "24.0.1.9", "Java 24 (short-term)")]
    [DataRow("Eclipse Temurin JDK with Hotspot 21.0.5+11 (x64)", "21.0.5.11", null)]
    [DataRow("Java(TM) SE Development Kit 25.0.1 (64-bit)", "25.0.1.0", null)]
    [DataRow("Microsoft Build of OpenJDK with Hotspot 17.0.13+11 (x64)", "17.0.13.11", null)]
    public void TheSecondReviewsEndOfSupportEntriesMatch(string name, string version, string? product)
    {
        IReadOnlyList<CeUnsupportedApp> found = CeEndOfLifeCatalog.Unsupported([new(name, version)], new DateOnly(2026, 12, 8));
        Assert.AreEqual(product, found.SingleOrDefault()?.Entry.Product, name);
    }

    [TestMethod]
    [TestCategory("FR-CE-09")]
    public void UnlockLengthPassesOnlyWhenWindowsEnforcesSixAndIsNeverAPassUnread()
    {
        CeCheckResult enforced = Check(Ready with { Unlock = new(6, 8) }, CeCheckId.UnlockCredentialLength);
        Assert.AreEqual(CeCheckOutcome.Pass, enforced.Outcome);
        AssertSubjects(enforced, "6", "8");
        CeCheckResult byDefault = Check(Ready with { Unlock = new(null, 8) }, CeCheckId.UnlockCredentialLength);
        Assert.AreEqual(CeCheckOutcome.Review, byDefault.Outcome, "Windows' default PIN minimum is 4");
        AssertSubjects(byDefault, "4", "8", "default");
        AssertSubjects(Check(Ready with { Unlock = new(6, 0) }, CeCheckId.UnlockCredentialLength), "6", "0", "policy");
        Assert.AreEqual(CeCheckOutcome.Unknown, Check(Ready with { Unlock = null }, CeCheckId.UnlockCredentialLength).Outcome);
        Assert.AreEqual(CeControl.SecureConfiguration, CeCheckResult.ControlOf(CeCheckId.UnlockCredentialLength));
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void EveryEndOfSupportEntryIsDatedOnOrBeforeTheCatalogCheck()
    {
        foreach (CeEndOfLifeEntry entry in CeEndOfLifeCatalog.Entries)
            Assert.IsTrue(entry.EndOfSupport <= CeEndOfLifeCatalog.CheckedOn, entry.Product);
        Assert.AreEqual(CeEndOfLifeCatalog.Entries.Count, CeEndOfLifeCatalog.Entries.Select(entry => entry.Product).Distinct().Count(), "each product once");
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void AnAdministratorDailyAccountOrDisabledUacFails()
    {
        Assert.AreEqual(CeCheckOutcome.Fail, Check(Ready with { UserAccess = new(true, 1, 5) }, CeCheckId.DailyAccountNotAdministrator).Outcome);
        Assert.AreEqual(CeReason.UacDisabled, Check(Ready with { UserAccess = new(false, 0, 5) }, CeCheckId.UacOn).Reason);
        Assert.AreEqual(CeReason.UacElevatesWithoutPrompt, Check(Ready with { UserAccess = new(false, 1, 0) }, CeCheckId.UacOn).Reason);
        Assert.AreEqual(CeCheckOutcome.Pass, Check(Ready with { UserAccess = new(false, null, null) }, CeCheckId.UacOn).Outcome, "Windows' default is UAC on");
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void MalwareProtectionMustBeOnAndUpToDate()
    {
        Assert.AreEqual(CeReason.NoActiveProtection, Check(Ready with { Antimalware = [] }, CeCheckId.MalwareProtectionOn).Reason);
        Assert.AreEqual(CeReason.NoActiveProtection, Check(Ready with { Antimalware = [new("Defender", false, true)] }, CeCheckId.MalwareProtectionOn).Reason);
        CeCheckResult stale = Check(Ready with { Antimalware = [new("Defender", true, false)] }, CeCheckId.MalwareProtectionOn);
        Assert.AreEqual(CeCheckOutcome.Fail, stale.Outcome);
        Assert.AreEqual(CeReason.ProtectionOutOfDate, stale.Reason);
        Assert.AreEqual(CeCheckOutcome.Pass, Check(Ready with { Antimalware = [new("Defender", false, false), new("Contoso AV", true, true)] }, CeCheckId.MalwareProtectionOn).Outcome);
    }

    [TestMethod]
    [TestCategory("FR-CE-01")]
    public void SmartScreenTurnedOffByPolicyFails()
    {
        Assert.AreEqual(CeCheckOutcome.Fail, Check(Ready with { SmartScreen = new(0, null) }, CeCheckId.WebProtectionOn).Outcome);
        Assert.AreEqual(CeCheckOutcome.Fail, Check(Ready with { SmartScreen = new(null, 0) }, CeCheckId.WebProtectionOn).Outcome);
        Assert.AreEqual(CeCheckOutcome.Review, Check(Ready with { SmartScreen = new(1, 1) }, CeCheckId.WebProtectionOn).Outcome);
    }

    private static void AssertSubjects(CeCheckResult result, params string[] expected) => CollectionAssert.AreEqual(expected, result.Subjects.ToArray(), result.Id.ToString());

    /// <summary>A waiting update released the day it was first seen, so its age is known.</summary>
    private static CeOutstandingUpdate Update(string name, DateTimeOffset firstSeen) => new("winget", name + ".Id", name, "1.0", "2.0", firstSeen, DateOnly.FromDateTime(firstSeen.UtcDateTime));

    [TestMethod]
    [TestCategory("FR-CE-04b")]
    public void NothingWaitingPassesOnlyAfterAnUpdateCheckWithinThreeDays()
    {
        // Saved results can be up to 30 days old; "nothing waiting" from then says nothing about updates released since.
        Assert.AreEqual(CeCheckOutcome.Pass, Check(Ready with { AppUpdatesCheckedUtc = Now.AddDays(-3) }, CeCheckId.AppUpdatesInstalled).Outcome);
        CeCheckResult stale = Check(Ready with { AppUpdatesCheckedUtc = Now.AddDays(-3).AddMinutes(-1) }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, stale.Outcome);
        Assert.AreEqual(CeReason.AppUpdateCheckStale, stale.Reason);
        Assert.AreEqual("2026-12-05", stale.Subjects.Single());
        CeCheckResult unknown = Check(Ready with { AppUpdatesCheckedUtc = null }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeReason.AppUpdateCheckStale, unknown.Reason);
        Assert.HasCount(0, unknown.Subjects);
        // An overdue update still fails however old the check is.
        CeOutstandingUpdate overdue = new("winget", "VideoLAN.VLC", "VLC media player", "3.0.20", "3.0.21", Now.AddDays(-20), DateOnly.FromDateTime(Now.UtcDateTime).AddDays(-20));
        Assert.AreEqual(CeCheckOutcome.Fail, Check(Ready with { OutstandingAppUpdates = [overdue], AppUpdatesCheckedUtc = Now.AddDays(-10) }, CeCheckId.AppUpdatesInstalled).Outcome);
    }

    private static CeCheckResult Check(CeDeviceFacts facts, CeCheckId id, DateTimeOffset? at = null) => Find(CeReadinessRules.Evaluate(facts, at ?? Now), id);

    private static CeCheckResult Find(IReadOnlyList<CeCheckResult> results, CeCheckId id) => results.Single(result => result.Id == id);
}

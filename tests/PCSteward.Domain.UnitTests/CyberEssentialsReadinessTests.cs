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
        AppUpdatesWaiting = 0,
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
    [TestCategory("FR-CE-01")]
    public void WaitingAppUpdatesAreForReviewUntilTheFourteenDayClockExists()
    {
        CeCheckResult result = Check(Ready with { AppUpdatesWaiting = 3 }, CeCheckId.AppUpdatesInstalled);
        Assert.AreEqual(CeCheckOutcome.Review, result.Outcome);
        AssertSubjects(result, "3");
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

    private static CeCheckResult Check(CeDeviceFacts facts, CeCheckId id, DateTimeOffset? at = null) => Find(CeReadinessRules.Evaluate(facts, at ?? Now), id);

    private static CeCheckResult Find(IReadOnlyList<CeCheckResult> results, CeCheckId id) => results.Single(result => result.Id == id);
}

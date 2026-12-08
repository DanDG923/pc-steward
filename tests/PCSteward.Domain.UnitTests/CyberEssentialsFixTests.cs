using PCSteward.Domain;

namespace PCSteward.Domain.UnitTests;

/// <summary>
/// FR-CE-05 (ADR-037): which findings get a one-click fix, the only request shape the helper accepts, the read-before-write rules
/// that never make a setting weaker, and how a fresh check confirms a fix.
/// </summary>
[TestClass]
public sealed class CyberEssentialsFixTests
{
    private static readonly CeFixId[] AllFixes = [CeFixId.AutoPlayOff, CeFixId.GuestAccountOff, CeFixId.LockoutAtTen, CeFixId.UacOn];
    private static readonly CeFixId[] AutoPlayAndUac = [CeFixId.AutoPlayOff, CeFixId.UacOn];

    private static CeCheckResult Result(CeCheckId id, CeCheckOutcome outcome, CeReason reason) => new(id, CeCheckResult.ControlOf(id), outcome, reason, []);

    [TestMethod]
    public void OnlyFailingSettingsThatAreSafeToChangeGetAOneClickFix()
    {
        Assert.AreEqual(CeFixId.AutoPlayOff, CeFixCatalog.For(Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Fail, CeReason.AutoPlayEnabled)));
        Assert.AreEqual(CeFixId.GuestAccountOff, CeFixCatalog.For(Result(CeCheckId.BuiltInAccountsOff, CeCheckOutcome.Fail, CeReason.GuestEnabled)));
        Assert.AreEqual(CeFixId.GuestAccountOff, CeFixCatalog.For(Result(CeCheckId.BuiltInAccountsOff, CeCheckOutcome.Fail, CeReason.GuestAndBuiltInAdministratorEnabled)));
        Assert.AreEqual(CeFixId.LockoutAtTen, CeFixCatalog.For(Result(CeCheckId.UnlockLockout, CeCheckOutcome.Fail, CeReason.LockoutNever)));
        Assert.AreEqual(CeFixId.LockoutAtTen, CeFixCatalog.For(Result(CeCheckId.UnlockLockout, CeCheckOutcome.Fail, CeReason.LockoutAboveTen)));
        Assert.AreEqual(CeFixId.UacOn, CeFixCatalog.For(Result(CeCheckId.UacOn, CeCheckOutcome.Fail, CeReason.UacDisabled)));

        // The built-in Administrator may be the account the owner signs in with: guided steps only.
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.BuiltInAccountsOff, CeCheckOutcome.Fail, CeReason.BuiltInAdministratorEnabled)));
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.DailyAccountNotAdministrator, CeCheckOutcome.Fail, CeReason.DailyAccountAdministrator)));
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.FirewallOn, CeCheckOutcome.Fail, CeReason.ProfilesOff)));
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.WindowsAutomaticUpdates, CeCheckOutcome.Fail, CeReason.UpdatesPaused)));
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.MalwareProtectionOn, CeCheckOutcome.Fail, CeReason.NoActiveProtection)));
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.WebProtectionOn, CeCheckOutcome.Fail, CeReason.SmartScreenOffByPolicy)));

        // Nothing is offered for a check that passed, needs confirming or couldn't be read.
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled)));
        Assert.IsNull(CeFixCatalog.For(Result(CeCheckId.UacOn, CeCheckOutcome.Unknown, CeReason.NotRead)));
    }

    [TestMethod]
    public void EveryFixAnswersTheCheckItIsOfferedFor()
    {
        foreach (CeFixId fix in CeFixCatalog.All)
            Assert.IsTrue(Enum.IsDefined(CeFixCatalog.CheckOf(fix)));
        CollectionAssert.AreEqual(AllFixes, CeFixCatalog.All.ToArray());
    }

    [TestMethod]
    public void OfferedFixesAreListedOnceInCatalogOrder()
    {
        CeCheckResult[] results =
        [
            Result(CeCheckId.UacOn, CeCheckOutcome.Fail, CeReason.UacDisabled),
            Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Fail, CeReason.AutoPlayEnabled),
            Result(CeCheckId.FirewallOn, CeCheckOutcome.Fail, CeReason.ProfilesOff),
        ];
        CollectionAssert.AreEqual(AutoPlayAndUac, CeFixCatalog.Offered(results).ToArray());
        Assert.IsTrue(CeFixCatalog.IsCanonicalRequest(CeFixCatalog.Offered(results)));
    }

    [TestMethod]
    public void ARequestNamesOneToFourKnownFixesOnceInCatalogOrder()
    {
        Assert.IsTrue(CeFixCatalog.IsCanonicalRequest([CeFixId.LockoutAtTen]));
        Assert.IsTrue(CeFixCatalog.IsCanonicalRequest(AllFixes));
        Assert.IsFalse(CeFixCatalog.IsCanonicalRequest(null));
        Assert.IsFalse(CeFixCatalog.IsCanonicalRequest([]));
        Assert.IsFalse(CeFixCatalog.IsCanonicalRequest([CeFixId.UacOn, CeFixId.AutoPlayOff]), "out of order");
        Assert.IsFalse(CeFixCatalog.IsCanonicalRequest([CeFixId.UacOn, CeFixId.UacOn]), "repeated");
        Assert.IsFalse(CeFixCatalog.IsCanonicalRequest([(CeFixId)99]), "unknown");
    }

    [TestMethod]
    public void AutoPlayIsWrittenOnlyWhenSomeDriveTypeIsStillCovered()
    {
        Assert.AreEqual(0xFF, CeFixRules.AutoPlayPolicy(null));
        Assert.AreEqual(0xFF, CeFixRules.AutoPlayPolicy(0x91), "Windows' usual default gains every drive type");
        Assert.AreEqual(0x1FF, CeFixRules.AutoPlayPolicy(0x100), "bits above the drive types are kept");
        Assert.IsNull(CeFixRules.AutoPlayPolicy(0xFF));
        Assert.IsNull(CeFixRules.AutoPlayPolicy(0x1FF));
    }

    [TestMethod]
    public void TheGuestAccountGainsTheDisabledFlagAndKeepsTheRest()
    {
        Assert.AreEqual(0x10201 | 0x2, CeFixRules.GuestFlags(0x10201));
        Assert.IsNull(CeFixRules.GuestFlags(0x10203));
    }

    [TestMethod]
    public void TheLockoutRuleNeverLoosensAStricterThreshold()
    {
        Assert.IsNull(CeFixRules.Lockout(new(1800, 1800, 5)), "5 is stricter than 10: left alone");
        Assert.IsNull(CeFixRules.Lockout(new(600, 600, 10)));
        Assert.AreEqual(new CeLockoutPolicy(600, 600, 10), CeFixRules.Lockout(new(0, 0, 0)), "no lockout time set: 10 minutes");
        Assert.AreEqual(new CeLockoutPolicy(1800, 1800, 10), CeFixRules.Lockout(new(1800, 1800, 0)), "an existing time is kept");
        Assert.AreEqual(new CeLockoutPolicy(900, 600, 10), CeFixRules.Lockout(new(900, 0, 50)));
        Assert.AreEqual(new CeLockoutPolicy(300, 300, 10), CeFixRules.Lockout(new(300, 1800, 0)), "the reset window can't outlast the lockout");
        Assert.AreEqual(new CeLockoutPolicy(CeFixRules.Forever, 1800, 10), CeFixRules.Lockout(new(CeFixRules.Forever, 1800, 0)), "an admin-unlock lockout is kept");
    }

    [TestMethod]
    public void UacValuesAreWrittenOnlyWhenOff()
    {
        Assert.IsNull(CeFixRules.Uac(1, 5));
        Assert.IsNull(CeFixRules.Uac(null, null), "Windows' defaults are on");
        Assert.IsNull(CeFixRules.Uac(1, 2), "a stricter prompt is left alone");
        Assert.AreEqual(new CeUacChange(1, null), CeFixRules.Uac(0, 5));
        Assert.AreEqual(new CeUacChange(null, 5), CeFixRules.Uac(1, 0));
        Assert.AreEqual(new CeUacChange(1, 5), CeFixRules.Uac(0, 0));
    }

    [TestMethod]
    public void OnlyAFreshCheckConfirmsAFix()
    {
        CeCheckResult autoPlayOff = Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled);
        CeCheckResult autoPlayOn = Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Fail, CeReason.AutoPlayEnabled);
        Assert.AreEqual(CeFixVerdict.Fixed, CeFixCatalog.Verify(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, autoPlayOff));
        Assert.AreEqual(CeFixVerdict.Fixed, CeFixCatalog.Verify(CeFixId.AutoPlayOff, CeFixApplyOutcome.AlreadySet, autoPlayOff));
        Assert.AreEqual(CeFixVerdict.StillFailing, CeFixCatalog.Verify(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, autoPlayOn), "a policy may set it back");
        Assert.AreEqual(CeFixVerdict.NotChanged, CeFixCatalog.Verify(CeFixId.AutoPlayOff, CeFixApplyOutcome.Failed, autoPlayOff));
        Assert.AreEqual(CeFixVerdict.NotConfirmed, CeFixCatalog.Verify(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, null));
        Assert.AreEqual(CeFixVerdict.NotConfirmed, CeFixCatalog.Verify(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Unknown, CeReason.NotRead)));
        Assert.AreEqual(CeFixVerdict.NotConfirmed, CeFixCatalog.Verify(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, Result(CeCheckId.UacOn, CeCheckOutcome.Pass, CeReason.UacEnabled)), "another check's result proves nothing");

        Assert.AreEqual(CeFixVerdict.FixedAfterRestart,
            CeFixCatalog.Verify(CeFixId.UacOn, CeFixApplyOutcome.AppliedRestartNeeded, Result(CeCheckId.UacOn, CeCheckOutcome.Pass, CeReason.UacEnabled)));

        // The Guest fix is confirmed even while the built-in Administrator (guided only) still fails the same check.
        Assert.AreEqual(CeFixVerdict.Fixed, CeFixCatalog.Verify(CeFixId.GuestAccountOff, CeFixApplyOutcome.Applied,
            Result(CeCheckId.BuiltInAccountsOff, CeCheckOutcome.Fail, CeReason.BuiltInAdministratorEnabled)));
        Assert.AreEqual(CeFixVerdict.StillFailing, CeFixCatalog.Verify(CeFixId.GuestAccountOff, CeFixApplyOutcome.Applied,
            Result(CeCheckId.BuiltInAccountsOff, CeCheckOutcome.Fail, CeReason.GuestAndBuiltInAdministratorEnabled)));
    }
}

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
    public void TheLockoutRuleNeverLoosensAStricterSetting()
    {
        Assert.IsNull(CeFixRules.Lockout(new(1800, 1800, 5)), "5 is stricter than 10: left alone");
        Assert.IsNull(CeFixRules.Lockout(new(600, 600, 10)));
        Assert.AreEqual(new CeLockoutPolicy(0, 600, 10), CeFixRules.Lockout(new(0, 0, 0)), "0 may be \"until an administrator unlocks\": kept");
        Assert.AreEqual(new CeLockoutPolicy(1800, 1800, 10), CeFixRules.Lockout(new(1800, 1800, 0)), "an existing time is kept");
        Assert.AreEqual(new CeLockoutPolicy(900, 600, 10), CeFixRules.Lockout(new(900, 0, 50)));
        Assert.AreEqual(new CeLockoutPolicy(1800, 1800, 10), CeFixRules.Lockout(new(300, 1800, 0)), "the duration rises to the window, never the reverse");
        Assert.AreEqual(new CeLockoutPolicy(CeFixRules.Forever, 1800, 10), CeFixRules.Lockout(new(CeFixRules.Forever, 1800, 0)), "an admin-unlock lockout is kept");
        Assert.IsTrue(new CeLockoutPolicy(0, 600, 0).UntilAdministratorUnlocks);
        Assert.IsTrue(new CeLockoutPolicy(CeFixRules.Forever, 600, 0).UntilAdministratorUnlocks);
        Assert.IsFalse(new CeLockoutPolicy(600, 600, 0).UntilAdministratorUnlocks);
    }

    // ---- ADR-037 review item 2: "never weaker", for every starting state ----------------------------------------------------

    private static readonly uint[] LockoutSamples = [0, 1, 59, 60, 300, 599, 600, 601, 1800, 86_400, 5_999_940, int.MaxValue, CeFixRules.Forever - 1, CeFixRules.Forever];
    private static readonly int?[] DwordSamples = [null, int.MinValue, -1, 0, 1, 2, 3, 4, 5, 6, 0x91, 0xFE, 0xFF, 0x100, 0x1FF, 0x7FFF_FFFF];

    /// <summary>Lockout strictness, independent of the rule: a lower non-zero threshold, a longer lockout and a longer window are stricter.</summary>
    private static ulong ThresholdLooseness(uint threshold) => threshold == 0 ? ulong.MaxValue : threshold;
    private static ulong DurationStrength(uint duration) => duration is 0 or CeFixRules.Forever ? ulong.MaxValue : duration;

    [TestMethod]
    public void TheLockoutFixIsNeverWeakerFromAnyStartingState()
    {
        int written = 0;
        foreach (uint duration in LockoutSamples)
            foreach (uint window in LockoutSamples)
                foreach (uint threshold in LockoutSamples)
                {
                    CeLockoutPolicy before = new(duration, window, threshold);
                    if (CeFixRules.Lockout(before) is not { } after)
                    {
                        Assert.IsTrue(threshold is >= 1 and <= 10, $"{before} needs the fix");
                        continue;
                    }
                    written++;
                    Assert.AreEqual(10u, after.Threshold);
                    Assert.IsLessThanOrEqualTo(ThresholdLooseness(before.Threshold), ThresholdLooseness(after.Threshold), $"threshold from {before}");
                    Assert.IsGreaterThanOrEqualTo(DurationStrength(before.DurationSeconds), DurationStrength(after.DurationSeconds), $"duration from {before}");
                    Assert.IsGreaterThanOrEqualTo(before.ObservationWindowSeconds, after.ObservationWindowSeconds, $"window from {before}");
                    Assert.IsTrue(after.UntilAdministratorUnlocks || after.ObservationWindowSeconds <= after.DurationSeconds
                        || before.ObservationWindowSeconds > CeFixRules.MaximumTimedLockoutSeconds, $"Windows accepts {after}");
                    Assert.AreEqual(before.UntilAdministratorUnlocks, after.UntilAdministratorUnlocks, $"an administrator-only unlock is never changed, from {before}");
                    Assert.IsNull(CeFixRules.Lockout(after), $"{after} is settled");
                }
        Assert.IsGreaterThan(1000, written);
    }

    [TestMethod]
    public void TheAutoPlayFixOnlyAddsDriveTypesFromAnyStartingState()
    {
        foreach (int? before in DwordSamples)
        {
            if (CeFixRules.AutoPlayPolicy(before) is not { } after)
            {
                Assert.AreEqual(0xFF, before!.Value & 0xFF, $"{before} needs the fix");
                continue;
            }
            Assert.AreEqual(0xFF, after & 0xFF);
            Assert.AreEqual(before ?? 0, after & (before ?? 0), $"every bit of {before} is kept");
            Assert.IsNull(CeFixRules.AutoPlayPolicy(after));
        }
    }

    [TestMethod]
    public void TheGuestFixOnlyAddsTheDisabledFlagFromAnyStartingState()
    {
        foreach (int? sample in DwordSamples)
        {
            int before = sample ?? 0;
            if (CeFixRules.GuestFlags(before) is not { } after)
            {
                Assert.AreNotEqual(0, before & CeFixRules.AccountDisabledFlag);
                continue;
            }
            Assert.AreEqual(before | CeFixRules.AccountDisabledFlag, after);
        }
    }

    [TestMethod]
    public void TheUacFixChangesOnlyTheOffValuesFromAnyStartingState()
    {
        foreach (int? lua in DwordSamples)
            foreach (int? consent in DwordSamples)
            {
                CeUacChange? change = CeFixRules.Uac(lua, consent);
                Assert.AreEqual(lua == 0 ? 1 : null, change?.EnableLua, $"EnableLUA from {lua}");
                Assert.AreEqual(consent == 0 ? 5 : null, change?.ConsentPromptBehaviorAdmin, $"ConsentPromptBehaviorAdmin from {consent}: only 'elevate without prompting' changes");
                Assert.AreEqual(lua != 0 && consent != 0, change is null);
            }
    }

    [TestMethod]
    public void PlannedValuesFollowTheRulesAndKeepTheirShape()
    {
        CollectionAssert.AreEqual(new long?[] { 0xFF }, CeFixValues.Planned(CeFixId.AutoPlayOff, [0x91])!.ToArray());
        Assert.IsNull(CeFixValues.Planned(CeFixId.AutoPlayOff, [0xFF]));
        CollectionAssert.AreEqual(new long?[] { 1 }, CeFixValues.Planned(CeFixId.GuestAccountOff, [0])!.ToArray());
        Assert.IsNull(CeFixValues.Planned(CeFixId.GuestAccountOff, [1]));
        CollectionAssert.AreEqual(new long?[] { 1800, 1800, 10 }, CeFixValues.Planned(CeFixId.LockoutAtTen, [300, 1800, 0])!.ToArray());
        CollectionAssert.AreEqual(new long?[] { 1, 2 }, CeFixValues.Planned(CeFixId.UacOn, [0, 2])!.ToArray());
        CollectionAssert.AreEqual(new long?[] { null, 5 }, CeFixValues.Planned(CeFixId.UacOn, [null, 0])!.ToArray());
        Assert.IsFalse(CeFixValues.IsValid(CeFixId.LockoutAtTen, [1, 2]));
        Assert.IsFalse(CeFixValues.IsValid(CeFixId.LockoutAtTen, [null, 2, 3]));
        Assert.IsFalse(CeFixValues.IsValid(CeFixId.GuestAccountOff, [2]));
        Assert.IsFalse(CeFixValues.IsValid(CeFixId.UacOn, [1L + int.MaxValue, 0]));
        Assert.ThrowsExactly<ArgumentException>(() => CeFixValues.Planned(CeFixId.UacOn, [1]));
    }

    [TestMethod]
    public void TheDesktopReadsTheSameValuesTheFixDoes()
    {
        CeDeviceFacts facts = new()
        {
            AutoPlay = new(0x91, 0xFF, 1),
            LocalAccounts = [new("Visitor", 501, true, false)],
            Lockout = new(1800, 1800, 0),
            UserAccess = new(true, 0, 5),
        };
        CollectionAssert.AreEqual(new long?[] { 0x91 }, CeFixValues.Read(CeFixId.AutoPlayOff, facts)!.ToArray(), "the machine-wide policy, which the fix writes");
        CollectionAssert.AreEqual(new long?[] { 0 }, CeFixValues.Read(CeFixId.GuestAccountOff, facts)!.ToArray(), "by relative ID 501, whatever its name");
        CollectionAssert.AreEqual(new long?[] { 1800, 1800, 0 }, CeFixValues.Read(CeFixId.LockoutAtTen, facts)!.ToArray());
        CollectionAssert.AreEqual(new long?[] { 0, 5 }, CeFixValues.Read(CeFixId.UacOn, facts)!.ToArray());
        Assert.IsNull(CeFixValues.Read(CeFixId.LockoutAtTen, new CeDeviceFacts()));
        foreach (CeFixId fix in CeFixCatalog.All) Assert.IsTrue(CeFixValues.IsValid(fix, CeFixValues.Read(fix, facts)), fix.ToString());
    }

    [TestMethod]
    public void AManagedPcIsOfferedNoFixes()
    {
        CeCheckResult[] failing = [Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Fail, CeReason.AutoPlayEnabled)];
        Assert.AreEqual(0, CeFixCatalog.Offered(failing, new(true, false, false, "CONTOSO")).Count);
        Assert.AreEqual(0, CeFixCatalog.Offered(failing, new(false, true, null)).Count);
        Assert.AreEqual(0, CeFixCatalog.Offered(failing, new(null, null, true)).Count);
        Assert.AreEqual(1, CeFixCatalog.Offered(failing, new(false, false, false)).Count);
        Assert.AreEqual(1, CeFixCatalog.Offered(failing, new(null, null, null)).Count, "unread isn't managed; the dialog says it couldn't tell");
        Assert.AreEqual(1, CeFixCatalog.Offered(failing).Count);
    }

    [TestMethod]
    public void TheLockoutFixStaysOnOfferIfNeverLockingBecomesConfirm() =>
        Assert.AreEqual(CeFixId.LockoutAtTen, CeFixCatalog.For(Result(CeCheckId.UnlockLockout, CeCheckOutcome.Review, CeReason.LockoutNever)));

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

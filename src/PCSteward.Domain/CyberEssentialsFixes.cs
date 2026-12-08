namespace PCSteward.Domain;

/// <summary>
/// FR-CE-05 (ADR-037): the closed set of settings PC Steward can change for a Cyber Essentials finding, after the owner confirms.
/// Each fix only ever makes the setting stricter, and the elevated helper reads the setting first, so a fix never weakens a
/// setting that is already stricter than Cyber Essentials asks. Nothing else can be asked for: a request carries only these
/// names, never a path, a value or a command.
/// </summary>
public enum CeFixId
{
    /// <summary>Sets the machine <c>NoDriveTypeAutoRun</c> policy to cover every drive type (0xFF), keeping any higher bits.</summary>
    AutoPlayOff,

    /// <summary>Disables the built-in Guest account (relative ID 501).</summary>
    GuestAccountOff,

    /// <summary>
    /// Sets the account lockout threshold to 10 when it is 0 (never) or above 10. A threshold of 1 to 10 is left alone. A lockout
    /// duration or reset window of 0 becomes 10 minutes; any other duration and window are kept.
    /// </summary>
    LockoutAtTen,

    /// <summary>Sets <c>EnableLUA</c> to 1 when it is 0, and <c>ConsentPromptBehaviorAdmin</c> to 5 (the default) when it is 0.</summary>
    UacOn,
}

/// <summary>What the elevated helper did with one fix.</summary>
public enum CeFixApplyOutcome
{
    /// <summary>The setting was changed and read back as changed.</summary>
    Applied,

    /// <summary>The setting was changed and read back as changed; Windows uses it after a restart.</summary>
    AppliedRestartNeeded,

    /// <summary>The setting already met the rule, so nothing was written.</summary>
    AlreadySet,

    /// <summary>The setting couldn't be read, written or read back.</summary>
    Failed,
}

/// <summary>What the owner sees for a fix once PC Steward has read the settings again.</summary>
public enum CeFixVerdict
{
    /// <summary>The fresh check no longer shows the finding this fix is for.</summary>
    Fixed,

    /// <summary>As <see cref="Fixed"/>, but Windows uses the setting only after a restart.</summary>
    FixedAfterRestart,

    /// <summary>The helper reported success, but the fresh check still shows the finding (for example, a policy sets it back).</summary>
    StillFailing,

    /// <summary>The helper couldn't change the setting.</summary>
    NotChanged,

    /// <summary>The settings couldn't be read again, so PC Steward can't say whether the fix worked.</summary>
    NotConfirmed,
}

/// <summary>
/// FR-CE-05 (ADR-037): which findings have a one-click fix, and how a fresh check confirms it. Findings without one keep the guided
/// steps: the built-in Administrator (it may be the account the owner signs in with), an administrator daily account (a second
/// account is needed first), paused or disabled Windows updates, anti-malware, SmartScreen policy, MFA, and the firewall (the
/// elevated helper is a Native AOT image, so the firewall's COM interface isn't available to it in this pilot).
/// </summary>
public static class CeFixCatalog
{
    /// <summary>Every fix, in the order requests and responses list them.</summary>
    public static IReadOnlyList<CeFixId> All { get; } = Enum.GetValues<CeFixId>();

    /// <summary>The one-click fix for a failing check, or null when the finding has guided steps only.</summary>
    public static CeFixId? For(CeCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Outcome != CeCheckOutcome.Fail) return null;
        return result.Id switch
        {
            CeCheckId.AutoPlayOff => CeFixId.AutoPlayOff,
            CeCheckId.BuiltInAccountsOff when result.Reason is CeReason.GuestEnabled or CeReason.GuestAndBuiltInAdministratorEnabled => CeFixId.GuestAccountOff,
            CeCheckId.UnlockLockout when result.Reason is CeReason.LockoutNever or CeReason.LockoutAboveTen => CeFixId.LockoutAtTen,
            CeCheckId.UacOn => CeFixId.UacOn,
            _ => null
        };
    }

    /// <summary>The fixes on offer for a set of results, once each, in catalog order.</summary>
    public static IReadOnlyList<CeFixId> Offered(IEnumerable<CeCheckResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        HashSet<CeFixId> offered = [.. results.Select(For).OfType<CeFixId>()];
        return [.. All.Where(offered.Contains)];
    }

    /// <summary>The check each fix answers.</summary>
    public static CeCheckId CheckOf(CeFixId fix) => fix switch
    {
        CeFixId.AutoPlayOff => CeCheckId.AutoPlayOff,
        CeFixId.GuestAccountOff => CeCheckId.BuiltInAccountsOff,
        CeFixId.LockoutAtTen => CeCheckId.UnlockLockout,
        CeFixId.UacOn => CeCheckId.UacOn,
        _ => throw new ArgumentOutOfRangeException(nameof(fix))
    };

    /// <summary>
    /// True when a request names one to four fixes, each known and listed once, in catalog order: the only shape the helper accepts.
    /// </summary>
    public static bool IsCanonicalRequest(IReadOnlyList<CeFixId>? fixes)
    {
        if (fixes is null || fixes.Count == 0 || fixes.Count > All.Count) return false;
        for (int index = 0; index < fixes.Count; index++)
        {
            if (!Enum.IsDefined(fixes[index])) return false;
            if (index > 0 && fixes[index] <= fixes[index - 1]) return false;
        }
        return true;
    }

    /// <summary>
    /// The verdict for one fix: the helper's own outcome, then the fresh check (null when the settings couldn't be read again).
    /// A fix counts as working only when the fresh check no longer shows its finding; the helper's word alone is never enough.
    /// </summary>
    public static CeFixVerdict Verify(CeFixId fix, CeFixApplyOutcome applied, CeCheckResult? after)
    {
        if (applied == CeFixApplyOutcome.Failed) return CeFixVerdict.NotChanged;
        if (after is null || after.Id != CheckOf(fix) || after.Outcome == CeCheckOutcome.Unknown) return CeFixVerdict.NotConfirmed;
        bool stillFailing = fix == CeFixId.GuestAccountOff
            ? after.Reason is CeReason.GuestEnabled or CeReason.GuestAndBuiltInAdministratorEnabled
            : after.Outcome == CeCheckOutcome.Fail;
        if (stillFailing) return CeFixVerdict.StillFailing;
        return applied == CeFixApplyOutcome.AppliedRestartNeeded ? CeFixVerdict.FixedAfterRestart : CeFixVerdict.Fixed;
    }
}

/// <summary>
/// FR-CE-05 (ADR-037): the pure rules the elevated helper applies to what it reads before it writes. Each returns null when the
/// setting already meets the rule (nothing is written), or the value to write. Kept here so they are tested without Windows.
/// </summary>
public static class CeFixRules
{
    /// <summary>The lockout threshold a fix sets.</summary>
    public const int LockoutThreshold = 10;

    /// <summary>Ten minutes, in seconds: the lockout duration and reset window when either is 0.</summary>
    public const uint DefaultLockoutSeconds = 600;

    /// <summary>Windows' <c>TIMEQ_FOREVER</c>: the account stays locked until an administrator unlocks it.</summary>
    public const uint Forever = uint.MaxValue;

    /// <summary>The <c>NoDriveTypeAutoRun</c> value to write, or null when every drive type is already covered.</summary>
    public static int? AutoPlayPolicy(int? current) =>
        current is { } value && (value & 0xFF) == 0xFF ? null : (current ?? 0) | 0xFF;

    /// <summary>The Guest account's flags to write (adding <c>UF_ACCOUNTDISABLE</c>), or null when it is already disabled.</summary>
    public static int? GuestFlags(int currentFlags) =>
        (currentFlags & AccountDisabledFlag) != 0 ? null : currentFlags | AccountDisabledFlag;

    /// <summary><c>UF_ACCOUNTDISABLE</c>.</summary>
    public const int AccountDisabledFlag = 0x2;

    /// <summary>The lockout policy to write, or null when the threshold is already 1 to 10.</summary>
    public static CeLockoutPolicy? Lockout(CeLockoutPolicy current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (current.Threshold is >= 1 and <= LockoutThreshold) return null;
        uint duration = current.DurationSeconds == 0 ? DefaultLockoutSeconds : current.DurationSeconds;
        uint window = current.ObservationWindowSeconds == 0 ? DefaultLockoutSeconds : current.ObservationWindowSeconds;
        // Windows refuses a reset window longer than the lockout duration.
        if (duration != Forever && window > duration) window = duration;
        return new(duration, window, LockoutThreshold);
    }

    /// <summary>The UAC values to write (null for each one already set), or null when neither needs changing.</summary>
    public static CeUacChange? Uac(int? enableLua, int? consentPromptBehaviorAdmin)
    {
        int? lua = enableLua == 0 ? 1 : null;
        int? consent = consentPromptBehaviorAdmin == 0 ? 5 : null;
        return lua is null && consent is null ? null : new(lua, consent);
    }
}

/// <summary><c>USER_MODALS_INFO_3</c>: lockout duration and reset window in seconds, and the threshold (0 means never).</summary>
public sealed record CeLockoutPolicy(uint DurationSeconds, uint ObservationWindowSeconds, uint Threshold);

/// <summary>The UAC values a fix writes; null leaves that value as it is.</summary>
public sealed record CeUacChange(int? EnableLua, int? ConsentPromptBehaviorAdmin);

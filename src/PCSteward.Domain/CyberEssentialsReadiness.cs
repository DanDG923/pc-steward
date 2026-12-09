namespace PCSteward.Domain;

/// <summary>FR-CE-01 (ADR-036): the five Cyber Essentials technical controls, in the order the requirements list them.</summary>
public enum CeControl
{
    Firewalls,
    SecureConfiguration,
    SecurityUpdateManagement,
    UserAccessControl,
    MalwareProtection
}

/// <summary>
/// FR-CE-01: what one check found. <see cref="Review"/> means PC Steward can't decide it from this PC alone (for example
/// multi-factor authentication on online services) and the owner has to confirm it. <see cref="Unknown"/> means the setting
/// couldn't be read; it is never counted as a pass.
/// </summary>
public enum CeCheckOutcome
{
    Pass,
    Fail,
    Review,
    Unknown
}

/// <summary>FR-CE-01: every readiness check. The order here is the order shown.</summary>
public enum CeCheckId
{
    FirewallOn,
    FirewallBlocksInbound,
    AutoPlayOff,
    BuiltInAccountsOff,
    LocalAccountsNeeded,
    UnlockLockout,
    /// <summary>FR-CE-09: a PIN or password that unlocks the device must be at least 6 characters.</summary>
    UnlockCredentialLength,
    WindowsSupported,
    WindowsAutomaticUpdates,
    /// <summary>FR-CE-07: Windows' own updates are installed (from Windows Update's last search).</summary>
    WindowsUpdatesInstalled,
    AppUpdatesInstalled,
    UnsupportedSoftwareRemoved,
    DailyAccountNotAdministrator,
    UacOn,
    OnlineServicesMfa,
    MalwareProtectionOn,
    WebProtectionOn
}

/// <summary>FR-CE-01: why a check has its outcome. The Application layer turns each reason into plain words.</summary>
public enum CeReason
{
    NotRead,
    AllProfilesOn,
    ProfilesOff,
    ThirdPartyFirewall,
    AllProfilesBlockInbound,
    ProfilesAllowInbound,
    AutoPlayDisabled,
    AutoPlayEnabled,
    BuiltInAccountsDisabled,
    GuestEnabled,
    BuiltInAdministratorEnabled,
    GuestAndBuiltInAdministratorEnabled,
    OnlyThisAccount,
    OtherAccountsEnabled,
    LockoutWithinTen,
    LockoutNever,
    LockoutAboveTen,
    WindowsInSupport,
    WindowsSupportEndsSoon,
    WindowsOutOfSupport,
    WindowsVersionNotKnown,
    AutomaticUpdatesOn,
    AutomaticUpdatesDisabledByPolicy,
    UpdatesPaused,
    NoAppUpdatesWaiting,
    AppUpdatesWithinFourteenDays,
    AppUpdatesOverdue,
    AppUpdatesNotChecked,
    /// <summary>FR-CE-04a: updates within 14 days of first seen whose release date isn't known (subjects: the apps).</summary>
    AppUpdatesAgeUnknown,
    /// <summary>No updates waiting, but some apps have no update source (subjects: the apps). Confirm, never a pass.</summary>
    AppsWithoutUpdateSource,
    /// <summary>FR-CE-10: nothing waiting that PC Steward can see, but other accounts' apps couldn't be read (subjects: account names).</summary>
    OtherAccountsAppsNotRead,
    /// <summary>FR-CE-09: Windows enforces at least 6 for both the Windows Hello PIN and local passwords (subjects: PIN minimum, password minimum).</summary>
    UnlockLengthEnforced,
    /// <summary>FR-CE-09: Windows allows a shorter PIN or password (subjects: PIN minimum, password minimum, "policy" or "default" for the PIN).</summary>
    UnlockLengthNotEnforced,
    /// <summary>FR-CE-07: Windows updates published more than 14 days ago are waiting (subjects: their titles).</summary>
    WindowsUpdatesOverdue,
    /// <summary>FR-CE-07: updates are paused (subjects: the end date) or turned off by policy (no subjects), so nothing new is offered.</summary>
    WindowsUpdatesStopped,
    /// <summary>FR-CE-07: Windows Update hasn't searched successfully within 3 days (subjects: the last date, or none).</summary>
    WindowsUpdateSearchStale,
    /// <summary>FR-CE-07: a deferral or managed-server policy (subjects: "deferred:N" or "server").</summary>
    WindowsUpdatePolicyLimits,
    /// <summary>FR-CE-07: Windows updates waiting whose publish date isn't known (subjects: their titles).</summary>
    WindowsUpdatesAgeUnknown,
    /// <summary>FR-CE-07: Windows updates waiting, all within 14 days of publishing (subjects: how many, fewest days left).</summary>
    WindowsUpdatesWithinFourteenDays,
    /// <summary>FR-CE-07: nothing waiting, but the last quality update is over 45 days old or unknown (subjects: its date, or none).</summary>
    WindowsQualityUpdateOld,
    /// <summary>FR-CE-07: nothing waiting, a fresh search and a recent quality update (subjects: last search date, last quality update date).</summary>
    WindowsUpdatesCurrent,
    UnsupportedSoftwareFound,
    NoKnownUnsupportedSoftware,
    InstalledAppsNotScanned,
    DailyAccountStandard,
    DailyAccountAdministrator,
    UacEnabled,
    UacDisabled,
    UacElevatesWithoutPrompt,
    OnlineServicesNotVisible,
    ProtectionOnAndCurrent,
    ProtectionOutOfDate,
    NoActiveProtection,
    SmartScreenOffByPolicy,
    SmartScreenNotTurnedOff,
    /// <summary>
    /// FR-CE-04b: nothing waiting, but the update sources weren't checked within 3 days, so "nothing waiting" may be out of date
    /// (subjects: the oldest source's last successful check, or none when it isn't known).
    /// </summary>
    AppUpdateCheckStale
}

/// <summary>FR-CE-01: one check's result. <see cref="Subjects"/> names what it found (profiles, accounts, products, dates).</summary>
public sealed record CeCheckResult(CeCheckId Id, CeControl Control, CeCheckOutcome Outcome, CeReason Reason, IReadOnlyList<string> Subjects)
{
    public static CeControl ControlOf(CeCheckId id) => id switch
    {
        CeCheckId.FirewallOn or CeCheckId.FirewallBlocksInbound => CeControl.Firewalls,
        CeCheckId.AutoPlayOff or CeCheckId.BuiltInAccountsOff or CeCheckId.LocalAccountsNeeded or CeCheckId.UnlockLockout or CeCheckId.UnlockCredentialLength => CeControl.SecureConfiguration,
        CeCheckId.WindowsSupported or CeCheckId.WindowsAutomaticUpdates or CeCheckId.WindowsUpdatesInstalled or CeCheckId.AppUpdatesInstalled or CeCheckId.UnsupportedSoftwareRemoved => CeControl.SecurityUpdateManagement,
        CeCheckId.DailyAccountNotAdministrator or CeCheckId.UacOn or CeCheckId.OnlineServicesMfa => CeControl.UserAccessControl,
        CeCheckId.MalwareProtectionOn or CeCheckId.WebProtectionOn => CeControl.MalwareProtection,
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };
}

/// <summary>One Windows Firewall profile as the effective policy reports it. Null fields couldn't be read.</summary>
public sealed record CeFirewallProfile(string Name, bool? Enabled, bool? BlocksInboundByDefault);

/// <summary>Firewall facts: the three Windows Firewall profiles and any other firewall Windows Security Center reports as on.</summary>
public sealed record CeFirewallFacts(IReadOnlyList<CeFirewallProfile> Profiles, IReadOnlyList<string>? OtherActiveFirewalls);

/// <summary>
/// AutoPlay and AutoRun settings exactly as stored: the <c>NoDriveTypeAutoRun</c> policy for the machine and for this user, and this
/// user's <c>DisableAutoplay</c>. Null means the value isn't set (not that it couldn't be read: then the whole record is null).
/// </summary>
public sealed record CeAutoPlayFacts(int? MachineNoDriveTypeAutoRun, int? UserNoDriveTypeAutoRun, int? UserDisableAutoplay);

/// <summary>One local account. <see cref="RelativeId"/> is the last part of its SID (500 is the built-in Administrator, 501 Guest).</summary>
public sealed record CeLocalAccount(string Name, long RelativeId, bool Enabled, bool IsCurrentUser);

/// <summary>Windows as installed: build number, edition (the registry's <c>EditionID</c>) and the version name such as 25H2.</summary>
public sealed record CeWindowsFacts(int Build, string? EditionId, string? DisplayVersion);

/// <summary>Windows Update settings that can stop or delay security updates.</summary>
/// <summary>
/// FR-CE-09: the shortest Windows Hello PIN allowed by policy (null: no policy, so Windows' default of 4 applies) and the local
/// password policy's minimum length (0: none).
/// </summary>
public sealed record CeUnlockFacts(int? HelloPinMinimum, int? LocalPasswordMinimum)
{
    public const int WindowsDefaultPinMinimum = 4;
    public const int RequiredMinimum = 6;
}

public sealed record CeWindowsUpdateFacts(bool AutomaticUpdatesDisabledByPolicy, DateTimeOffset? PausedUntilUtc);

/// <summary>One anti-malware product Windows Security Center knows about.</summary>
public sealed record CeAntimalwareProduct(string Name, bool Enabled, bool UpToDate);

/// <summary>
/// User access facts: whether the signed-in account is a member of Administrators (even while UAC keeps it unelevated), and the
/// UAC settings <c>EnableLUA</c> and <c>ConsentPromptBehaviorAdmin</c> as stored (null when not set).
/// </summary>
public sealed record CeUserAccessFacts(bool CurrentUserIsAdministrator, int? EnableLua, int? ConsentPromptBehaviorAdmin);

/// <summary>SmartScreen policy values as stored (null when not set): Windows' <c>EnableSmartScreen</c> and Edge's <c>SmartScreenEnabled</c>.</summary>
public sealed record CeSmartScreenFacts(int? WindowsPolicy, int? EdgePolicy);

/// <summary>
/// FR-CE-01: everything the readiness check reads from this PC. Each group is null when it couldn't be read, and that group's
/// checks are then <see cref="CeCheckOutcome.Unknown"/>. Reading never changes anything.
/// </summary>
public sealed record CeDeviceFacts
{
    public CeFirewallFacts? Firewall { get; init; }
    public CeAutoPlayFacts? AutoPlay { get; init; }
    public IReadOnlyList<CeLocalAccount>? LocalAccounts { get; init; }
    /// <summary>Failed sign-ins before the account locks; 0 means it never locks.</summary>
    public int? LockoutThreshold { get; init; }
    /// <summary>ADR-037 review item 6: the whole lockout policy the lockout fix reads; null when it couldn't be read.</summary>
    public CeLockoutPolicy? Lockout { get; init; }
    /// <summary>ADR-037 review item 5: whether an organisation manages this PC; null when it couldn't be read.</summary>
    public CeManagementFacts? Management { get; init; }
    public CeWindowsFacts? Windows { get; init; }
    public CeWindowsUpdateFacts? WindowsUpdate { get; init; }
    /// <summary>FR-CE-09: the shortest PIN and local password Windows allows; null when they couldn't be read.</summary>
    public CeUnlockFacts? Unlock { get; init; }
    /// <summary>FR-CE-07: Windows Update's own view of the patch level; null when it couldn't be read.</summary>
    public CeWindowsPatchFacts? WindowsPatches { get; init; }
    /// <summary>FR-CE-04: app updates still waiting, with when each was first seen; null when update checks are off or haven't run.</summary>
    public IReadOnlyList<CeOutstandingUpdate>? OutstandingAppUpdates { get; init; }
    /// <summary>
    /// FR-CE-04b: when the update sources behind <see cref="OutstandingAppUpdates"/> last checked successfully: the oldest such
    /// check among the sources with a result. Null when it isn't known.
    /// </summary>
    public DateTimeOffset? AppUpdatesCheckedUtc { get; init; }
    /// <summary>FR-CE-04: installed apps from the latest scan; null before the first scan.</summary>
    public IReadOnlyList<CeInstalledApp>? InstalledApps { get; init; }
    /// <summary>FR-CE-10: other accounts and folders searched for portable programs; null when they weren't looked at.</summary>
    public CeAppCoverage? AppCoverage { get; init; }
    public CeUserAccessFacts? UserAccess { get; init; }
    public IReadOnlyList<CeAntimalwareProduct>? Antimalware { get; init; }
    public CeSmartScreenFacts? SmartScreen { get; init; }
}

/// <summary>
/// FR-CE-02: Windows 11 feature updates and the last day each gets security updates. Home and Pro get 24 months, Enterprise and
/// Education 36 (Microsoft's lifecycle policy). A build that isn't listed, or an LTSC or Server edition, is not guessed.
/// </summary>
public static class CeWindowsLifecycle
{
    /// <summary>How long before the end of support the check asks the owner to plan the next feature update.</summary>
    public static readonly TimeSpan EndingSoon = TimeSpan.FromDays(60);

    private static readonly Dictionary<int, Release> Releases = new()
    {
        [22000] = new("21H2", new(2023, 10, 10), new(2024, 10, 8)),
        [22621] = new("22H2", new(2024, 10, 8), new(2025, 10, 14)),
        [22631] = new("23H2", new(2025, 11, 11), new(2026, 11, 10)),
        [26100] = new("24H2", new(2026, 10, 13), new(2027, 10, 12)),
        [26200] = new("25H2", new(2027, 10, 12), new(2028, 10, 10))
    };

    private sealed record Release(string Version, DateOnly HomePro, DateOnly EnterpriseEducation);

    /// <summary>The last supported day for this build and edition, or null when it isn't known.</summary>
    public static DateOnly? EndOfSupport(int build, string? editionId)
    {
        if (!Releases.TryGetValue(build, out Release? release)) return null;
        return EditionFamily(editionId) switch
        {
            Family.HomePro => release.HomePro,
            Family.EnterpriseEducation => release.EnterpriseEducation,
            _ => null
        };
    }

    /// <summary>The feature update's name for a listed build, such as 25H2.</summary>
    public static string? VersionName(int build) => Releases.TryGetValue(build, out Release? release) ? release.Version : null;

    private enum Family { Unknown, HomePro, EnterpriseEducation }

    private static Family EditionFamily(string? editionId)
    {
        if (string.IsNullOrWhiteSpace(editionId)) return Family.Unknown;
        string edition = editionId.Trim();
        // LTSC ("EnterpriseS", "IoTEnterpriseS") and Server editions have their own lifecycles.
        if (edition.EndsWith('S') && edition.Contains("Enterprise", StringComparison.OrdinalIgnoreCase)) return Family.Unknown;
        if (edition.StartsWith("Server", StringComparison.OrdinalIgnoreCase)) return Family.Unknown;
        if (edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase) || edition.StartsWith("Professional", StringComparison.OrdinalIgnoreCase)) return Family.HomePro;
        if (edition.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) || edition.StartsWith("Education", StringComparison.OrdinalIgnoreCase)) return Family.EnterpriseEducation;
        return Family.Unknown;
    }
}

/// <summary>
/// FR-CE-01–03 (ADR-036): the Cyber Essentials readiness rules for one Windows PC. Deterministic and side-effect free: the same
/// facts and date always give the same results. A setting that couldn't be read is Unknown, never a pass. Checks PC Steward can't
/// see from this PC are Review. Nothing here changes a setting; fixing is a separate, owner-approved step.
/// </summary>
public static class CeReadinessRules
{
    /// <summary>Cyber Essentials allows no more than 10 failed attempts before lockout (or throttling to 10 guesses in 5 minutes).</summary>
    public const int MaximumLockoutThreshold = 10;

    private const long BuiltInAdministratorRid = 500, GuestRid = 501, DefaultAccountRid = 503, DefenderGuardRid = 504;

    public static IReadOnlyList<CeCheckResult> Evaluate(CeDeviceFacts facts, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return
        [
            FirewallOn(facts.Firewall),
            FirewallBlocksInbound(facts.Firewall),
            AutoPlayOff(facts.AutoPlay),
            BuiltInAccountsOff(facts.LocalAccounts),
            LocalAccountsNeeded(facts.LocalAccounts),
            UnlockLockout(facts.LockoutThreshold),
            UnlockCredentialLength(facts.Unlock),
            WindowsSupported(facts.Windows, nowUtc),
            WindowsAutomaticUpdates(facts.WindowsUpdate, nowUtc),
            WindowsUpdatesInstalled(facts.WindowsPatches, facts.WindowsUpdate, nowUtc),
            AppUpdatesInstalled(facts.OutstandingAppUpdates, facts.InstalledApps, nowUtc, facts.AppCoverage, facts.AppUpdatesCheckedUtc),
            UnsupportedSoftwareRemoved(facts.InstalledApps, nowUtc),
            DailyAccountNotAdministrator(facts.UserAccess),
            UacOn(facts.UserAccess),
            Result(CeCheckId.OnlineServicesMfa, CeCheckOutcome.Review, CeReason.OnlineServicesNotVisible),
            MalwareProtectionOn(facts.Antimalware),
            WebProtectionOn(facts.SmartScreen)
        ];
    }

    internal static CeCheckResult FirewallOn(CeFirewallFacts? firewall)
    {
        const CeCheckId id = CeCheckId.FirewallOn;
        if (firewall is null || firewall.Profiles.Count == 0) return Unknown(id);
        string[] off = [.. firewall.Profiles.Where(profile => profile.Enabled == false).Select(profile => profile.Name)];
        string[] unread = [.. firewall.Profiles.Where(profile => profile.Enabled is null).Select(profile => profile.Name)];
        if (off.Length == 0 && unread.Length == 0) return Result(id, CeCheckOutcome.Pass, CeReason.AllProfilesOn);
        if (firewall.OtherActiveFirewalls is { Count: > 0 } others) return Result(id, CeCheckOutcome.Pass, CeReason.ThirdPartyFirewall, others);
        if (off.Length != 0) return Result(id, CeCheckOutcome.Fail, CeReason.ProfilesOff, off);
        return Result(id, CeCheckOutcome.Unknown, CeReason.NotRead, unread);
    }

    internal static CeCheckResult FirewallBlocksInbound(CeFirewallFacts? firewall)
    {
        const CeCheckId id = CeCheckId.FirewallBlocksInbound;
        if (firewall is null || firewall.Profiles.Count == 0) return Unknown(id);
        if (firewall.OtherActiveFirewalls is { Count: > 0 } others && firewall.Profiles.Any(profile => profile.Enabled != true))
            return Result(id, CeCheckOutcome.Pass, CeReason.ThirdPartyFirewall, others);
        string[] allowing = [.. firewall.Profiles.Where(profile => profile.BlocksInboundByDefault == false).Select(profile => profile.Name)];
        if (allowing.Length != 0) return Result(id, CeCheckOutcome.Fail, CeReason.ProfilesAllowInbound, allowing);
        string[] unread = [.. firewall.Profiles.Where(profile => profile.BlocksInboundByDefault is null).Select(profile => profile.Name)];
        return unread.Length != 0 ? Result(id, CeCheckOutcome.Unknown, CeReason.NotRead, unread) : Result(id, CeCheckOutcome.Pass, CeReason.AllProfilesBlockInbound);
    }

    /// <summary>
    /// AutoRun counts as off when the <c>NoDriveTypeAutoRun</c> policy covers every drive type (0xFF) for the machine or this user, or
    /// when this user has turned AutoPlay off. Windows' default (AutoPlay on, asking what to do) is a fail: Cyber Essentials asks
    /// for auto-run to be disabled.
    /// </summary>
    internal static CeCheckResult AutoPlayOff(CeAutoPlayFacts? autoPlay)
    {
        const CeCheckId id = CeCheckId.AutoPlayOff;
        if (autoPlay is null) return Unknown(id);
        bool policy = autoPlay.MachineNoDriveTypeAutoRun is { } machine && (machine & 0xFF) == 0xFF
            || autoPlay.UserNoDriveTypeAutoRun is { } user && (user & 0xFF) == 0xFF;
        bool userOff = autoPlay.UserDisableAutoplay == 1;
        return policy || userOff ? Result(id, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled) : Result(id, CeCheckOutcome.Fail, CeReason.AutoPlayEnabled);
    }

    internal static CeCheckResult BuiltInAccountsOff(IReadOnlyList<CeLocalAccount>? accounts)
    {
        const CeCheckId id = CeCheckId.BuiltInAccountsOff;
        if (accounts is null) return Unknown(id);
        CeLocalAccount? guest = accounts.FirstOrDefault(account => account.RelativeId == GuestRid && account.Enabled);
        CeLocalAccount? administrator = accounts.FirstOrDefault(account => account.RelativeId == BuiltInAdministratorRid && account.Enabled);
        // The built-in Administrator is the one the owner signs in with on some PCs; turning it off then is not a quick fix, but it
        // is still a finding: it has a well-known name and Windows doesn't lock it out.
        return (guest, administrator) switch
        {
            (null, null) => Result(id, CeCheckOutcome.Pass, CeReason.BuiltInAccountsDisabled),
            ({ } g, null) => Result(id, CeCheckOutcome.Fail, CeReason.GuestEnabled, [g.Name]),
            (null, { } a) => Result(id, CeCheckOutcome.Fail, CeReason.BuiltInAdministratorEnabled, [a.Name]),
            ({ } g, { } a) => Result(id, CeCheckOutcome.Fail, CeReason.GuestAndBuiltInAdministratorEnabled, [g.Name, a.Name])
        };
    }

    /// <summary>Every other enabled local account is listed for the owner to confirm someone still needs it.</summary>
    internal static CeCheckResult LocalAccountsNeeded(IReadOnlyList<CeLocalAccount>? accounts)
    {
        const CeCheckId id = CeCheckId.LocalAccountsNeeded;
        if (accounts is null) return Unknown(id);
        string[] others = [.. accounts
            .Where(account => account.Enabled && !account.IsCurrentUser && account.RelativeId is not (BuiltInAdministratorRid or GuestRid or DefaultAccountRid or DefenderGuardRid))
            .Select(account => account.Name)
            .Order(StringComparer.CurrentCultureIgnoreCase)];
        return others.Length == 0 ? Result(id, CeCheckOutcome.Pass, CeReason.OnlyThisAccount) : Result(id, CeCheckOutcome.Review, CeReason.OtherAccountsEnabled, others);
    }

    internal static CeCheckResult UnlockLockout(int? threshold)
    {
        const CeCheckId id = CeCheckId.UnlockLockout;
        return threshold switch
        {
            null or < 0 => Unknown(id),
            0 => Result(id, CeCheckOutcome.Fail, CeReason.LockoutNever),
            <= MaximumLockoutThreshold => Result(id, CeCheckOutcome.Pass, CeReason.LockoutWithinTen, [Number(threshold.Value)]),
            _ => Result(id, CeCheckOutcome.Fail, CeReason.LockoutAboveTen, [Number(threshold.Value)])
        };
    }

    /// <summary>
    /// FR-CE-09 (second review item 6): Cyber Essentials needs a PIN or password that only unlocks a device to be at least 6
    /// characters. PC Steward can read the minimums Windows enforces, not the PIN or password in use, so it passes only when both
    /// minimums are at least 6; otherwise it is Review (Confirm). Not read is Unknown, never a pass.
    /// </summary>
    internal static CeCheckResult UnlockCredentialLength(CeUnlockFacts? unlock)
    {
        const CeCheckId id = CeCheckId.UnlockCredentialLength;
        if (unlock is null) return Unknown(id);
        int pin = unlock.HelloPinMinimum ?? CeUnlockFacts.WindowsDefaultPinMinimum;
        int password = Math.Max(unlock.LocalPasswordMinimum ?? 0, 0);
        return pin >= CeUnlockFacts.RequiredMinimum && password >= CeUnlockFacts.RequiredMinimum
            ? Result(id, CeCheckOutcome.Pass, CeReason.UnlockLengthEnforced, [Number(pin), Number(password)])
            : Result(id, CeCheckOutcome.Review, CeReason.UnlockLengthNotEnforced, [Number(pin), Number(password), unlock.HelloPinMinimum is null ? "default" : "policy"]);
    }

    internal static CeCheckResult WindowsSupported(CeWindowsFacts? windows, DateTimeOffset nowUtc)
    {
        const CeCheckId id = CeCheckId.WindowsSupported;
        if (windows is null) return Unknown(id);
        string name = CeWindowsLifecycle.VersionName(windows.Build) ?? windows.DisplayVersion ?? Number(windows.Build);
        if (CeWindowsLifecycle.EndOfSupport(windows.Build, windows.EditionId) is not { } end)
            return Result(id, CeCheckOutcome.Review, CeReason.WindowsVersionNotKnown, [name]);
        DateOnly today = DateOnly.FromDateTime(nowUtc.UtcDateTime);
        string endText = end.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (today > end) return Result(id, CeCheckOutcome.Fail, CeReason.WindowsOutOfSupport, [name, endText]);
        if (end.ToDateTime(TimeOnly.MinValue) - today.ToDateTime(TimeOnly.MinValue) <= CeWindowsLifecycle.EndingSoon)
            return Result(id, CeCheckOutcome.Review, CeReason.WindowsSupportEndsSoon, [name, endText]);
        return Result(id, CeCheckOutcome.Pass, CeReason.WindowsInSupport, [name, endText]);
    }

    internal static CeCheckResult WindowsAutomaticUpdates(CeWindowsUpdateFacts? update, DateTimeOffset nowUtc)
    {
        const CeCheckId id = CeCheckId.WindowsAutomaticUpdates;
        if (update is null) return Unknown(id);
        if (update.AutomaticUpdatesDisabledByPolicy) return Result(id, CeCheckOutcome.Fail, CeReason.AutomaticUpdatesDisabledByPolicy);
        if (update.PausedUntilUtc is { } until && until > nowUtc)
            return Result(id, CeCheckOutcome.Fail, CeReason.UpdatesPaused, [until.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)]);
        return Result(id, CeCheckOutcome.Pass, CeReason.AutomaticUpdatesOn);
    }

    /// <summary>
    /// FR-CE-07 (owner spec 2026-12-08): Windows' own updates. A waiting update (hidden ones included) published more than 14 days
    /// ago fails. Otherwise the check passes only when updates aren't paused or off, Windows Update searched within 3 days, no
    /// deferral or managed-server policy applies, nothing is waiting, and a quality update was installed within 45 days. Each other
    /// case is Review (Confirm), naming why.
    /// </summary>
    internal static CeCheckResult WindowsUpdatesInstalled(CeWindowsPatchFacts? patches, CeWindowsUpdateFacts? settings, DateTimeOffset nowUtc)
    {
        const CeCheckId id = CeCheckId.WindowsUpdatesInstalled;
        if (patches?.Pending is not { } pending) return Unknown(id);
        TimeSpan window = CePatchClock.Window;
        string[] overdue = [.. pending.Where(update => update.PublishedUtc is { } published && nowUtc - published > window)
            .OrderBy(update => update.PublishedUtc).ThenBy(update => update.Title, StringComparer.Ordinal).Select(update => update.Title)];
        if (overdue.Length != 0) return Result(id, CeCheckOutcome.Fail, CeReason.WindowsUpdatesOverdue, overdue);
        if (settings?.AutomaticUpdatesDisabledByPolicy == true) return Result(id, CeCheckOutcome.Review, CeReason.WindowsUpdatesStopped);
        if (settings?.PausedUntilUtc is { } until && until > nowUtc) return Result(id, CeCheckOutcome.Review, CeReason.WindowsUpdatesStopped, [Day(until)]);
        if (patches.LastSearchSuccessUtc is not { } searched || nowUtc - searched > CeWindowsPatchRules.SearchFreshFor)
            return Result(id, CeCheckOutcome.Review, CeReason.WindowsUpdateSearchStale, patches.LastSearchSuccessUtc is { } last ? [Day(last)] : []);
        if (patches.Policies.Count != 0)
            return Result(id, CeCheckOutcome.Review, CeReason.WindowsUpdatePolicyLimits, [.. patches.Policies.Select(policy => policy.Kind == CeWindowsUpdatePolicyKind.ManagedUpdateServer
                ? "server" : "deferred:" + Number(policy.Days ?? 0))]);
        string[] unknown = [.. pending.Where(update => update.PublishedUtc is null).Select(update => update.Title).Order(StringComparer.Ordinal)];
        if (unknown.Length != 0) return Result(id, CeCheckOutcome.Review, CeReason.WindowsUpdatesAgeUnknown, unknown);
        if (pending.Count != 0)
        {
            int fewest = pending.Min(update => (int)Math.Floor((update.PublishedUtc!.Value + window - nowUtc).TotalDays));
            return Result(id, CeCheckOutcome.Review, CeReason.WindowsUpdatesWithinFourteenDays, [Number(pending.Count), Number(Math.Max(fewest, 0))]);
        }
        if (patches.LastQualityUpdateUtc is not { } quality || nowUtc - quality > CeWindowsPatchRules.QualityUpdateFreshFor)
            return Result(id, CeCheckOutcome.Review, CeReason.WindowsQualityUpdateOld, patches.LastQualityUpdateUtc is { } installed ? [Day(installed)] : []);
        return Result(id, CeCheckOutcome.Pass, CeReason.WindowsUpdatesCurrent, [Day(searched), Day(quality)]);
    }

    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// FR-CE-04: any update waiting longer than 14 days since its release (or since PC Steward first saw it) fails (subjects: the apps, oldest first).
    /// Updates with no release date are Review, "age unknown" (subjects: the apps), never "within 14 days" (FR-CE-04a). Updates
    /// still inside the window are Review (subjects: how many, and the fewest days left). FR-CE-04b: "nothing waiting" passes only
    /// when the update sources checked within 3 days, like Windows Update's own search (FR-CE-07); an older or unknown check is
    /// Review, because an update released since then wouldn't be seen.
    /// </summary>
    internal static CeCheckResult AppUpdatesInstalled(IReadOnlyList<CeOutstandingUpdate>? waiting, IReadOnlyList<CeInstalledApp>? apps, DateTimeOffset nowUtc, CeAppCoverage? coverage = null,
        DateTimeOffset? checkedUtc = null)
    {
        const CeCheckId id = CeCheckId.AppUpdatesInstalled;
        if (waiting is null) return Result(id, CeCheckOutcome.Unknown, CeReason.AppUpdatesNotChecked);
        if (waiting.Count == 0)
        {
            if (checkedUtc is not { } checkedAt || nowUtc - checkedAt > CePatchClock.CheckFreshFor)
                return Result(id, CeCheckOutcome.Review, CeReason.AppUpdateCheckStale, checkedUtc is { } last ? [Day(last)] : []);
            // Second review item 4: an app no update source knows could have an update waiting, so it is Confirm, never a pass.
            string[] untracked = AppsWithoutUpdateSource(apps);
            if (untracked.Length != 0) return Result(id, CeCheckOutcome.Review, CeReason.AppsWithoutUpdateSource, untracked);
            // FR-CE-10: an account whose apps weren't read could hold an out-of-date app, so it is Confirm, never a pass.
            string[] unread = coverage?.UnreadAccounts ?? [];
            return unread.Length == 0
                ? Result(id, CeCheckOutcome.Pass, CeReason.NoAppUpdatesWaiting)
                : Result(id, CeCheckOutcome.Review, CeReason.OtherAccountsAppsNotRead, unread);
        }
        string[] overdue = [.. waiting.Where(update => CePatchClock.State(update, nowUtc) == CePatchState.Overdue).OrderBy(update => update.ClockStartUtc).Select(update => update.Name)];
        if (overdue.Length != 0) return Result(id, CeCheckOutcome.Fail, CeReason.AppUpdatesOverdue, overdue);
        string[] unknown = [.. waiting.Where(update => CePatchClock.State(update, nowUtc) == CePatchState.AgeUnknown).OrderBy(update => update.FirstSeenUtc).ThenBy(update => update.Name, StringComparer.Ordinal).Select(update => update.Name)];
        if (unknown.Length != 0) return Result(id, CeCheckOutcome.Review, CeReason.AppUpdatesAgeUnknown, unknown);
        int fewest = waiting.Min(update => CePatchClock.DaysLeft(update, nowUtc));
        return Result(id, CeCheckOutcome.Review, CeReason.AppUpdatesWithinFourteenDays, [Number(waiting.Count), Number(Math.Max(fewest, 0))]);
    }

    /// <summary>Installed apps no update source identifies, by name, each name once.</summary>
    public static string[] AppsWithoutUpdateSource(IReadOnlyList<CeInstalledApp>? apps) =>
        apps is null ? [] : [.. apps.Where(app => app.NoUpdateSource).Select(app => app.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>FR-CE-04: installed software on the end-of-support list fails; finding none is Review, because the list can't be complete.</summary>
    internal static CeCheckResult UnsupportedSoftwareRemoved(IReadOnlyList<CeInstalledApp>? apps, DateTimeOffset nowUtc)
    {
        const CeCheckId id = CeCheckId.UnsupportedSoftwareRemoved;
        if (apps is null) return Result(id, CeCheckOutcome.Unknown, CeReason.InstalledAppsNotScanned);
        IReadOnlyList<CeUnsupportedApp> found = CeEndOfLifeCatalog.Unsupported(apps, DateOnly.FromDateTime(nowUtc.UtcDateTime));
        return found.Count == 0
            ? Result(id, CeCheckOutcome.Review, CeReason.NoKnownUnsupportedSoftware, [Number(CeEndOfLifeCatalog.Entries.Count)])
            : Result(id, CeCheckOutcome.Fail, CeReason.UnsupportedSoftwareFound, [.. found.Select(match => match.App.Name)]);
    }

    internal static CeCheckResult DailyAccountNotAdministrator(CeUserAccessFacts? access)
    {
        const CeCheckId id = CeCheckId.DailyAccountNotAdministrator;
        if (access is null) return Unknown(id);
        return access.CurrentUserIsAdministrator ? Result(id, CeCheckOutcome.Fail, CeReason.DailyAccountAdministrator) : Result(id, CeCheckOutcome.Pass, CeReason.DailyAccountStandard);
    }

    /// <summary>UAC is on unless <c>EnableLUA</c> is 0; it fails too when administrators are elevated without any prompt.</summary>
    internal static CeCheckResult UacOn(CeUserAccessFacts? access)
    {
        const CeCheckId id = CeCheckId.UacOn;
        if (access is null) return Unknown(id);
        if (access.EnableLua == 0) return Result(id, CeCheckOutcome.Fail, CeReason.UacDisabled);
        if (access.ConsentPromptBehaviorAdmin == 0) return Result(id, CeCheckOutcome.Fail, CeReason.UacElevatesWithoutPrompt);
        return Result(id, CeCheckOutcome.Pass, CeReason.UacEnabled);
    }

    internal static CeCheckResult MalwareProtectionOn(IReadOnlyList<CeAntimalwareProduct>? products)
    {
        const CeCheckId id = CeCheckId.MalwareProtectionOn;
        if (products is null) return Unknown(id);
        CeAntimalwareProduct[] enabled = [.. products.Where(product => product.Enabled)];
        CeAntimalwareProduct[] current = [.. enabled.Where(product => product.UpToDate)];
        if (current.Length != 0) return Result(id, CeCheckOutcome.Pass, CeReason.ProtectionOnAndCurrent, [.. current.Select(product => product.Name)]);
        if (enabled.Length != 0) return Result(id, CeCheckOutcome.Fail, CeReason.ProtectionOutOfDate, [.. enabled.Select(product => product.Name)]);
        return Result(id, CeCheckOutcome.Fail, CeReason.NoActiveProtection);
    }

    /// <summary>A policy that turns SmartScreen off is a fail; otherwise the owner confirms it is on, which PC Steward can't read reliably.</summary>
    internal static CeCheckResult WebProtectionOn(CeSmartScreenFacts? smartScreen)
    {
        const CeCheckId id = CeCheckId.WebProtectionOn;
        if (smartScreen is null) return Unknown(id);
        if (smartScreen.WindowsPolicy == 0 || smartScreen.EdgePolicy == 0) return Result(id, CeCheckOutcome.Fail, CeReason.SmartScreenOffByPolicy);
        return Result(id, CeCheckOutcome.Review, CeReason.SmartScreenNotTurnedOff);
    }

    private static CeCheckResult Unknown(CeCheckId id) => Result(id, CeCheckOutcome.Unknown, CeReason.NotRead);

    private static CeCheckResult Result(CeCheckId id, CeCheckOutcome outcome, CeReason reason, IReadOnlyList<string>? subjects = null) =>
        new(id, CeCheckResult.ControlOf(id), outcome, reason, subjects ?? []);

    private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

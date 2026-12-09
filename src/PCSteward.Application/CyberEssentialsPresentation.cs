using System.Globalization;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>
/// FR-CE-01 (ADR-036): reads this PC's security settings for the Cyber Essentials readiness check. Reading never changes a
/// setting, never asks for administrator permission and never uses the network. A group that can't be read is left null.
/// </summary>
public interface ICeDeviceFactsSource
{
    Task<CeDeviceFacts> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// FR-CE-04: the app updates still waiting, with when each was first seen, from PC Steward's saved update checks. Read only; the
/// first-seen dates are recorded when a check's results are saved.
/// </summary>
public interface ICeUpdateClockReader
{
    Task<IReadOnlyList<CeOutstandingUpdate>> GetCeOutstandingUpdatesAsync(CancellationToken cancellationToken);
}

/// <summary>One waiting update on the 14-day clock, as shown. <see cref="Since"/> says when the clock started: its release date or when it was first seen.</summary>
public sealed record CePatchClockRow(string Name, string Versions, string Due, string Since, CePatchState State, StatusTone Tone, string? OwnerHold = null);

/// <summary>One check as shown: its title, what was found, how to fix it, and the page in PC Steward that helps, if any.</summary>
public sealed record CeCheckRow(CeCheckId Id, CeCheckOutcome Outcome, string Title, string Finding, string? HowToFix, string OutcomeLabel, string Glyph, StatusTone Tone, ShellPage? OpenPage, CeFixId? OneClickFix = null);

/// <summary>One of the five controls with its checks.</summary>
public sealed record CeControlSection(CeControl Control, string Title, string Description, IReadOnlyList<CeCheckRow> Checks);

/// <summary>Everything the Cyber Essentials page shows after a check.</summary>
public sealed record CeReadinessPresentation(string Headline, string Summary, string Glyph, StatusTone Tone, int Passed, int Failed, int ToReview, int NotRead, IReadOnlyList<CeControlSection> Sections);

/// <summary>
/// FR-CE-01–03 (ADR-036): the Cyber Essentials page's words. It turns the readiness rules' results into plain sentences, grouped by
/// the five controls, with the failures first in each group. The page is a self-check: it says so, and it never claims the PC is
/// certified.
/// </summary>
public static class CeReadinessPresenter
{
    public const string Title = "Cyber Essentials";
    public const string PageDescription = "Checks this PC against the five Cyber Essentials controls. Checking only reads settings: nothing is changed and nothing leaves this PC. A Fix button changes only the settings you confirm.";
    public const string CheckLabel = "Check this PC";
    public const string CheckAgainLabel = "Check again";
    public const string CheckHelp = "(reads settings; changes nothing)";
    public const string CheckingText = "Checking this PC's settings…";
    /// <summary>
    /// Second review item 3: always shown on the page and in every report, and never dismissible, while no independent
    /// vulnerability scan has been compared with PC Steward's results.
    /// </summary>
    public const string CoverageDisclaimerTitle = "Not checked against a vulnerability scan";
    public const string CoverageDisclaimer = "Software update results come from WinGet and Chocolatey only and have not been checked against an independent vulnerability scan. An assessor's scan may find issues not shown here.";

    public const string Disclaimer = "This is a self-check to help you prepare. Only an assessment by a certification body can certify you, and Cyber Essentials covers every device and online service your organisation uses, not just this PC.";
    public const string RequirementsVersion = "Checks follow the Cyber Essentials Requirements for IT Infrastructure v3.3 (the Danzell question set, from April 2026).";

    public static CeReadinessPresentation Build(IReadOnlyList<CeCheckResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        int failed = results.Count(result => result.Outcome == CeCheckOutcome.Fail);
        int review = results.Count(result => result.Outcome == CeCheckOutcome.Review);
        int unknown = results.Count(result => result.Outcome == CeCheckOutcome.Unknown);
        int passed = results.Count(result => result.Outcome == CeCheckOutcome.Pass);

        (string headline, string glyph, StatusTone tone) = (failed, unknown, review) switch
        {
            ( > 0, _, _) => (Count(failed, "check needs fixing", "checks need fixing"), "", StatusTone.Critical),
            (0, > 0, _) => (Count(unknown, "setting couldn't be read", "settings couldn't be read"), "", StatusTone.Attention),
            (0, 0, > 0) => ("Nothing to fix. " + Count(review, "item needs you to confirm it", "items need you to confirm them"), "", StatusTone.Information),
            _ => ("Every check passed", "", StatusTone.Success)
        };
        string summary = string.Join(" · ", new[]
        {
            Plural(passed, "passed", "passed"),
            failed > 0 ? Plural(failed, "to fix", "to fix") : null,
            review > 0 ? Plural(review, "to confirm", "to confirm") : null,
            unknown > 0 ? Plural(unknown, "not read", "not read") : null
        }.Where(part => part is not null));

        CeControlSection[] sections = [.. Enum.GetValues<CeControl>().Select(control => new CeControlSection(control, ControlTitle(control), ControlDescription(control),
            [.. results.Where(result => result.Control == control).OrderBy(result => Rank(result.Outcome)).ThenBy(result => result.Id).Select(Row)]))];
        return new(headline, summary, glyph, tone, passed, failed, review, unknown, sections);
    }

    public static string ControlTitle(CeControl control) => control switch
    {
        CeControl.Firewalls => "Firewalls",
        CeControl.SecureConfiguration => "Secure configuration",
        CeControl.SecurityUpdateManagement => "Security update management",
        CeControl.UserAccessControl => "User access control",
        CeControl.MalwareProtection => "Malware protection",
        _ => throw new ArgumentOutOfRangeException(nameof(control))
    };

    public static string ControlDescription(CeControl control) => control switch
    {
        CeControl.Firewalls => "A firewall must be on and block connections in from the internet unless you've allowed them.",
        CeControl.SecureConfiguration => "Remove what isn't needed, turn off auto-run, and make sure the PC can't be guessed into.",
        CeControl.SecurityUpdateManagement => "Software must still get security updates, and high-risk and critical updates must be installed within 14 days of release.",
        CeControl.UserAccessControl => "Use a standard account day to day, keep administrator rights for admin work, and use multi-factor authentication online.",
        CeControl.MalwareProtection => "Anti-malware must be on, kept up to date, check files when they're opened, and block known-bad websites.",
        _ => throw new ArgumentOutOfRangeException(nameof(control))
    };

    public static string CheckTitle(CeCheckId id) => id switch
    {
        CeCheckId.FirewallOn => "Firewall is on",
        CeCheckId.FirewallBlocksInbound => "Incoming connections are blocked by default",
        CeCheckId.AutoPlayOff => "AutoPlay is off",
        CeCheckId.BuiltInAccountsOff => "Guest and built-in Administrator accounts are off",
        CeCheckId.LocalAccountsNeeded => "Every account on this PC is still needed",
        CeCheckId.UnlockLockout => "Sign-in locks after 10 wrong attempts or fewer",
        CeCheckId.UnlockCredentialLength => "Unlock PINs and passwords are at least 6 characters",
        CeCheckId.WindowsSupported => "Windows still gets security updates",
        CeCheckId.WindowsAutomaticUpdates => "Windows updates install automatically",
        CeCheckId.WindowsUpdatesInstalled => "Windows updates are installed",
        CeCheckId.AppUpdatesInstalled => "App updates are installed",
        CeCheckId.UnsupportedSoftwareRemoved => "No software its maker has stopped supporting",
        CeCheckId.DailyAccountNotAdministrator => "Your everyday account isn't an administrator",
        CeCheckId.UacOn => "User Account Control is on",
        CeCheckId.OnlineServicesMfa => "Online services use multi-factor authentication",
        CeCheckId.MalwareProtectionOn => "Anti-malware is on and up to date",
        CeCheckId.WebProtectionOn => "Known-bad websites are blocked",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    public static CeCheckRow Row(CeCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        (string label, string glyph, StatusTone tone) = result.Outcome switch
        {
            CeCheckOutcome.Pass => ("Passed", "", StatusTone.Success),
            CeCheckOutcome.Fail => ("Fix needed", "", StatusTone.Critical),
            CeCheckOutcome.Review => ("Confirm", "", StatusTone.Information),
            _ => ("Not read", "", StatusTone.Attention)
        };
        string? fix = result.Outcome is CeCheckOutcome.Pass ? null : HowToFix(result);
        ShellPage? open = result.Outcome is CeCheckOutcome.Pass ? null : result.Id switch
        {
            CeCheckId.AppUpdatesInstalled => ShellPage.Updates,
            CeCheckId.UnsupportedSoftwareRemoved when result.Reason == CeReason.InstalledAppsNotScanned => ShellPage.Home,
            CeCheckId.UnsupportedSoftwareRemoved => ShellPage.InstalledApps,
            _ => null
        };
        return new(result.Id, result.Outcome, CheckTitle(result.Id), Finding(result), fix, label, glyph, tone, open, CeFixCatalog.For(result));
    }

    /// <summary>What was found, in one or two plain sentences.</summary>
    public static string Finding(CeCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        IReadOnlyList<string> s = result.Subjects;
        string First() => s.Count > 0 ? s[0] : "";
        string Second() => s.Count > 1 ? s[1] : "";
        return result.Reason switch
        {
            CeReason.NotRead when s.Count > 0 => $"PC Steward couldn't read this for: {List(s)}.",
            CeReason.NotRead => "PC Steward couldn't read this setting just now.",
            CeReason.AllProfilesOn => "Windows Firewall is on for domain, private and public networks.",
            CeReason.ProfilesOff => $"Windows Firewall is off for {List(s)} networks.",
            CeReason.ThirdPartyFirewall => $"Windows reports another firewall is on: {List(s)}.",
            CeReason.AllProfilesBlockInbound => "Connections in that you haven't allowed are blocked on every network type.",
            CeReason.ProfilesAllowInbound => $"Windows Firewall lets connections in by default on {List(s)} networks.",
            CeReason.AutoPlayDisabled => "AutoPlay is turned off, so nothing runs by itself when a drive or disc is inserted.",
            CeReason.AutoPlayEnabled => "AutoPlay is on. Cyber Essentials asks for auto-run to be turned off.",
            CeReason.BuiltInAccountsDisabled => "The Guest and built-in Administrator accounts are turned off.",
            CeReason.GuestEnabled => $"The Guest account ({First()}) is turned on.",
            CeReason.BuiltInAdministratorEnabled => $"The built-in Administrator account ({First()}) is turned on. Its name is well known and Windows doesn't lock it after wrong passwords.",
            CeReason.GuestAndBuiltInAdministratorEnabled => $"The Guest ({First()}) and built-in Administrator ({Second()}) accounts are turned on.",
            CeReason.OnlyThisAccount => "Your account is the only one turned on.",
            CeReason.OtherAccountsEnabled => $"Other accounts are turned on: {List(s)}. Check each one is still used.",
            CeReason.UnlockLengthEnforced => $"Windows requires a Windows Hello PIN of at least {First()} characters and a local password of at least {Second()}.",
            CeReason.UnlockLengthNotEnforced => $"Windows allows a Windows Hello PIN as short as {First()} {(s.Count > 2 && s[2] == "default" ? "(its default)" : "(set by policy)")} and a local password as short as {(Second() == "0" ? "no characters at all" : Second())}. Cyber Essentials needs at least 6 for a PIN or password that unlocks a device. Confirm yours are at least 6.",
            CeReason.LockoutWithinTen => $"An account locks after {First()} wrong sign-in attempts.",
            CeReason.LockoutNever => "Accounts never lock, however many wrong passwords are tried.",
            CeReason.LockoutAboveTen => $"An account locks only after {First()} wrong attempts. Cyber Essentials allows 10 at most.",
            CeReason.WindowsInSupport => $"Windows 11 {First()} gets security updates until {DateText(Second())}.",
            CeReason.WindowsSupportEndsSoon => $"Windows 11 {First()} stops getting security updates on {DateText(Second())}.",
            CeReason.WindowsOutOfSupport => $"Windows 11 {First()} stopped getting security updates on {DateText(Second())}.",
            CeReason.WindowsVersionNotKnown => $"PC Steward doesn't know when this version of Windows ({First()}) stops getting security updates.",
            CeReason.AutomaticUpdatesOn => "Automatic updates aren't turned off or paused.",
            CeReason.AutomaticUpdatesDisabledByPolicy => "A policy on this PC turns automatic Windows updates off.",
            CeReason.UpdatesPaused => $"Windows updates are paused until {DateText(First())}.",
            CeReason.WindowsUpdatesOverdue => $"Windows updates published more than 14 days ago aren't installed: {List(s)}.",
            CeReason.WindowsUpdatesStopped when s.Count == 0 => "A policy turns Windows updates off, so Windows Update may not offer new ones. Confirm this PC is up to date.",
            CeReason.WindowsUpdatesStopped => $"Windows updates are paused until {DateText(First())}, so new ones aren't offered. Confirm this PC is up to date.",
            CeReason.WindowsUpdateSearchStale when s.Count == 0 => "Confirm: Windows Update has not checked recently. PC Steward couldn't find when it last checked for updates.",
            CeReason.WindowsUpdateSearchStale => $"Confirm: Windows Update has not checked recently. It last checked for updates on {DateText(First())}.",
            CeReason.WindowsUpdatePolicyLimits => $"Nothing published more than 14 days ago is waiting, but {List([.. s.Select(PolicyText)])}, so nothing waiting may only mean nothing offered yet. Confirm this PC is up to date.",
            CeReason.WindowsUpdatesAgeUnknown => $"Windows updates are waiting and Windows Update doesn't say when they were published: {List(s)}. Confirm: age unknown.",
            CeReason.WindowsUpdatesWithinFourteenDays => $"{Count(Int(First()), "Windows update is", "Windows updates are")} waiting, all within 14 days of being published. The next is due {DaysText(Int(Second()))}.",
            CeReason.WindowsQualityUpdateOld when s.Count == 0 => "No Windows updates are waiting, but PC Steward couldn't find when the last monthly Windows update was installed. Confirm this PC is up to date.",
            CeReason.WindowsQualityUpdateOld => $"No Windows updates are waiting, but the last monthly Windows update was installed on {DateText(First())}, more than 45 days ago. Confirm Windows Update is being offered updates.",
            CeReason.WindowsUpdatesCurrent => $"No Windows updates are waiting. Windows Update last checked on {DateText(First())}, and the last monthly update was installed on {DateText(Second())}.",
            CeReason.NoAppUpdatesWaiting => "PC Steward's latest check found no app updates waiting.",
            CeReason.AppUpdatesWithinFourteenDays => $"{Count(Int(First()), "app update is", "app updates are")} waiting, all within 14 days. The next is due {DaysText(Int(Second()))}.",
            CeReason.AppUpdatesOverdue => $"Waiting more than 14 days since release (or since PC Steward first saw it, where the release date isn't known): {List(s)}.",
            CeReason.AppUpdatesAgeUnknown => $"Waiting, and the update source gives no release date, so PC Steward can't tell whether 14 days have passed: {List(s)}. Confirm: age unknown.",
            CeReason.AppsWithoutUpdateSource => $"No app updates waiting that PC Steward can see, but it can't tell whether {Count(s.Count, "app is", "apps are")} up to date, because no update source knows them or their source couldn't be checked: {List(s)}.",
            CeReason.OtherAccountsAppsNotRead => $"No app updates waiting that PC Steward can see, but it couldn't read the apps installed only for {Count(s.Count, "other account", "other accounts")} on this PC: {List(s)}. Windows lets only that account, or an administrator, read them.",
            CeReason.AppUpdateCheckStale when s.Count == 0 => "No app updates were waiting at PC Steward's last check, but it can't tell when that check was, so an update released since may be missing.",
            CeReason.AppUpdateCheckStale => $"No app updates were waiting when PC Steward last checked, on {DateText(First())}. That's more than 3 days ago, so an update released since may be missing.",
            CeReason.AppUpdatesNotChecked => "PC Steward hasn't checked for app updates yet, no update source could be reached, or update checks are off.",
            CeReason.UnsupportedSoftwareFound => $"These no longer get security updates from their makers: {List(s)}.",
            CeReason.NoKnownUnsupportedSoftware => $"None of the {First()} products on PC Steward's end-of-support list is installed.",
            CeReason.InstalledAppsNotScanned => "PC Steward hasn't scanned this PC's apps yet.",
            CeReason.DailyAccountStandard => "You're signed in with a standard account.",
            CeReason.DailyAccountAdministrator => "The account you're signed in with is an administrator.",
            CeReason.UacEnabled => "User Account Control is on and asks before changes that need an administrator.",
            CeReason.UacDisabled => "User Account Control is turned off.",
            CeReason.UacElevatesWithoutPrompt => "User Account Control gives administrators full rights without asking.",
            CeReason.OnlineServicesNotVisible => "PC Steward can't see your online accounts, such as email, Microsoft 365, cloud storage or banking.",
            CeReason.ProtectionOnAndCurrent => $"{List(s)} is on and up to date.",
            CeReason.ProtectionOutOfDate => $"{List(s)} is on but out of date.",
            CeReason.NoActiveProtection => "Windows doesn't report any anti-malware that is turned on.",
            CeReason.SmartScreenOffByPolicy => "A policy on this PC turns Microsoft Defender SmartScreen off.",
            CeReason.SmartScreenNotTurnedOff => "No policy turns SmartScreen off, but PC Steward can't confirm it's on in every browser you use.",
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
    }

    /// <summary>What to do about it. PC Steward changes none of these yet; the steps say where in Windows to do it.</summary>
    public static string HowToFix(CeCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Id switch
        {
            _ when result.Reason == CeReason.NotRead => "Check again. If it still can't be read, check this setting yourself in Windows Security or Settings.",
            CeCheckId.FirewallOn => "Open Windows Security > Firewall & network protection and turn the firewall on for each network type.",
            CeCheckId.FirewallBlocksInbound => "Open Windows Defender Firewall with Advanced Security, choose Windows Defender Firewall Properties, and set Inbound connections to Block for each profile.",
            CeCheckId.AutoPlayOff => "Open Settings > Bluetooth & devices > AutoPlay and turn off \"Use AutoPlay for all media and devices\".",
            CeCheckId.BuiltInAccountsOff => "Turn these accounts off unless you use them. If you sign in with the built-in Administrator, create a new account to use instead first.",
            CeCheckId.LocalAccountsNeeded => "Remove or turn off any account nobody uses, in Settings > Accounts > Other users. If they're all needed, you've confirmed this.",
            CeCheckId.UnlockCredentialLength => "Make your PIN at least 6 characters in Settings > Accounts > Sign-in options > PIN (Windows Hello) > Change PIN. To make Windows enforce it, set Minimum PIN length to 6 (Group Policy: Computer Configuration > Administrative Templates > System > PIN Complexity) and Minimum password length to at least 6 (Local Security Policy > Account Policies > Password Policy). A password that also signs in to services needs 8 or 12 characters.",
            CeCheckId.UnlockLockout => "Set the account lockout threshold to 10 or fewer (Local Security Policy > Account Lockout Policy). Windows Hello PINs are also throttled by the PC's security chip.",
            CeCheckId.WindowsSupported when result.Reason == CeReason.WindowsVersionNotKnown => "Check Microsoft's Windows lifecycle page for this version, or update to the latest Windows 11 version in Settings > Windows Update.",
            CeCheckId.WindowsSupported => "Install the latest Windows 11 version from Settings > Windows Update before support ends.",
            CeCheckId.WindowsUpdatesInstalled when result.Reason == CeReason.WindowsUpdatePolicyLimits => "Ask whoever manages this PC's updates which updates are approved, or check in Settings > Windows Update that nothing is waiting. If the PC is yours alone, remove the deferral.",
            CeCheckId.WindowsUpdatesInstalled => "Open Settings > Windows Update, choose Check for updates, and install everything it offers, including updates you hid. Then check again.",
            CeCheckId.WindowsAutomaticUpdates => "Open Settings > Windows Update and resume updates. If a policy turns them off, ask whoever manages this PC.",
            CeCheckId.AppUpdatesInstalled when result.Reason == CeReason.AppUpdateCheckStale => "Check for updates on the Updates page, then check again here. Turning on scheduled checks keeps this up to date.",
            CeCheckId.AppUpdatesInstalled when result.Reason == CeReason.AppUpdatesNotChecked => "Turn on update checks and check for updates on the Updates page.",
            CeCheckId.AppUpdatesInstalled when result.Reason == CeReason.AppsWithoutUpdateSource => "For each app, check it's on its maker's latest version (most have a \"Check for updates\" option), or uninstall it if you don't use it. Delete a portable program you don't use. Then you've confirmed this.",
            CeCheckId.AppUpdatesInstalled when result.Reason == CeReason.OtherAccountsAppsNotRead => "Sign in as each account and run this check there, or remove any account nobody uses in Settings > Accounts > Other users. Then you've confirmed this.",
            CeCheckId.AppUpdatesInstalled when result.Reason == CeReason.AppUpdatesAgeUnknown => "Install them from the Updates page. If you can't yet, check each app's release notes for when the update came out: Cyber Essentials allows 14 days from release.",
            CeCheckId.AppUpdatesInstalled => "Install them from the Updates page. Cyber Essentials allows 14 days from release, and counts an update with no stated severity as critical. Where the update source gives no release date, PC Steward counts from when it first saw the update, so the real deadline may be sooner.",
            CeCheckId.UnsupportedSoftwareRemoved when result.Reason == CeReason.InstalledAppsNotScanned => "Scan this PC from Home, then check again.",
            CeCheckId.UnsupportedSoftwareRemoved when result.Reason == CeReason.UnsupportedSoftwareFound => "Uninstall each one in Settings > Apps > Installed apps (delete the file for a portable program), or move to a version its maker still supports. Before removing a runtime (.NET or Visual C++), check no app you use still needs it.",
            CeCheckId.UnsupportedSoftwareRemoved => "Look through Installed apps for anything else its maker no longer updates, and remove it.",
            CeCheckId.DailyAccountNotAdministrator => "Create a separate administrator account for admin tasks, then change your everyday account to a standard user in Settings > Accounts > Other users. Don't read email or browse the web as an administrator.",
            CeCheckId.UacOn => "Turn User Account Control back on: search for \"Change User Account Control settings\" and choose one of the top three levels. Then restart.",
            CeCheckId.OnlineServicesMfa => "Turn on multi-factor authentication (two-step verification) for every online service your organisation uses. Cyber Essentials gives no credit for some services and not others.",
            CeCheckId.MalwareProtectionOn => "Open Windows Security > Virus & threat protection, turn real-time protection on, and choose Check for updates under Protection updates.",
            CeCheckId.WebProtectionOn when result.Reason == CeReason.SmartScreenOffByPolicy => "Ask whoever manages this PC to stop turning SmartScreen off, or use browser protection that blocks malicious sites.",
            CeCheckId.WebProtectionOn => "Open Windows Security > App & browser control > Reputation-based protection and check that \"SmartScreen for Microsoft Edge\" and \"Check apps and files\" are on.",
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
    }

    /// <summary>Text for the page's footer line: when the shown results were read.</summary>
    public static string CheckedAtText(DateTimeOffset checkedAt, CultureInfo culture, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(zone);
        DateTimeOffset local = TimeZoneInfo.ConvertTime(checkedAt, zone);
        return "Checked " + local.ToString("d MMMM yyyy 'at' HH:mm", culture) + ". Results aren't saved; check again after changing a setting.";
    }

    /// <summary>FR-CE-04: the 14-day clock, most urgent first.</summary>
    public static IReadOnlyList<CePatchClockRow> PatchClock(IReadOnlyList<CeOutstandingUpdate> waiting, DateTimeOffset nowUtc, CultureInfo culture, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(zone);
        return [.. waiting.OrderBy(update => update.ClockStartUtc).ThenBy(update => update.Name, StringComparer.CurrentCultureIgnoreCase).Select(update =>
        {
            CePatchState state = CePatchClock.State(update, nowUtc);
            int left = CePatchClock.DaysLeft(update, nowUtc);
            string due = state switch
            {
                CePatchState.Overdue => $"Overdue by {Count(-left, "day", "days")}",
                CePatchState.AgeUnknown => AgeUnknownText,
                _ => "Due " + DaysText(left)
            };
            string versions = update.InstalledVersion is { Length: > 0 } installed ? $"{installed} to {update.AvailableVersion}" : "Update to " + update.AvailableVersion;
            string seen = update.CountsFromRelease
                ? "Released " + update.ReleasedOn!.Value.ToString("d MMMM yyyy", culture)
                : "First seen " + TimeZoneInfo.ConvertTime(update.FirstSeenUtc, zone).ToString("d MMMM yyyy", culture);
            StatusTone tone = state switch { CePatchState.Overdue => StatusTone.Critical, CePatchState.DueSoon or CePatchState.AgeUnknown => StatusTone.Attention, _ => StatusTone.Neutral };
            return new CePatchClockRow(update.Name, versions, due, seen, state, tone, HoldText(update.Hold));
        })];
    }

    /// <summary>What the clock says about an update the owner held back; null when it wasn't.</summary>
    public static string? HoldText(CeOwnerHold hold) => hold switch
    {
        CeOwnerHold.Pinned => "Pinned by you. It still counts for Cyber Essentials.",
        CeOwnerHold.Ignored => "Ignored by you. It still counts for Cyber Essentials.",
        CeOwnerHold.Skipped => "Skipped by you. It still counts for Cyber Essentials.",
        _ => null
    };

    /// <summary>
    /// FR-CE-04/04a (Codex review on PR #196): an empty clock means "no app updates waiting" only when at least one update source
    /// has given a result, now or saved from an earlier check. When every source failed, or none has been checked, the
    /// app-update check is "not checked", never a pass on no evidence.
    /// </summary>
    /// <summary>
    /// FR-CE-04b: when the update sources last checked successfully, for the 3-day freshness rule: the oldest last successful
    /// check among the sources with a result (live or saved), since each source's apps are only as current as its check. Null when
    /// no source has one.
    /// </summary>
    public static DateTimeOffset? UpdateSourcesCheckedAt(IEnumerable<SourceSnapshot> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        DateTimeOffset[] times = [.. sources.Where(source => source.State is SourceSnapshotState.Live or SourceSnapshotState.Cached && source.LastSuccessAt is not null)
            .Select(source => source.LastSuccessAt!.Value)];
        return times.Length == 0 ? null : times.Min();
    }

    public static bool AnyUpdateSourceChecked(IEnumerable<SourceSnapshot> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources.Any(source => source.State is SourceSnapshotState.Live or SourceSnapshotState.Cached);
    }

    /// <summary>
    /// FR-CE-04 (second review item 4, Codex review on PR #196): an app PC Steward can't say is up to date. Either no update
    /// source knows it, or its source couldn't be checked. Either way it is Confirm, never a pass.
    /// </summary>
    public static bool LacksUpdateEvidence(string status) =>
        status is nameof(UpdateIntelligenceStatus.Unmanaged) or nameof(UpdateIntelligenceStatus.FailedUnavailable);

    /// <summary>
    /// FR-CE-04 (owner review 2026-12-08): marks each waiting update whose app the owner pinned, ignored or skipped, matched by
    /// source and package. A hold never removes an update from the clock.
    /// </summary>
    public static IReadOnlyList<CeOutstandingUpdate> WithOwnerHolds(IReadOnlyList<CeOutstandingUpdate> waiting, IEnumerable<UpdateIntelligenceItem> items)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        ArgumentNullException.ThrowIfNull(items);
        Dictionary<(string, string), CeOwnerHold> holds = new(SourcePackageComparer.Instance);
        foreach (UpdateIntelligenceItem item in items)
        {
            CeOwnerHold hold = item.Status switch
            {
                UpdateIntelligenceStatus.Pinned => CeOwnerHold.Pinned,
                UpdateIntelligenceStatus.Ignored => CeOwnerHold.Ignored,
                UpdateIntelligenceStatus.Skipped => CeOwnerHold.Skipped,
                _ => CeOwnerHold.None
            };
            if (hold != CeOwnerHold.None && item.Mapping is { } mapping) holds.TryAdd((mapping.SourceId, mapping.PackageId), hold);
        }

        return [.. waiting.Select(update => holds.TryGetValue((update.SourceId, update.PackageId), out CeOwnerHold hold) ? update with { Hold = hold } : update)];
    }

    private sealed class SourcePackageComparer : IEqualityComparer<(string, string)>
    {
        public static readonly SourcePackageComparer Instance = new();
        public bool Equals((string, string) x, (string, string) y) => StringComparer.OrdinalIgnoreCase.Equals(x.Item1, y.Item1) && StringComparer.OrdinalIgnoreCase.Equals(x.Item2, y.Item2);
        public int GetHashCode((string, string) obj) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item1), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item2));
    }

    /// <summary>FR-CE-04a: an update with no release date, seen within 14 days. It may already be overdue.</summary>
    public const string AgeUnknownText = "Confirm: age unknown";

    public const string PatchClockTitle = "14-day update clock";
    public const string PatchClockDescription = "Each app update that's waiting, counted from its release date where WinGet gives one. Cyber Essentials allows 14 days from release. Without a release date, an update seen more than 14 days ago is overdue; otherwise its age is unknown and you confirm it.";

    private static string DaysText(int days) => days switch
    {
        <= 0 => "today",
        1 => "tomorrow",
        _ => "in " + Count(days, "day", "days")
    };

    /// <summary>FR-CE-07: a policy subject ("deferred:N" or "server") in plain words.</summary>
    private static string PolicyText(string subject) => subject == "server"
        ? "updates come from an update server your organisation manages"
        : subject.StartsWith("deferred:", StringComparison.Ordinal) && int.TryParse(subject["deferred:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int days) && days > 0
            ? $"monthly updates are deferred by {Count(days, "day", "days")}"
            : "monthly updates are deferred";

    private static int Int(string text) => int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static int Rank(CeCheckOutcome outcome) => outcome switch
    {
        CeCheckOutcome.Fail => 0,
        CeCheckOutcome.Unknown => 1,
        CeCheckOutcome.Review => 2,
        _ => 3
    };

    private static string DateText(string isoDate) =>
        DateOnly.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
            ? date.ToString("d MMMM yyyy", CultureInfo.CurrentCulture)
            : isoDate;

    private static string List(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1]
    };

    private static string Count(int count, string one, string many) => count.ToString("N0", CultureInfo.CurrentCulture) + " " + (count == 1 ? one : many);

    private static string? Plural(int count, string one, string many) => Count(count, one, many);
}

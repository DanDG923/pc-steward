using System.Globalization;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>How one run of the elevated settings fix ended, as the desktop saw it.</summary>
public enum CeFixRunOutcome
{
    /// <summary>The helper answered for every fix asked for.</summary>
    Completed,

    /// <summary>The owner said no at the Windows prompt; nothing was changed.</summary>
    ElevationDeclined,

    /// <summary>A check before the Windows prompt failed (for example, this isn't an installed, signed copy); nothing was changed.</summary>
    NotStarted,

    /// <summary>The helper started but no valid answer came back; a setting may or may not have changed.</summary>
    NoValidAnswer,
}

/// <summary>One fix, what the helper said it did, and the values it read before writing and back after (ADR-037 review item 3).</summary>
public sealed record CeFixApplied(CeFixId Fix, CeFixApplyOutcome Outcome, IReadOnlyList<long?>? Before = null, IReadOnlyList<long?>? After = null);

/// <summary>The run's result: the outcome and, when it completed, one entry per fix asked for, in the same order.</summary>
public sealed record CeFixRun(CeFixRunOutcome Outcome, IReadOnlyList<CeFixApplied> Results);

/// <summary>
/// FR-CE-05 (ADR-037): applies confirmed settings fixes through the elevated helper. One call is one Windows prompt and one
/// helper launch. Implementations must not throw for expected failures.
/// </summary>
public interface ICeSettingsFixer
{
    Task<CeFixRun> ApplyAsync(IReadOnlyList<CeFixId> fixes, CancellationToken cancellationToken);
}

/// <summary>One line of the result shown after a fix run and a fresh check.</summary>
public sealed record CeFixResultLine(CeFixId Fix, CeFixVerdict Verdict, string Text, StatusTone Tone);

/// <summary>The banner shown after a fix run.</summary>
public sealed record CeFixResultPresentation(string Title, string Body, StatusTone Tone, IReadOnlyList<CeFixResultLine> Lines);

/// <summary>
/// FR-CE-05 (ADR-037): the words for one-click fixes: the button, the confirmation (what changes and how to undo it), and the
/// result after the fresh check.
/// </summary>
public static class CeFixPresenter
{
    public const string FixLabel = "Fix";
    public const string ConfirmButton = "Change settings";
    public const string CancelButton = "Cancel";
    public const string WorkingText = "Changing settings. Windows will ask for permission.";

    public static string FixAllLabel(int count) => count == 1 ? "Fix 1 setting" : $"Fix {count} settings";

    public static string FixHelp(CeFixId fix) => $"Change this setting: {Name(fix)}. You'll see what changes before anything happens.";

    public static string ConfirmTitle(IReadOnlyList<CeFixId> fixes)
    {
        ArgumentNullException.ThrowIfNull(fixes);
        return fixes.Count == 1 ? "Change this setting?" : $"Change {fixes.Count} settings?";
    }

    public const string ConfirmIntro =
        "PC Steward will change only the settings below. Windows will ask for administrator permission, then PC Steward checks the settings again to confirm.";

    public const string ConfirmFooter = "Nothing else changes. PC Steward doesn't make a setting weaker: if one is already stricter, it's left alone.";

    /// <summary>The short name of a fix.</summary>
    public static string Name(CeFixId fix) => fix switch
    {
        CeFixId.AutoPlayOff => "Turn off AutoPlay",
        CeFixId.GuestAccountOff => "Turn off the Guest account",
        CeFixId.LockoutAtTen => "Lock accounts after 10 wrong attempts",
        CeFixId.UacOn => "Turn on User Account Control",
        _ => throw new ArgumentOutOfRangeException(nameof(fix))
    };

    /// <summary>Exactly what the fix changes.</summary>
    public static string Change(CeFixId fix) => fix switch
    {
        CeFixId.AutoPlayOff =>
            "Stops programs starting by themselves from USB drives, discs and other media, for everyone on this PC. Sets the NoDriveTypeAutoRun policy to 255.",
        CeFixId.GuestAccountOff => "Disables the built-in Guest account, so nobody can sign in without a password.",
        CeFixId.LockoutAtTen =>
            "Locks an account after 10 wrong passwords or PINs in a row. The lockout time you have is kept, including \"until an administrator unlocks it\". If the count never resets, it resets after 10 minutes.",
        CeFixId.UacOn =>
            "Turns User Account Control back on, so apps must ask before they make changes. Takes effect after you restart the PC.",
        _ => throw new ArgumentOutOfRangeException(nameof(fix))
    };

    /// <summary>How to undo the fix, in Windows' own tools.</summary>
    public static string Undo(CeFixId fix) => fix switch
    {
        CeFixId.AutoPlayOff =>
            @"To undo: in Registry Editor, delete NoDriveTypeAutoRun under HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer.",
        CeFixId.GuestAccountOff => "To undo: in an administrator terminal, run net user Guest /active:yes.",
        CeFixId.LockoutAtTen => "To undo: in an administrator terminal, run net accounts /lockoutthreshold:0.",
        CeFixId.UacOn => "To undo: open Change User Account Control settings in Control Panel.",
        _ => throw new ArgumentOutOfRangeException(nameof(fix))
    };

    // ---- ADR-037 review: values, warnings, managed PCs ------------------------------------------------------------------

    /// <summary>A fix's values in words, for the confirmation, the result and the report.</summary>
    public static string Values(CeFixId fix, IReadOnlyList<long?>? values)
    {
        if (values is null || !CeFixValues.IsValid(fix, values)) return "couldn't be read";
        return fix switch
        {
            CeFixId.AutoPlayOff => values[0] is { } policy
                ? string.Create(CultureInfo.InvariantCulture, $"NoDriveTypeAutoRun is {policy} (0x{policy:X2})")
                : "NoDriveTypeAutoRun isn't set",
            CeFixId.GuestAccountOff => values[0] == 1 ? "the Guest account is off" : "the Guest account is on",
            CeFixId.LockoutAtTen => (values[2] == 0 ? "accounts never lock" : $"accounts lock after {values[2]} wrong attempts") +
                ", " + (new CeLockoutPolicy((uint)values[0]!.Value, 0, 0).UntilAdministratorUnlocks ? "stay locked until an administrator unlocks them" : $"stay locked for {Seconds(values[0]!.Value)}") +
                $", and the count resets after {Seconds(values[1]!.Value)}",
            CeFixId.UacOn => $"EnableLUA is {Dword(values[0])} and ConsentPromptBehaviorAdmin is {Dword(values[1])}",
            _ => throw new ArgumentOutOfRangeException(nameof(fix))
        };
    }

    /// <summary>
    /// ADR-037 review question (b): the confirmation shows the values the desktop's check read and what the rule would make
    /// them. The helper reads again before it writes and decides on what it reads; the result says if that differed.
    /// </summary>
    public static string Plan(CeFixId fix, IReadOnlyList<long?>? now)
    {
        if (now is null || !CeFixValues.IsValid(fix, now))
            return "Now: PC Steward couldn't read this setting. The administrator helper reads it before changing anything, and leaves a stricter setting alone.";
        return CeFixValues.Planned(fix, now) is { } after
            ? $"Now: {Values(fix, now)}. After: {Values(fix, after)}."
            : $"Now: {Values(fix, now)}. That already meets the rule, so nothing would change.";
    }

    /// <summary>A warning to read before confirming, or null.</summary>
    public static string? Warning(CeFixId fix, CeDeviceFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (fix != CeFixId.LockoutAtTen) return null;
        int accounts = facts.LocalAccounts?.Count(account => account.Enabled && account.RelativeId >= 1000) ?? 0;
        string warning = accounts <= 1
            ? "Before you confirm: you may be the only account on this PC. After 10 wrong passwords or PINs in a row, you'll be locked out until the lockout time passes."
            : "Before you confirm: after 10 wrong passwords or PINs in a row, an account is locked out until the lockout time passes.";
        if (facts.Lockout?.UntilAdministratorUnlocks == true)
            warning += " Your lockout time is \"until an administrator unlocks it\", which PC Steward leaves as it is, so make sure another administrator account could unlock yours.";
        return warning;
    }

    public const string ManagedTitle = "Settings fixes aren't offered on this PC";

    /// <summary>ADR-037 review item 5: why a managed PC gets guided steps only.</summary>
    public static string ManagedBody(CeManagementFacts management)
    {
        ArgumentNullException.ThrowIfNull(management);
        List<string> how = [];
        if (management.DomainJoined == true) how.Add(management.DomainName is { Length: > 0 } domain ? $"joined to the {domain} domain" : "joined to a domain");
        if (management.EntraJoined == true) how.Add("joined to Microsoft Entra ID");
        if (management.DeviceManagement == true) how.Add("enrolled in device management");
        return $"This PC is {string.Join(" and ", how)}, so an organisation manages it. Its policies would set these values back, and changing them is the organisation's decision. Use the steps under each finding, or ask whoever manages this PC.";
    }

    /// <summary>Shown in the confirmation when PC Steward couldn't tell whether the PC is managed.</summary>
    public const string ManagementUnknown =
        "PC Steward couldn't tell whether an organisation manages this PC. If one does, its policies may set these values back.";

    /// <summary>How to undo a saved fix, quoting the value it replaced (ADR-037 review item 3).</summary>
    public static string Undo(CeFixId fix, IReadOnlyList<long?>? before, IReadOnlyList<long?>? after)
    {
        if (before is null || !CeFixValues.IsValid(fix, before)) return Undo(fix);
        switch (fix)
        {
            case CeFixId.AutoPlayOff:
                return before[0] is { } policy
                    ? string.Create(CultureInfo.InvariantCulture, $@"To undo: in Registry Editor, set NoDriveTypeAutoRun under HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer back to {policy} (DWORD).")
                    : Undo(fix);
            case CeFixId.GuestAccountOff:
                return before[0] == 0 ? "To undo: in an administrator terminal, run net user Guest /active:yes (use the account's name if it was renamed)." : "Nothing to undo: the Guest account was already off.";
            case CeFixId.LockoutAtTen:
                List<string> parts = [$"/lockoutthreshold:{before[2]}"];
                bool known = after is not null && CeFixValues.IsValid(fix, after);
                if (!known || after![1] != before[1]) parts.Add(Minutes("lockoutwindow", before[1]!.Value));
                if (!known || after![0] != before[0]) parts.Add(Minutes("lockoutduration", before[0]!.Value));
                return "To undo: in an administrator terminal, run net accounts " + string.Join(" ", parts) + ".";
            default:
                List<string> values = [];
                bool changed = after is not null && CeFixValues.IsValid(fix, after);
                if (!changed || after![0] != before[0]) values.Add($"EnableLUA back to {Dword(before[0])}");
                if (!changed || after![1] != before[1]) values.Add($"ConsentPromptBehaviorAdmin back to {Dword(before[1])}");
                return $@"To undo: in Registry Editor, under HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System, set {string.Join(" and ", values)}, then restart. This turns protection off again.";
        }
    }

    /// <summary>After a run, how to undo each change the helper made, quoting the values it read before; null when it changed nothing.</summary>
    public static string? UndoText(CeFixRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        string[] steps = [.. run.Results.Where(result => result.After is not null)
            .Select(result => $"{Name(result.Fix)}: {Undo(result.Fix, result.Before, result.After)}")];
        return steps.Length == 0 ? null : string.Join(" ", steps);
    }

    private static string Minutes(string option, long seconds) =>
        seconds % 60 == 0 ? $"/{option}:{seconds / 60}" : $"/{option}:{(seconds + 59) / 60} (it was {seconds} seconds)";

    private static string Seconds(long seconds) => seconds % 60 == 0
        ? (seconds / 60 == 1 ? "1 minute" : $"{seconds / 60:N0} minutes")
        : (seconds == 1 ? "1 second" : $"{seconds:N0} seconds");

    private static string Dword(long? value) => value is { } number ? number.ToString(CultureInfo.InvariantCulture) : "not set";

    /// <summary>
    /// The banner after a run. <paramref name="after"/> is the fresh check (null when the settings couldn't be read again).
    /// <paramref name="shown"/> are the values the confirmation showed, so a line can say when the helper read something else.
    /// </summary>
    public static CeFixResultPresentation Result(CeFixRun run, IReadOnlyList<CeCheckResult>? after, IReadOnlyDictionary<CeFixId, IReadOnlyList<long?>?>? shown = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        switch (run.Outcome)
        {
            case CeFixRunOutcome.ElevationDeclined:
                return new("Nothing changed", "Windows' permission prompt was declined, so no setting was changed.", StatusTone.Neutral, []);
            case CeFixRunOutcome.NotStarted:
                return new("Nothing changed",
                    "PC Steward couldn't start its administrator helper, so no setting was changed. Settings fixes need the installed, signed PC Steward. You can still use the steps under each finding.",
                    StatusTone.Attention, []);
            case CeFixRunOutcome.NoValidAnswer:
                return new("Couldn't confirm the change",
                    "The administrator helper didn't answer properly, so some settings may or may not have changed. The results below come from checking the settings again.",
                    StatusTone.Attention, []);
        }

        List<CeFixResultLine> lines = [];
        foreach (CeFixApplied applied in run.Results)
        {
            CeCheckId check = CeFixCatalog.CheckOf(applied.Fix);
            CeCheckResult? fresh = after?.FirstOrDefault(result => result.Id == check);
            CeFixVerdict verdict = CeFixCatalog.Verify(applied.Fix, applied.Outcome, fresh);
            (string text, StatusTone tone) = verdict switch
            {
                CeFixVerdict.Fixed => ($"{Name(applied.Fix)}: done.", StatusTone.Success),
                CeFixVerdict.FixedAfterRestart => ($"{Name(applied.Fix)}: done. Restart the PC to finish.", StatusTone.Attention),
                CeFixVerdict.StillFailing => ($"{Name(applied.Fix)}: changed, but the check still fails. A policy from your organisation or another tool may be setting it back.", StatusTone.Critical),
                CeFixVerdict.NotChanged => ($"{Name(applied.Fix)}: Windows didn't accept the change. Use the steps under the finding.", StatusTone.Critical),
                _ => ($"{Name(applied.Fix)}: PC Steward couldn't read the setting again to confirm. Check again.", StatusTone.Attention)
            };
            if (shown?.GetValueOrDefault(applied.Fix) is { } read && applied.Before is { } helperRead && !read.SequenceEqual(helperRead))
                text += $" The setting had changed since the check: the helper found {Values(applied.Fix, helperRead)} and acted on that.";
            if (verdict == CeFixVerdict.NotChanged && applied.After is { } partial && applied.Before is { } previous && !partial.SequenceEqual(previous))
                text += $" Part of it did change: {Values(applied.Fix, partial)}.";
            lines.Add(new(applied.Fix, verdict, text, tone));
        }

        int done = lines.Count(line => line.Verdict is CeFixVerdict.Fixed or CeFixVerdict.FixedAfterRestart);
        bool restart = lines.Any(line => line.Verdict == CeFixVerdict.FixedAfterRestart);
        StatusTone overall = done == lines.Count ? (restart ? StatusTone.Attention : StatusTone.Success)
            : lines.Any(line => line.Tone == StatusTone.Critical) ? StatusTone.Critical : StatusTone.Attention;
        string title = done == lines.Count ? (lines.Count == 1 ? "Setting fixed" : "Settings fixed")
            : done == 0 ? "Not fixed" : $"{done} of {lines.Count} fixed";
        string body = string.Join(" ", lines.Select(line => line.Text));
        return new(title, body, overall, lines);
    }
}

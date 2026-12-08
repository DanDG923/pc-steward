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

/// <summary>One fix and what the helper said it did.</summary>
public sealed record CeFixApplied(CeFixId Fix, CeFixApplyOutcome Outcome);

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
            "Locks an account after 10 wrong passwords or PINs in a row. If no lockout time is set, the account unlocks after 10 minutes.",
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

    /// <summary>
    /// The banner after a run. <paramref name="after"/> is the fresh check (null when the settings couldn't be read again).
    /// </summary>
    public static CeFixResultPresentation Result(CeFixRun run, IReadOnlyList<CeCheckResult>? after)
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

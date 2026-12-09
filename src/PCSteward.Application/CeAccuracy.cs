using System.Globalization;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>
/// The accuracy harness's Application side: scores PC Steward against an imported vulnerability scan, and puts any score into
/// plain words. The scoring itself (<see cref="AccuracyScore"/>, <see cref="AccuracyScoring"/>) is in Domain so other checks,
/// such as the AI page check's shadow run against WinGet, score the same way.
/// </summary>
public static class CeScanAccuracy
{
    /// <summary>
    /// FR-CE-11: each high or critical scanner finding PC Steward showed as a waiting update agrees; one it didn't is missed; a
    /// waiting update the scanner didn't report is extra. Lower-severity findings aren't scored, matched or not, so a matched
    /// medium finding never counts as an agreement in the high-or-critical score.
    /// </summary>
    public static IReadOnlyList<AccuracyCase> Cases(CeScanReconciliation scan)
    {
        ArgumentNullException.ThrowIfNull(scan);
        return
        [
            .. scan.Both.Where(match => match.Finding.Severity >= CeScanSeverity.High).Select(match => new AccuracyCase(match.Finding.Title, AccuracyOutcome.Agrees, match.PcStewardItem, match.Finding.Title)),
            .. scan.ScannerOnly.Select(match => new AccuracyCase(match.Finding.Title, AccuracyOutcome.Missed, null, match.Finding.Title)),
            .. scan.PcStewardOnly.Select(item => new AccuracyCase(item, AccuracyOutcome.Extra, item, null)),
        ];
    }

    /// <summary>One line for the page and the report, for example "PC Steward showed 9 of the scanner's 10 high or critical findings (90%)."</summary>
    public static string Line(CeScanReconciliation scan)
    {
        AccuracyScore score = AccuracyScore.Of(Cases(scan));
        int reported = score.Agrees + score.Missed;
        string found = reported == 0
            ? "The scanner reported no high or critical findings to compare."
            : $"PC Steward showed {N(score.Agrees)} of the scanner's {N(reported)} high or critical {(reported == 1 ? "finding" : "findings")} ({score.FoundPercent}%).";
        return score.Extra == 0 ? found : $"{found} {N(score.Extra)} waiting {(score.Extra == 1 ? "update wasn't" : "updates weren't")} in the scan.";
    }

    private static string N(int value) => value.ToString("N0", CultureInfo.CurrentCulture);
}

/// <summary>Plain words for any accuracy score, for test output and the host test record.</summary>
public static class AccuracyText
{
    public static string Summary(AccuracyScore score)
    {
        ArgumentNullException.ThrowIfNull(score);
        return string.Create(CultureInfo.InvariantCulture,
            $"{score.Total} scored: {score.Agrees} agree, {score.Disagrees} disagree, {score.Unknown} unknown, {score.Missed} missed, {score.Extra} extra, {score.NeitherFound} neither found. " +
            $"Agreement {Percent(score.AgreementPercent)}, found {Percent(score.FoundPercent)}, correct {Percent(score.CorrectPercent)}.");
    }

    /// <summary>Each case that isn't right, one per line, for a failing test's message or a review.</summary>
    public static string ToInspect(IEnumerable<AccuracyCase> cases)
    {
        ArgumentNullException.ThrowIfNull(cases);
        return string.Join(Environment.NewLine, cases
            .Where(item => item.Outcome is not (AccuracyOutcome.Agrees or AccuracyOutcome.NeitherFound))
            .Select(item => $"{item.Outcome}: {item.Subject} (detected {item.Detected ?? "nothing"}, reference {item.Reference ?? "nothing"})"));
    }

    private static string Percent(int? value) => value is { } percent ? percent.ToString(CultureInfo.InvariantCulture) + "%" : "n/a";
}

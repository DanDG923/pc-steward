namespace PCSteward.Domain;

/// <summary>
/// How one answer from a detector (PC Steward's end-of-support list, its update sources, the AI page check) compares with a
/// reference answer for the same item (a hand-checked corpus, WinGet's version, an assessor's scan). Shared by every accuracy
/// measurement so their scores read the same way.
/// </summary>
public enum AccuracyOutcome
{
    /// <summary>Both named the same thing.</summary>
    Agrees,
    /// <summary>Both named something, and it differs. Each one is a case to inspect.</summary>
    Disagrees,
    /// <summary>The detector said it couldn't tell. Safe, but a miss.</summary>
    Unknown,
    /// <summary>The reference named something and the detector named nothing: a false negative.</summary>
    Missed,
    /// <summary>The detector named something the reference didn't: a false positive, or a gap in the reference.</summary>
    Extra,
    /// <summary>Neither named anything: a true negative.</summary>
    NeitherFound
}

/// <summary>One scored item: what it is, the outcome, and both answers so a disagreement can be inspected.</summary>
public sealed record AccuracyCase(string Subject, AccuracyOutcome Outcome, string? Detected = null, string? Reference = null);

/// <summary>Counts of each outcome, and the measures built from them. A measure with nothing to measure is null, never 0 or 100.</summary>
public sealed record AccuracyScore(int Agrees, int Disagrees, int Unknown, int Missed, int Extra, int NeitherFound)
{
    public int Total => Agrees + Disagrees + Unknown + Missed + Extra + NeitherFound;

    /// <summary>Of the answers where both named something, the share that agreed.</summary>
    public int? AgreementPercent => Percent(Agrees, Agrees + Disagrees);

    /// <summary>Of the items the reference named, the share the detector named correctly (recall).</summary>
    public int? FoundPercent => Percent(Agrees, Agrees + Disagrees + Unknown + Missed);

    /// <summary>Of the items the detector named, the share the reference agrees with (precision).</summary>
    public int? CorrectPercent => Percent(Agrees, Agrees + Disagrees + Extra);

    /// <summary>Every item scored right: nothing disagreed, was missed, unknown or extra.</summary>
    public bool Perfect => Disagrees + Unknown + Missed + Extra == 0;

    public static AccuracyScore Of(IEnumerable<AccuracyOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        int[] counts = new int[Enum.GetValues<AccuracyOutcome>().Length];
        foreach (AccuracyOutcome outcome in outcomes) counts[(int)outcome]++;
        return new(counts[0], counts[1], counts[2], counts[3], counts[4], counts[5]);
    }

    public static AccuracyScore Of(IEnumerable<AccuracyCase> cases)
    {
        ArgumentNullException.ThrowIfNull(cases);
        return Of(cases.Select(item => item.Outcome));
    }

    private static int? Percent(int part, int whole) => whole == 0 ? null : (int)Math.Round(100.0 * part / whole, MidpointRounding.AwayFromZero);
}

/// <summary>Turns a detector's answer and the reference's answer into an outcome.</summary>
public static class AccuracyScoring
{
    /// <summary>
    /// Compares two answers that name a thing (a product, a finding). Blank means "named nothing". <paramref name="detectorUnsure"/>
    /// marks an explicit "can't tell", which is Unknown rather than Missed.
    /// </summary>
    public static AccuracyOutcome Compare(string? detected, string? reference, bool detectorUnsure = false, StringComparer? comparer = null)
    {
        bool named = !string.IsNullOrWhiteSpace(detected);
        bool expected = !string.IsNullOrWhiteSpace(reference);
        if (detectorUnsure && !named) return expected ? AccuracyOutcome.Unknown : AccuracyOutcome.NeitherFound;
        return (named, expected) switch
        {
            (false, false) => AccuracyOutcome.NeitherFound,
            (false, true) => AccuracyOutcome.Missed,
            (true, false) => AccuracyOutcome.Extra,
            _ => (comparer ?? StringComparer.OrdinalIgnoreCase).Equals(detected!.Trim(), reference!.Trim()) ? AccuracyOutcome.Agrees : AccuracyOutcome.Disagrees
        };
    }

    /// <summary>
    /// Compares a detected version with the reference version (for example the AI page check against WinGet's): equal versions
    /// agree under PC Steward's own version comparison, so "1.2" and "1.2.0" agree. No detected version is Unknown.
    /// </summary>
    public static AccuracyOutcome CompareVersions(string? detected, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return string.IsNullOrWhiteSpace(detected) ? AccuracyOutcome.NeitherFound : AccuracyOutcome.Extra;
        if (string.IsNullOrWhiteSpace(detected)) return AccuracyOutcome.Unknown;
        VersionComparisonResult comparison = VersionComparison.Compare(new(reference.Trim(), detected.Trim()));
        return comparison.Outcome == VersionComparisonOutcome.Equal ? AccuracyOutcome.Agrees : AccuracyOutcome.Disagrees;
    }
}

using System.Globalization;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>
/// ADR-037 review item 3: one saved settings fix: when, which fix, what the helper did, the values it read before and back after,
/// and what the fresh check said. <see cref="VerifiedAtUtc"/> is set once a fix that needed a restart is checked after one.
/// </summary>
public sealed record CeFixRecord(long Id, DateTimeOffset AppliedAtUtc, CeFixId Fix, CeFixApplyOutcome Outcome,
    IReadOnlyList<long?>? Before, IReadOnlyList<long?>? After, CeFixVerdict Verdict, DateTimeOffset? VerifiedAtUtc = null);

/// <summary>A fix to save: as <see cref="CeFixRecord"/>, before it has an id.</summary>
public sealed record CeFixRecordDraft(DateTimeOffset AppliedAtUtc, CeFixId Fix, CeFixApplyOutcome Outcome,
    IReadOnlyList<long?>? Before, IReadOnlyList<long?>? After, CeFixVerdict Verdict);

/// <summary>A saved fix's verdict after the check that followed a restart.</summary>
public sealed record CeFixVerdictUpdate(long Id, CeFixVerdict Verdict, DateTimeOffset VerifiedAtUtc);

/// <summary>Where settings fixes are kept. Every elevated change is saved, from the first release (ADR-037 review item 3).</summary>
public interface ICeFixRecordStore
{
    Task SaveCeFixRecordsAsync(IReadOnlyList<CeFixRecordDraft> records, CancellationToken cancellationToken);
    Task<IReadOnlyList<CeFixRecord>> GetCeFixRecordsAsync(CancellationToken cancellationToken);
    Task UpdateCeFixVerdictsAsync(IReadOnlyList<CeFixVerdictUpdate> updates, CancellationToken cancellationToken);
}

/// <summary>The pure parts of the fix record: what to save after a run, how values are stored, and the check after a restart.</summary>
public static class CeFixRecords
{
    /// <summary>One draft per fix the helper answered for, with the verdict the fresh check gave it.</summary>
    public static IReadOnlyList<CeFixRecordDraft> Drafts(CeFixRun run, CeFixResultPresentation result, DateTimeOffset appliedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(result);
        return [.. run.Results.Select(applied => new CeFixRecordDraft(appliedAtUtc, applied.Fix, applied.Outcome, applied.Before, applied.After,
            result.Lines.FirstOrDefault(line => line.Fix == applied.Fix)?.Verdict ?? CeFixVerdict.NotConfirmed))];
    }

    /// <summary>Values as stored: "255", "null,5", or null for no list.</summary>
    public static string? Encode(IReadOnlyList<long?>? values) =>
        values is null ? null : string.Join(",", values.Select(value => value is { } number ? number.ToString(CultureInfo.InvariantCulture) : "null"));

    /// <summary>Stored values read back; anything not of the fix's shape is treated as not recorded.</summary>
    public static IReadOnlyList<long?>? Decode(CeFixId fix, string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 128) return null;
        List<long?> values = [];
        foreach (string part in text.Split(','))
        {
            if (part == "null") values.Add(null);
            else if (long.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number)) values.Add(number);
            else return null;
        }
        return CeFixValues.IsValid(fix, values) ? values : null;
    }

    /// <summary>
    /// ADR-037 review item 8: a fix that needed a restart is checked again on the first check after one. Only records still
    /// waiting on a restart that has since happened change; a check that couldn't read the setting changes nothing.
    /// </summary>
    public static IReadOnlyList<CeFixVerdictUpdate> AfterRestart(IReadOnlyList<CeFixRecord> records, IReadOnlyList<CeCheckResult> fresh,
        DateTimeOffset bootedAtUtc, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(fresh);
        List<CeFixVerdictUpdate> updates = [];
        foreach (CeFixRecord record in records)
        {
            if (record.Verdict != CeFixVerdict.FixedAfterRestart || record.VerifiedAtUtc is not null || bootedAtUtc <= record.AppliedAtUtc) continue;
            CeCheckResult? result = fresh.FirstOrDefault(item => item.Id == CeFixCatalog.CheckOf(record.Fix));
            CeFixVerdict verdict = CeFixCatalog.Verify(record.Fix, CeFixApplyOutcome.Applied, result);
            if (verdict != CeFixVerdict.NotConfirmed) updates.Add(new(record.Id, verdict, nowUtc));
        }
        return updates;
    }
}

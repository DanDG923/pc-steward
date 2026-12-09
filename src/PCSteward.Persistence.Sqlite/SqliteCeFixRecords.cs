using System.Globalization;
using Microsoft.Data.Sqlite;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Persistence.Sqlite;

/// <summary>
/// ADR-037 review item 3: every settings fix made with administrator rights, kept from the first release: when, which fix, what
/// the helper did, the values it read before and back after, and the fresh check's verdict. Rows are untrusted on read: a row
/// with an unknown name or values of the wrong shape is skipped (values) or left out (names).
/// </summary>
public sealed partial class SqliteDatabase : ICeFixRecordStore
{
    /// <summary>The most records read back; the newest are kept.</summary>
    public const int MaximumCeFixRecords = 500;

    private static Task CreateCeFixRecordSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS ce_fix_records (id INTEGER PRIMARY KEY AUTOINCREMENT, applied_at TEXT NOT NULL, fix TEXT NOT NULL, outcome TEXT NOT NULL, " +
            "before_values TEXT, after_values TEXT, verdict TEXT NOT NULL, verified_at TEXT);", cancellationToken, transaction);

    public async Task SaveCeFixRecordsAsync(IReadOnlyList<CeFixRecordDraft> records, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(records);
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await CreateCeFixRecordSchemaAsync(connection, transaction, cancellationToken);
        foreach (CeFixRecordDraft record in records)
        {
            if (!Enum.IsDefined(record.Fix) || !Enum.IsDefined(record.Outcome) || !Enum.IsDefined(record.Verdict)) throw new ArgumentException("Unknown fix, outcome or verdict.", nameof(records));
            await ExecuteAsync(connection, "INSERT INTO ce_fix_records(applied_at,fix,outcome,before_values,after_values,verdict) VALUES ($at,$fix,$outcome,$before,$after,$verdict);",
                cancellationToken, transaction, ("$at", record.AppliedAtUtc.ToUniversalTime()), ("$fix", record.Fix.ToString()), ("$outcome", record.Outcome.ToString()),
                ("$before", CeFixRecords.Encode(record.Before)), ("$after", CeFixRecords.Encode(record.After)), ("$verdict", record.Verdict.ToString()));
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CeFixRecord>> GetCeFixRecordsAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using (SqliteTransaction transaction = connection.BeginTransaction())
        {
            await CreateCeFixRecordSchemaAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id, applied_at, fix, outcome, before_values, after_values, verdict, verified_at FROM ce_fix_records ORDER BY id DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", MaximumCeFixRecords);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<CeFixRecord> records = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!Enum.TryParse(reader.GetString(2), out CeFixId fix) || !Enum.IsDefined(fix) || !Enum.TryParse(reader.GetString(3), out CeFixApplyOutcome outcome) || !Enum.IsDefined(outcome) ||
                !Enum.TryParse(reader.GetString(6), out CeFixVerdict verdict) || !Enum.IsDefined(verdict) || Time(reader.GetString(1)) is not { } appliedAt)
                continue;
            records.Add(new(reader.GetInt64(0), appliedAt, fix, outcome, CeFixRecords.Decode(fix, reader.IsDBNull(4) ? null : reader.GetString(4)),
                CeFixRecords.Decode(fix, reader.IsDBNull(5) ? null : reader.GetString(5)), verdict, reader.IsDBNull(7) ? null : Time(reader.GetString(7))));
        }
        records.Reverse();
        return records;
    }

    public async Task UpdateCeFixVerdictsAsync(IReadOnlyList<CeFixVerdictUpdate> updates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0) return;
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        foreach (CeFixVerdictUpdate update in updates)
        {
            if (!Enum.IsDefined(update.Verdict)) throw new ArgumentException("Unknown verdict.", nameof(updates));
            await ExecuteAsync(connection, "UPDATE ce_fix_records SET verdict = $verdict, verified_at = $at WHERE id = $id AND verified_at IS NULL;", cancellationToken, transaction,
                ("$verdict", update.Verdict.ToString()), ("$at", update.VerifiedAtUtc.ToUniversalTime()), ("$id", update.Id));
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static DateTimeOffset? Time(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at) ? at : null;
}

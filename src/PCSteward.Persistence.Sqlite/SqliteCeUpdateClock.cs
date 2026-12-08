using System.Globalization;
using Microsoft.Data.Sqlite;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Persistence.Sqlite;

/// <summary>
/// FR-CE-04 (ADR-036 amendment 1): when PC Steward first saw an update offered for each package. A row is added when a saved check
/// first offers an update for a package (or from the previous saved check, if that already offered one), kept while any update for
/// it stays waiting (a newer release doesn't reset it), and removed when a saved check of that source no longer offers one. Clear
/// source metadata removes every row.
/// </summary>
public sealed partial class SqliteDatabase : ICeUpdateClockReader, ICeReleaseDateStore
{
    /// <summary>
    /// FR-CE-04a: <c>ce_release_dates</c> holds the release date a source gave for one package version, or null when it gave none,
    /// so each version is asked about once. Rows go when their package's update is installed, and with Clear source metadata.
    /// </summary>
    private static Task CreateCeUpdateClockSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS ce_update_first_seen (source_id TEXT NOT NULL, package_id TEXT NOT NULL, first_seen_at TEXT NOT NULL, first_seen_version TEXT NOT NULL, PRIMARY KEY(source_id, package_id)); " +
            "CREATE TABLE IF NOT EXISTS ce_release_dates (source_id TEXT NOT NULL, package_id TEXT NOT NULL, version TEXT NOT NULL, released_on TEXT, checked_at TEXT NOT NULL, PRIMARY KEY(source_id, package_id, version));",
            cancellationToken, transaction);

    private const string ClockVersion = "COALESCE(f.first_seen_version, c.available_version)";

    /// <summary>The source's last saved check before this one, and the packages it offered updates for.</summary>
    private sealed record CePreviousCheck(DateTimeOffset? CheckedAt, IReadOnlySet<string> Outstanding);

    /// <summary>
    /// Read before a save replaces the cache, so an update that was already waiting when V3 first records it (for example a check
    /// saved by V2) is dated from that earlier check, not from this one.
    /// </summary>
    private static async Task<CePreviousCheck> ReadCePreviousCheckAsync(SqliteConnection connection, SqliteTransaction transaction, string source, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT s.last_success_at, c.package_id, c.installed_version, c.available_version, c.connector_semantics FROM source_snapshots s LEFT JOIN source_package_cache c ON c.source_id = s.source_id WHERE s.source_id = $source;";
        command.Parameters.AddWithValue("$source", source);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        DateTimeOffset? checkedAt = null;
        HashSet<string> outstanding = new(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (DateTimeOffset.TryParse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at)) checkedAt = at;
            if (reader.IsDBNull(1) || reader.IsDBNull(3)) continue;
            SourcePackageRecord cached = new(source, reader.GetString(1), "", null, reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), "", "", null, ConnectorSemantics(reader.GetValue(4)));
            if (CePatchClock.IsOutstanding(cached)) outstanding.Add(cached.PackageId);
        }

        return new(checkedAt, outstanding);
    }

    private static async Task RecordCeUpdateFirstSeenAsync(SqliteConnection connection, SqliteTransaction transaction, SourceSnapshot snapshot, CePreviousCheck previous, CancellationToken cancellationToken)
    {
        string source = SourceId(snapshot.SourceId);
        DateTimeOffset now = snapshot.LastSuccessAt!.Value;
        HashSet<string> outstanding = new(StringComparer.Ordinal);
        foreach (SourcePackageRecord package in snapshot.Packages.Where(CePatchClock.IsOutstanding))
        {
            if (!outstanding.Add(package.PackageId)) continue;
            DateTimeOffset seen = previous.CheckedAt is { } earlier && earlier < now && previous.Outstanding.Contains(package.PackageId) ? earlier : now;
            await ExecuteAsync(connection, "INSERT INTO ce_update_first_seen(source_id,package_id,first_seen_at,first_seen_version) VALUES ($source,$package,$seen,$version) ON CONFLICT(source_id,package_id) DO NOTHING;",
                cancellationToken, transaction, ("$source", source), ("$package", package.PackageId), ("$seen", seen), ("$version", package.AvailableVersion));
        }

        List<string> settled = [];
        await using (SqliteCommand existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = "SELECT package_id FROM ce_update_first_seen WHERE source_id = $source;";
            existing.Parameters.AddWithValue("$source", source);
            await using SqliteDataReader reader = await existing.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (reader.GetString(0) is { } package && !outstanding.Contains(package)) settled.Add(package);
        }

        foreach (string package in settled)
            await ExecuteAsync(connection, "DELETE FROM ce_update_first_seen WHERE source_id = $source AND package_id = $package; DELETE FROM ce_release_dates WHERE source_id = $source AND package_id = $package;", cancellationToken, transaction, ("$source", source), ("$package", package));
    }

    public async Task<IReadOnlyList<CeOutstandingUpdate>> GetCeOutstandingUpdatesAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        // A waiting update with no first-seen row (saved before V3 recorded one) is dated from its source's last saved check.
        // FR-CE-04a: the release date is the one saved for the version first seen (or, with no first-seen row, the version offered now).
        command.CommandText = "SELECT c.source_id, c.package_id, c.display_name, c.installed_version, c.available_version, COALESCE(f.first_seen_at, s.last_success_at), c.connector_semantics, r.released_on " +
            "FROM source_package_cache c JOIN source_snapshots s ON s.source_id = c.source_id LEFT JOIN ce_update_first_seen f ON f.source_id = c.source_id AND f.package_id = c.package_id " +
            "LEFT JOIN ce_release_dates r ON r.source_id = c.source_id AND r.package_id = c.package_id AND r.version = " + ClockVersion + " " +
            "WHERE c.available_version IS NOT NULL ORDER BY 6, c.display_name;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<CeOutstandingUpdate> updates = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            string? installed = reader.IsDBNull(3) ? null : reader.GetString(3);
            string available = reader.GetString(4);
            // Storage is untrusted: a row whose date can't be read, or whose cached versions no longer show an update, is left out.
            if (!DateTimeOffset.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset firstSeen)) continue;
            SourcePackageRecord cached = new(reader.GetString(0), reader.GetString(1), reader.GetString(2), null, installed, available, "", "", null, ConnectorSemantics(reader.GetValue(6)));
            if (!CePatchClock.IsOutstanding(cached)) continue;
            updates.Add(new(cached.SourceId, cached.PackageId, cached.DisplayName, installed, available, firstSeen, ReleasedOn(reader, 7)));
        }

        return updates;
    }

    public async Task<IReadOnlyList<CeReleaseDateRequest>> GetCeReleaseDatesToReadAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT c.source_id, c.package_id, c.installed_version, c.available_version, c.connector_semantics, " + ClockVersion + " " +
            "FROM source_package_cache c JOIN source_snapshots s ON s.source_id = c.source_id LEFT JOIN ce_update_first_seen f ON f.source_id = c.source_id AND f.package_id = c.package_id " +
            "LEFT JOIN ce_release_dates r ON r.source_id = c.source_id AND r.package_id = c.package_id AND r.version = " + ClockVersion + " " +
            "WHERE c.available_version IS NOT NULL AND r.package_id IS NULL ORDER BY COALESCE(f.first_seen_at, s.last_success_at), c.package_id;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<CeReleaseDateRequest> requests = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            SourcePackageRecord cached = new(reader.GetString(0), reader.GetString(1), "", null, reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), "", "", null, ConnectorSemantics(reader.GetValue(4)));
            if (CePatchClock.IsOutstanding(cached)) requests.Add(new(cached.SourceId, cached.PackageId, reader.GetString(5)));
        }

        return requests;
    }

    public async Task SaveCeReleaseDatesAsync(IReadOnlyList<CeReleaseDateAnswer> answers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answers);
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        foreach (CeReleaseDateAnswer answer in answers)
            await ExecuteAsync(connection, "INSERT INTO ce_release_dates(source_id,package_id,version,released_on,checked_at) VALUES ($source,$package,$version,$released,$checked) " +
                "ON CONFLICT(source_id,package_id,version) DO UPDATE SET released_on = excluded.released_on, checked_at = excluded.checked_at;", cancellationToken, transaction,
                ("$source", answer.Request.SourceId), ("$package", answer.Request.PackageId), ("$version", answer.Request.Version),
                ("$released", answer.ReleasedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$checked", answer.CheckedAtUtc));
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Storage is untrusted: anything but an exact <c>yyyy-MM-dd</c> date reads as no date.</summary>
    private static DateOnly? ReleasedOn(SqliteDataReader reader, int column) =>
        !reader.IsDBNull(column) && DateOnly.TryParseExact(reader.GetString(column), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date) ? date : null;
}

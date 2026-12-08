using System.Globalization;
using Microsoft.Data.Sqlite;
using PCSteward.Domain;
using PCSteward.Persistence.Sqlite;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-CE-04 (ADR-036 amendment 1): the first-seen dates behind the 14-day clock. A waiting update keeps its first date across
/// later checks and newer releases, is dropped when a check no longer offers it, and is cleared with source metadata.
/// </summary>
[TestClass]
public sealed class CeUpdateClockStoreTests
{
    private static readonly DateTimeOffset Day1 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public async Task AWaitingUpdateKeepsItsFirstSeenDateUntilItIsInstalled()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await Save(database, Day1, Package("Contoso.Widget", "1.0", "1.1"), Package("Contoso.Current", "2.0", "2.0"));
        await Save(database, Day1.AddDays(3), Package("Contoso.Widget", "1.0", "1.2"), Package("Contoso.Current", "2.0", "2.0"));

        IReadOnlyList<CeOutstandingUpdate> waiting = await database.Store.GetCeOutstandingUpdatesAsync(CancellationToken.None);
        Assert.HasCount(1, waiting);
        Assert.AreEqual("Contoso.Widget", waiting[0].PackageId);
        Assert.AreEqual("1.2", waiting[0].AvailableVersion, "the newest offer is shown");
        Assert.AreEqual(Day1, waiting[0].FirstSeenUtc, "a newer release doesn't reset the clock");

        await Save(database, Day1.AddDays(5), Package("Contoso.Widget", "1.2", "1.2"));
        Assert.HasCount(0, await database.Store.GetCeOutstandingUpdatesAsync(CancellationToken.None));

        await Save(database, Day1.AddDays(9), Package("Contoso.Widget", "1.2", "1.3"));
        Assert.AreEqual(Day1.AddDays(9), (await database.Store.GetCeOutstandingUpdatesAsync(CancellationToken.None)).Single().FirstSeenUtc, "a new update after installing starts a new clock");
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public async Task AnUpdateWithoutARecordedDateIsDatedFromItsSourcesLastCheck()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await Save(database, Day1, Package("Contoso.Widget", "1.0", "1.1"));
        // As a V2 build would leave it: the cache offers the update but no first-seen row exists.
        await database.ExecuteAsync("DELETE FROM ce_update_first_seen;");
        Assert.AreEqual(Day1, (await database.Store.GetCeOutstandingUpdatesAsync(CancellationToken.None)).Single().FirstSeenUtc);

        await Save(database, Day1.AddDays(2), Package("Contoso.Widget", "1.0", "1.1"));
        Assert.AreEqual(Day1, (await database.Store.GetCeOutstandingUpdatesAsync(CancellationToken.None)).Single().FirstSeenUtc, "dated from the earlier check that already offered it");
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public async Task ClearingSourceMetadataClearsTheClock()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await Save(database, Day1, Package("Contoso.Widget", "1.0", "1.1"));
        AdvancedDataClearResult cleared = await database.Store.ClearSourceMetadataAsync(CancellationToken.None);
        Assert.IsTrue(cleared.Succeeded);
        Assert.HasCount(0, await database.Store.GetCeOutstandingUpdatesAsync(CancellationToken.None));
        Assert.AreEqual(0L, await database.ScalarAsync("SELECT COUNT(*) FROM ce_update_first_seen;"));
    }

    [TestMethod]
    [TestCategory("FR-CE-04")]
    public async Task TheClockTableIsNotANumberedMigrationSoV2CanStillOpenTheDatabase()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Assert.AreEqual(18L, await database.ScalarAsync("SELECT MAX(version) FROM schema_migrations;"));
        Assert.AreEqual(1L, await database.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ce_update_first_seen';"));
    }

    private static Task Save(TestDatabase database, DateTimeOffset at, params SourcePackageRecord[] packages) =>
        database.Store.SaveSourceSnapshotAsync(new SourceSnapshot("winget", "1.29", at, SourceSnapshotState.Live, packages, []), CancellationToken.None);

    private static SourcePackageRecord Package(string id, string installed, string available) =>
        new("winget", id, id.Split('.')[^1], "Contoso", installed, available, "User", "x64", null);

    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly string path;
        private TestDatabase(string path, SqliteDatabase store) { this.path = path; Store = store; }
        public SqliteDatabase Store { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            string path = Path.Combine(Path.GetTempPath(), $"pcsteward-ce-{Guid.NewGuid():N}.db");
            SqliteDatabase store = new(path);
            await store.MigrateAsync(CancellationToken.None);
            return new TestDatabase(path, store);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using SqliteConnection connection = Open();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        public async Task<long> ScalarAsync(string sql)
        {
            await using SqliteConnection connection = Open();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public ValueTask DisposeAsync() { File.Delete(path); return ValueTask.CompletedTask; }

        private SqliteConnection Open()
        {
            SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }
    }
}

/// <summary>FR-CE-04 (V3): the scheduled check's notification counts updates near and past the 14-day limit.</summary>
[TestClass]
public sealed class CePatchClockNotificationTests
{
    [TestMethod]
    [TestCategory("FR-CE-04")]
    public void TheScheduledNotificationNamesUpdatesNearAndPastTheLimit()
    {
        DateTimeOffset now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        CeOutstandingUpdate[] waiting =
        [
            new("winget", "A", "A", "1", "2", now.AddDays(-20)),
            new("winget", "B", "B", "1", "2", now.AddDays(-15)),
            new("winget", "C", "C", "1", "2", now.AddDays(-12)),
            new("winget", "D", "D", "1", "2", now.AddDays(-1))
        ];
        ScheduledCheckFindings findings = new ScheduledCheckFindings(4, 0, 0).WithPatchClock(waiting, now);
        Assert.AreEqual(2, findings.PatchOverdue);
        Assert.AreEqual(1, findings.PatchDueSoon);
        Assert.IsTrue(findings.AttentionRequired);
        Assert.AreEqual("Attention required", findings.Result);
        Assert.AreEqual("4 updates are ready. 2 updates are past the 14-day Cyber Essentials limit. 1 update reaches the 14-day limit within 3 days.", findings.NotificationText);

        Assert.AreEqual(ScheduledCheckFindings.None, ScheduledCheckFindings.None.WithPatchClock(null, now), "a clock that couldn't be read adds nothing");
        Assert.AreEqual("Updates ready", ScheduledCheckFindings.None.WithPatchClock([waiting[2]], now).Result, "due soon alone is not a failure");
    }
}

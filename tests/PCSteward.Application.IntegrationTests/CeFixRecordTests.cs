using Microsoft.Data.Sqlite;
using PCSteward.Application;
using PCSteward.Domain;
using PCSteward.Persistence.Sqlite;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// ADR-037 outside review: every elevated change is saved with the values the helper read before and after (item 3), the undo
/// steps quote the saved value, a fix that needed a restart is checked again after one (item 8), the confirmation shows the
/// values the check read (item 6, question b), the lockout warning is shown (item 9), and a managed PC is told why it gets
/// guided steps only (item 5).
/// </summary>
[TestClass]
public sealed class CeFixRecordTests
{
    private static readonly DateTimeOffset AppliedAt = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private static readonly long?[] LockoutOff = [600, 600, 0];
    private static readonly long?[] LockoutTen = [600, 600, 10];
    private static readonly long?[] LockoutForever = [0, 1800, 0];
    private static readonly long?[] UacOff = [0, 0];
    private static readonly long?[] UacHalf = [1, 0];
    private static readonly long?[] UacOn = [1, 5];
    private static readonly long?[] AutoPlayDefault = [145];
    private static readonly long?[] AutoPlayAll = [255];
    private static readonly long?[] GuestOn = [0];
    private static readonly long?[] GuestOff = [1];

    private static CeCheckResult Result(CeCheckId id, CeCheckOutcome outcome, CeReason reason) => new(id, CeCheckResult.ControlOf(id), outcome, reason, []);

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void ValuesAreStoredAsTextAndReadBackOnlyInTheFixesShape()
    {
        Assert.AreEqual("600,600,0", CeFixRecords.Encode(LockoutOff));
        Assert.AreEqual("null,5", CeFixRecords.Encode([null, 5]));
        Assert.IsNull(CeFixRecords.Encode(null));
        CollectionAssert.AreEqual(LockoutOff, CeFixRecords.Decode(CeFixId.LockoutAtTen, "600,600,0")!.ToArray());
        CollectionAssert.AreEqual(new long?[] { null, 5 }, CeFixRecords.Decode(CeFixId.UacOn, "null,5")!.ToArray());
        Assert.IsNull(CeFixRecords.Decode(CeFixId.UacOn, "1,5,7"), "the wrong number of values");
        Assert.IsNull(CeFixRecords.Decode(CeFixId.LockoutAtTen, "600,null,10"), "a lockout value is never missing");
        Assert.IsNull(CeFixRecords.Decode(CeFixId.AutoPlayOff, "0xFF"));
        Assert.IsNull(CeFixRecords.Decode(CeFixId.AutoPlayOff, ""));
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void EachFixTheHelperAnsweredForIsSavedWithItsValuesAndVerdict()
    {
        CeFixRun run = new(CeFixRunOutcome.Completed, [
            new(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, AutoPlayDefault, AutoPlayAll),
            new(CeFixId.UacOn, CeFixApplyOutcome.Failed, UacOff, UacHalf)]);
        CeCheckResult[] after = [Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled), Result(CeCheckId.UacOn, CeCheckOutcome.Fail, CeReason.UacDisabled)];
        IReadOnlyList<CeFixRecordDraft> drafts = CeFixRecords.Drafts(run, CeFixPresenter.Result(run, after), AppliedAt);

        Assert.HasCount(2, drafts);
        Assert.AreEqual(CeFixVerdict.Fixed, drafts[0].Verdict);
        CollectionAssert.AreEqual(AutoPlayDefault, drafts[0].Before!.ToArray());
        CollectionAssert.AreEqual(AutoPlayAll, drafts[0].After!.ToArray());
        Assert.AreEqual(CeFixVerdict.NotChanged, drafts[1].Verdict);
        Assert.AreEqual(CeFixApplyOutcome.Failed, drafts[1].Outcome);
        CollectionAssert.AreEqual(UacHalf, drafts[1].After!.ToArray(), "a partial UAC write records which value changed");
        Assert.HasCount(0, CeFixRecords.Drafts(new(CeFixRunOutcome.ElevationDeclined, []), CeFixPresenter.Result(new(CeFixRunOutcome.ElevationDeclined, []), null), AppliedAt));
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void AFixThatNeededARestartIsCheckedOnceARestartHasHappened()
    {
        CeFixRecord waiting = new(1, AppliedAt, CeFixId.UacOn, CeFixApplyOutcome.AppliedRestartNeeded, UacOff, UacOn, CeFixVerdict.FixedAfterRestart);
        CeFixRecord done = new(2, AppliedAt, CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, AutoPlayDefault, AutoPlayAll, CeFixVerdict.Fixed);
        CeFixRecord checkedBefore = waiting with { Id = 3, VerifiedAtUtc = AppliedAt.AddDays(1) };
        CeFixRecord[] records = [waiting, done, checkedBefore];
        CeCheckResult[] passing = [Result(CeCheckId.UacOn, CeCheckOutcome.Pass, CeReason.UacEnabled), Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled)];
        DateTimeOffset now = AppliedAt.AddHours(3);

        Assert.HasCount(0, CeFixRecords.AfterRestart(records, passing, AppliedAt.AddMinutes(-30), now), "no restart since the fix");

        IReadOnlyList<CeFixVerdictUpdate> updates = CeFixRecords.AfterRestart(records, passing, AppliedAt.AddHours(1), now);
        Assert.HasCount(1, updates, "only the record still waiting on a restart");
        Assert.AreEqual(new CeFixVerdictUpdate(1, CeFixVerdict.Fixed, now), updates[0]);

        CeCheckResult[] setBack = [Result(CeCheckId.UacOn, CeCheckOutcome.Fail, CeReason.UacDisabled)];
        Assert.AreEqual(CeFixVerdict.StillFailing, CeFixRecords.AfterRestart(records, setBack, AppliedAt.AddHours(1), now).Single().Verdict);

        CeCheckResult[] unread = [Result(CeCheckId.UacOn, CeCheckOutcome.Unknown, CeReason.NotRead)];
        Assert.HasCount(0, CeFixRecords.AfterRestart(records, unread, AppliedAt.AddHours(1), now), "a check that couldn't read the setting changes nothing");
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public async Task TheStoreKeepsEveryFixAndSetsARestartVerdictOnce()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Assert.HasCount(0, await database.Store.GetCeFixRecordsAsync(CancellationToken.None));
        await database.Store.SaveCeFixRecordsAsync([
            new(AppliedAt, CeFixId.LockoutAtTen, CeFixApplyOutcome.Applied, LockoutOff, LockoutTen, CeFixVerdict.Fixed),
            new(AppliedAt, CeFixId.UacOn, CeFixApplyOutcome.AppliedRestartNeeded, [null, 5], UacOn, CeFixVerdict.FixedAfterRestart),
            new(AppliedAt, CeFixId.GuestAccountOff, CeFixApplyOutcome.Failed, null, null, CeFixVerdict.NotChanged)], CancellationToken.None);

        IReadOnlyList<CeFixRecord> saved = await database.Store.GetCeFixRecordsAsync(CancellationToken.None);
        Assert.HasCount(3, saved);
        Assert.AreEqual(CeFixId.LockoutAtTen, saved[0].Fix, "oldest first");
        Assert.AreEqual(AppliedAt, saved[0].AppliedAtUtc);
        CollectionAssert.AreEqual(LockoutOff, saved[0].Before!.ToArray());
        CollectionAssert.AreEqual(LockoutTen, saved[0].After!.ToArray());
        CollectionAssert.AreEqual(new long?[] { null, 5 }, saved[1].Before!.ToArray());
        Assert.IsNull(saved[2].Before);
        Assert.IsNull(saved[2].After);

        DateTimeOffset verified = AppliedAt.AddDays(1);
        await database.Store.UpdateCeFixVerdictsAsync([new(saved[1].Id, CeFixVerdict.Fixed, verified)], CancellationToken.None);
        await database.Store.UpdateCeFixVerdictsAsync([new(saved[1].Id, CeFixVerdict.StillFailing, verified.AddDays(1))], CancellationToken.None);
        CeFixRecord uac = (await database.Store.GetCeFixRecordsAsync(CancellationToken.None))[1];
        Assert.AreEqual(CeFixVerdict.Fixed, uac.Verdict, "a record is verified after a restart only once");
        Assert.AreEqual(verified, uac.VerifiedAtUtc);

        // Rows are untrusted on read: values of the wrong shape are dropped, an unknown fix name leaves the row out.
        await database.ExecuteAsync("UPDATE ce_fix_records SET before_values = '1,2,3,4' WHERE fix = 'LockoutAtTen';");
        await database.ExecuteAsync("INSERT INTO ce_fix_records(applied_at,fix,outcome,verdict) VALUES ('2026-12-08T10:00:00Z','FormatDisk','Applied','Fixed');");
        IReadOnlyList<CeFixRecord> reread = await database.Store.GetCeFixRecordsAsync(CancellationToken.None);
        Assert.HasCount(3, reread);
        Assert.IsNull(reread[0].Before);
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void TheConfirmationShowsTheValuesReadAndWhatTheyWouldBecome()
    {
        Assert.AreEqual(
            "Now: accounts never lock, stay locked for 10 minutes, and the count resets after 10 minutes. After: accounts lock after 10 wrong attempts, stay locked for 10 minutes, and the count resets after 10 minutes.",
            CeFixPresenter.Plan(CeFixId.LockoutAtTen, LockoutOff));
        StringAssert.Contains(CeFixPresenter.Plan(CeFixId.LockoutAtTen, LockoutForever), "stay locked until an administrator unlocks them");
        StringAssert.Contains(CeFixPresenter.Plan(CeFixId.LockoutAtTen, LockoutTen), "already meets the rule");
        Assert.AreEqual("Now: NoDriveTypeAutoRun is 145 (0x91). After: NoDriveTypeAutoRun is 255 (0xFF).", CeFixPresenter.Plan(CeFixId.AutoPlayOff, AutoPlayDefault));
        Assert.AreEqual("Now: the Guest account is on. After: the Guest account is off.", CeFixPresenter.Plan(CeFixId.GuestAccountOff, GuestOn));
        Assert.AreEqual("Now: EnableLUA is 0 and ConsentPromptBehaviorAdmin is 0. After: EnableLUA is 1 and ConsentPromptBehaviorAdmin is 5.", CeFixPresenter.Plan(CeFixId.UacOn, UacOff));
        StringAssert.StartsWith(CeFixPresenter.Plan(CeFixId.UacOn, null), "Now: PC Steward couldn't read this setting.");

        CeDeviceFacts facts = new()
        {
            AutoPlay = new(145, null, null),
            LocalAccounts = [new("Guest", 501, true, false), new("Dan", 1001, true, true)],
            Lockout = new(0, 1800, 0),
            UserAccess = new(true, 0, 0)
        };
        CollectionAssert.AreEqual(AutoPlayDefault, CeFixValues.Read(CeFixId.AutoPlayOff, facts)!.ToArray());
        CollectionAssert.AreEqual(GuestOn, CeFixValues.Read(CeFixId.GuestAccountOff, facts)!.ToArray());
        CollectionAssert.AreEqual(LockoutForever, CeFixValues.Read(CeFixId.LockoutAtTen, facts)!.ToArray());
        CollectionAssert.AreEqual(UacOff, CeFixValues.Read(CeFixId.UacOn, facts)!.ToArray());
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void TheLockoutFixWarnsThatTheOwnerCanBeLockedOut()
    {
        CeDeviceFacts single = new() { LocalAccounts = [new("Administrator", 500, false, false), new("Dan", 1001, true, true)], Lockout = new(600, 600, 0) };
        StringAssert.Contains(CeFixPresenter.Warning(CeFixId.LockoutAtTen, single), "you may be the only account on this PC");
        CeDeviceFacts two = single with { LocalAccounts = [new("Dan", 1001, true, true), new("Sam", 1002, true, false)], Lockout = new(0, 600, 0) };
        string warning = CeFixPresenter.Warning(CeFixId.LockoutAtTen, two)!;
        Assert.IsFalse(warning.Contains("only account", StringComparison.Ordinal));
        StringAssert.Contains(warning, "until an administrator unlocks it");
        Assert.IsNull(CeFixPresenter.Warning(CeFixId.AutoPlayOff, single));
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void AManagedPcIsToldWhyItGetsGuidedStepsOnly()
    {
        Assert.AreEqual(
            "This PC is joined to the CONTOSO domain and enrolled in device management, so an organisation manages it. Its policies would set these values back, and changing them is the organisation's decision. Use the steps under each finding, or ask whoever manages this PC.",
            CeFixPresenter.ManagedBody(new(true, false, true, "CONTOSO")));
        StringAssert.Contains(CeFixPresenter.ManagedBody(new(false, true, null)), "joined to Microsoft Entra ID");
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void TheUndoStepsQuoteTheSavedValue()
    {
        Assert.AreEqual(@"To undo: in Registry Editor, set NoDriveTypeAutoRun under HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer back to 145 (DWORD).",
            CeFixPresenter.Undo(CeFixId.AutoPlayOff, AutoPlayDefault, AutoPlayAll));
        Assert.AreEqual(CeFixPresenter.Undo(CeFixId.AutoPlayOff), CeFixPresenter.Undo(CeFixId.AutoPlayOff, [null], AutoPlayAll), "not set before: the general steps");
        Assert.AreEqual("To undo: in an administrator terminal, run net accounts /lockoutthreshold:0.", CeFixPresenter.Undo(CeFixId.LockoutAtTen, LockoutOff, LockoutTen));
        Assert.AreEqual("To undo: in an administrator terminal, run net accounts /lockoutthreshold:0 /lockoutwindow:10 /lockoutduration:10.", CeFixPresenter.Undo(CeFixId.LockoutAtTen, LockoutOff, null));
        StringAssert.Contains(CeFixPresenter.Undo(CeFixId.GuestAccountOff, GuestOn, GuestOff), "net user Guest /active:yes");
        StringAssert.StartsWith(CeFixPresenter.Undo(CeFixId.GuestAccountOff, GuestOff, null), "Nothing to undo");
        StringAssert.Contains(CeFixPresenter.Undo(CeFixId.UacOn, UacOff, UacOn), "set EnableLUA back to 0 and ConsentPromptBehaviorAdmin back to 0, then restart");
        StringAssert.Contains(CeFixPresenter.Undo(CeFixId.UacOn, [1, 0], UacOn), "set ConsentPromptBehaviorAdmin back to 0, then restart");

        CeFixRun run = new(CeFixRunOutcome.Completed, [
            new(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, AutoPlayDefault, AutoPlayAll),
            new(CeFixId.GuestAccountOff, CeFixApplyOutcome.AlreadySet, GuestOff)]);
        string undo = CeFixPresenter.UndoText(run)!;
        StringAssert.StartsWith(undo, "Turn off AutoPlay: To undo:");
        Assert.IsFalse(undo.Contains("Guest", StringComparison.Ordinal), "nothing was written to the Guest account");
        Assert.IsNull(CeFixPresenter.UndoText(new(CeFixRunOutcome.Completed, [new(CeFixId.GuestAccountOff, CeFixApplyOutcome.AlreadySet, GuestOff)])));
    }

    [TestMethod]
    [TestCategory("FR-CE-05")]
    public void TheResultSaysWhenTheHelperReadSomethingElseOrChangedOnlyPart()
    {
        CeFixRun run = new(CeFixRunOutcome.Completed, [
            new(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, [149], AutoPlayAll),
            new(CeFixId.UacOn, CeFixApplyOutcome.Failed, UacOff, UacHalf)]);
        CeCheckResult[] after = [Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled), Result(CeCheckId.UacOn, CeCheckOutcome.Fail, CeReason.UacDisabled)];
        Dictionary<CeFixId, IReadOnlyList<long?>?> shown = new() { [CeFixId.AutoPlayOff] = AutoPlayDefault, [CeFixId.UacOn] = UacOff };
        CeFixResultPresentation result = CeFixPresenter.Result(run, after, shown);

        StringAssert.Contains(result.Lines[0].Text, "The setting had changed since the check: the helper found NoDriveTypeAutoRun is 149 (0x95) and acted on that.");
        Assert.IsFalse(result.Lines[1].Text.Contains("had changed since", StringComparison.Ordinal));
        StringAssert.Contains(result.Lines[1].Text, "Part of it did change: EnableLUA is 1 and ConsentPromptBehaviorAdmin is 0.");
        Assert.AreEqual(CeFixVerdict.NotChanged, result.Lines[1].Verdict, "a partial UAC write is a failure");
    }

    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly string path;
        private TestDatabase(string path, SqliteDatabase store) { this.path = path; Store = store; }
        public SqliteDatabase Store { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            string path = Path.Combine(Path.GetTempPath(), $"pcsteward-cefix-{Guid.NewGuid():N}.db");
            SqliteDatabase store = new(path);
            await store.MigrateAsync(CancellationToken.None);
            return new TestDatabase(path, store);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            await connection.OpenAsync();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        public ValueTask DisposeAsync() { File.Delete(path); return ValueTask.CompletedTask; }
    }
}

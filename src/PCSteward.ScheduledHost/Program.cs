using System.Diagnostics;
using PCSteward.Application;
using PCSteward.Diagnostics;
using PCSteward.Domain;
using PCSteward.Persistence.Sqlite;
using PCSteward.Provider.WinGet;
using PCSteward.Provider.Chocolatey;
using PCSteward.Storage;

namespace PCSteward.ScheduledHost;

/// <summary>One-shot, scan-only Task Scheduler entry point. It never references update execution or elevation.</summary>
internal static class Program
{
    private const string StateDirectoryName = "PCSteward";
    private const string ScanMutexName = "Local\\PCSteward.ScheduledCheck.v1";
    private const int UnresolvedOperationExitCode = 78;

    private static int Main(string[] args)
    {
        if (args.Length != 0) return 64;
        try { return RunAsync().GetAwaiter().GetResult(); }
        catch { return 1; }
    }

    private static Task<int> RunAsync() => Task.Factory.StartNew(RunWithOwnedMutexes, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Native ownership is thread-affine. This dedicated thread holds the common session through
    // reconciliation and the asynchronous scan body, then disposes it before releasing the scan guard.
    private static int RunWithOwnedMutexes()
    {
        using Mutex mutex = new(false, ScanMutexName);
        bool scanLeaseHeld;
        try { scanLeaseHeld = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { scanLeaseHeld = true; }
        if (!scanLeaseHeld) return 0;
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
            using CurrentUserDataOperationSession? session = CurrentUserDataOperationSession.TryAcquire(TimeSpan.Zero, timeout.Token);
            if (session is null) return 0;
            // Reset bootstrap precedes the state directory, SQLite, settings and provider access.
            if (FactoryReset.GetMarkerState() != FactoryResetMarkerState.None) return 0;
            string stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StateDirectoryName);
            Directory.CreateDirectory(stateDirectory);
            SqliteDatabase database = new(Path.Combine(stateDirectory, "pcsteward.db"), new ChocolateyHelperVersionGrammar());
            database.MigrateAsync(timeout.Token).GetAwaiter().GetResult();
            if (!session.Reconcile(new UpdateDispatchReconciliation(database).ReconcileAsync, timeout.Token)) return UnresolvedOperationExitCode;
            timeout.Token.ThrowIfCancellationRequested();
            if (FactoryReset.GetMarkerState() != FactoryResetMarkerState.None ||
                !session.Context.CanReconcile || session.Context.RecoveryRequired) return 0;
            return RunWithLeasesAsync(database, timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { return 2; }
        finally { mutex.ReleaseMutex(); }
    }

    private static async Task<int> RunWithLeasesAsync(SqliteDatabase database, CancellationToken cancellationToken)
    {
        // Set once an enabled check has begun; only then is a timeout or failure a scheduled-check result worth recording.
        ScheduledCheckSettings? started = null;
        try
        {
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            ScheduledCheckSettings settings = await database.GetScheduledCheckSettingsAsync(cancellationToken).ConfigureAwait(false);
            if (!settings.IsEnabled || settings.Cadence == ScheduleCadence.Manual) return 0;
            started = settings;

            ConnectorState wingetInventory = await database.GetConnectorStateAsync(TrustedSourceConnectorConsent.InstalledInventoryConnector, false, cancellationToken).ConfigureAwait(false);
            ConnectorState appxInventory = await database.GetConnectorStateAsync("Current-user AppX/MSIX catalog", true, cancellationToken).ConfigureAwait(false);
            ConnectorState sourceState = await database.GetConnectorStateAsync(TrustedSourceConnectorConsent.PackageSourcesConnector, false, cancellationToken).ConfigureAwait(false);
            bool updateSourcesEnabled = TrustedSourceConnectorConsent.IsEnabled(wingetInventory, sourceState);
            InventoryWorkflow workflow = new(database, database, database,
                [new ScheduledRegistryInventoryProvider(), new ScheduledMsixInventoryProvider(() => appxInventory.Enabled), new WingetLocalInventoryProvider(() => updateSourcesEnabled), new ChocolateyLocalInventoryProvider(() => updateSourcesEnabled)],
                new BoundedScanEventSink(), database, database,
                [new WingetUpdateSourceConnector("winget"), new WingetUpdateSourceConnector("msstore"), new ChocolateyUpdateSourceConnector()]);

            ScanResult scan = await workflow.ScanAsync(null, cancellationToken).ConfigureAwait(false);
            ScheduledCheckFindings findings = ScheduledCheckFindings.None;
            if (scan.Succeeded && updateSourcesEnabled)
            {
                UpdateIntelligenceSummary updates = await workflow.RefreshUpdateIntelligenceAsync(true, cancellationToken).ConfigureAwait(false);
                findings = ScheduledCheckFindings.From(updates);
                // FR-CE-04 (V3): the 14-day Cyber Essentials clock, from the first-seen dates this check just saved. A clock that
                // can't be read never fails the check.
                IReadOnlyList<CeOutstandingUpdate>? clock = null;
                try { clock = await database.GetCeOutstandingUpdatesAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException) { }
                findings = findings.WithPatchClock(clock, DateTimeOffset.UtcNow);
            }

            ScheduledCheckStatus previous = await database.GetScheduledCheckStatusAsync(cancellationToken).ConfigureAwait(false);
            int failures = scan.Succeeded ? 0 : previous.ConsecutiveFailures + 1;
            // Review F-24 (FR-SCH-04, UJ-09): updates that are ready count as attention, and the notification gives the counts.
            bool attention = findings.AttentionRequired;
            string result = scan.Cancelled ? "Cancelled" : scan.Succeeded ? findings.Result : "Failed";
            await database.SaveScheduledCheckStatusAsync(new ScheduledCheckStatus(DateTimeOffset.UtcNow, result, failures), cancellationToken).ConfigureAwait(false);
            if (ScheduledCheckNotificationPolicy.ShouldNotify(settings, attention, scan.Succeeded, failures)) WindowsScheduledCheckNotification.TryShow(result, attention ? findings.NotificationText : "PC Steward could not complete repeated scheduled checks.");
            return scan.Succeeded ? 0 : 1;
        }
        catch (OperationCanceledException) { await RecordFailureAsync(database, started, ScheduledCheckFailureRecorder.TimedOutResult).ConfigureAwait(false); return 2; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { await RecordFailureAsync(database, started, ScheduledCheckFailureRecorder.FailedResult).ConfigureAwait(false); return 1; }
    }

    /// <summary>
    /// FR-SCH-04: a check that began and then timed out or threw still counts as a failed check. Nothing is written when the
    /// check never began or a reset is pending, and the write has its own short limit because the check's token is spent.
    /// </summary>
    private static async Task RecordFailureAsync(SqliteDatabase database, ScheduledCheckSettings? started, string result)
    {
        if (started is null) return;
        try { if (FactoryReset.GetMarkerState() != FactoryResetMarkerState.None) return; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return; }
        ScheduledCheckStatus? status = await ScheduledCheckFailureRecorder.RecordAsync(database, result).ConfigureAwait(false);
        if (status is not null && ScheduledCheckNotificationPolicy.ShouldNotify(started, false, false, status.ConsecutiveFailures))
            WindowsScheduledCheckNotification.TryShow(result, "PC Steward could not complete repeated scheduled checks.");
    }
}

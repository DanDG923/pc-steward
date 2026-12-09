using System.Diagnostics;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>Persisted user choice for scan-only scheduled checks. It contains no update or command authority.</summary>
public enum ScheduleCadence
{
    Manual,
    Daily,
    Weekly
}

public sealed record ScheduledCheckSettings(
    ScheduleCadence Cadence,
    bool IsEnabled,
    bool NotificationsEnabled,
    DayOfWeek WeeklyDay,
    TimeOnly LocalStartTime)
{
    public static ScheduledCheckSettings Manual { get; } = new(ScheduleCadence.Manual, false, false, DayOfWeek.Monday, new TimeOnly(9, 0));

    public ScheduledCheckSettings Normalize()
    {
        if (!Enum.IsDefined(Cadence)) throw new ArgumentOutOfRangeException(nameof(Cadence));
        return Cadence == ScheduleCadence.Manual ? this with { IsEnabled = false } : this;
    }
}

/// <summary>Non-authoritative local status of the bounded scheduled-check host.</summary>
public sealed record ScheduledCheckStatus(DateTimeOffset? LastCompletedAt, string LastResult, int ConsecutiveFailures)
{
    public static ScheduledCheckStatus NotScheduled { get; } = new(null, "Not scheduled", 0);
}

/// <summary>
/// FR-SCH-04, UJ-09 step 3 (review F-24): what a scheduled check found that the owner may want to act on, as counts only.
/// Updates that are ready count as attention, alongside matches that need review and apps whose source gave no result, and
/// the notification says how many of each. It carries no update authority.
/// </summary>
public sealed record ScheduledCheckFindings(int ReadyUpdates, int NeedReview, int Unavailable, int PatchOverdue = 0, int PatchDueSoon = 0)
{
    /// <summary>
    /// FR-CE-04 (V3): adds the 14-day Cyber Essentials clock: updates past the limit and updates within its last three days. A
    /// clock that can't be read adds nothing.
    /// </summary>
    public ScheduledCheckFindings WithPatchClock(IReadOnlyList<CeOutstandingUpdate>? waiting, DateTimeOffset nowUtc) => waiting is null ? this : this with
    {
        PatchOverdue = waiting.Count(update => CePatchClock.State(update, nowUtc) == CePatchState.Overdue),
        PatchDueSoon = waiting.Count(update => CePatchClock.State(update, nowUtc) == CePatchState.DueSoon)
    };

    public static ScheduledCheckFindings None { get; } = new(0, 0, 0);

    public static ScheduledCheckFindings From(UpdateIntelligenceSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        // Fix review RV-4: one app found by two inventories (Windows and WinGet) is two records of one update, and the Updates
        // page shows it once. Ready updates are counted by the package and version they would install.
        int ready = summary.Items.Where(item => item.Status == UpdateIntelligenceStatus.VerifiedUpdate)
            .Select(item => item.Mapping is { } mapping
                ? $"{mapping.SourceId.Trim()}\n{mapping.PackageId.Trim()}\n{mapping.CandidateVersion?.Trim()}".ToUpperInvariant()
                : "\n" + item.StableProductKey)
            .Distinct(StringComparer.Ordinal).Count();
        return new(
            ready,
            summary.Items.Count(item => item.Status == UpdateIntelligenceStatus.ReviewRequired),
            summary.Items.Count(item => item.Status == UpdateIntelligenceStatus.FailedUnavailable));
    }

    public bool AttentionRequired => ReadyUpdates > 0 || NeedReview > 0 || Unavailable > 0 || PatchOverdue > 0 || PatchDueSoon > 0;

    /// <summary>The saved result of a check whose scan succeeded.</summary>
    public string Result => NeedReview > 0 || Unavailable > 0 || PatchOverdue > 0 ? "Attention required" : ReadyUpdates > 0 || PatchDueSoon > 0 ? "Updates ready" : "Completed";

    /// <summary>The notification's one line, with the counts; empty when nothing needs attention.</summary>
    public string NotificationText => string.Join(" ", new[]
    {
        ReadyUpdates == 0 ? null : ReadyUpdates == 1 ? "1 update is ready." : $"{ReadyUpdates} updates are ready.",
        NeedReview == 0 ? null : NeedReview == 1 ? "1 app needs review." : $"{NeedReview} apps need review.",
        Unavailable == 0 ? null : Unavailable == 1 ? "1 app couldn't be checked." : $"{Unavailable} apps couldn't be checked.",
        PatchOverdue == 0 ? null : PatchOverdue == 1 ? "1 update is past the 14-day Cyber Essentials limit." : $"{PatchOverdue} updates are past the 14-day Cyber Essentials limit.",
        PatchDueSoon == 0 ? null : PatchDueSoon == 1 ? "1 update reaches the 14-day limit within 3 days." : $"{PatchDueSoon} updates reach the 14-day limit within 3 days.",
    }.Where(part => part is not null));
}

/// <summary>Notification policy deliberately contains no notification transport or update authority.</summary>
public static class ScheduledCheckNotificationPolicy
{
    public static bool ShouldNotify(ScheduledCheckSettings settings, bool attentionRequired, bool scanSucceeded, int consecutiveFailures) =>
        settings.NotificationsEnabled && (attentionRequired || (!scanSucceeded && consecutiveFailures >= 2));
}

/// <summary>
/// FR-SCH-04: records a scheduled check that started and then timed out or failed, so the failure count rises and the
/// repeated-failure notice can fire. The check's own token is already cancelled by then, so this write has its own short limit.
/// </summary>
public static class ScheduledCheckFailureRecorder
{
    public const string TimedOutResult = "Timed out";
    public const string FailedResult = "Failed";
    public static readonly TimeSpan WriteLimit = TimeSpan.FromSeconds(10);

    /// <summary>Returns the saved status, or null when it could not be read and saved within <see cref="WriteLimit"/>.</summary>
    public static async Task<ScheduledCheckStatus?> RecordAsync(IScheduledCheckSettingsStore store, string result, TimeProvider? clock = null, TimeSpan? writeLimit = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(result);
        try
        {
            TimeSpan budget = writeLimit ?? WriteLimit;
            long started = Stopwatch.GetTimestamp();
            using CancellationTokenSource limit = new(budget);
            ScheduledCheckStatus previous = await store.GetScheduledCheckStatusAsync(limit.Token, budget).ConfigureAwait(false);
            int failures = previous.ConsecutiveFailures >= int.MaxValue - 1 ? int.MaxValue : Math.Max(0, previous.ConsecutiveFailures) + 1;
            ScheduledCheckStatus status = new((clock ?? TimeProvider.System).GetUtcNow(), result, failures);
            await store.SaveScheduledCheckStatusAsync(status, limit.Token, budget - Stopwatch.GetElapsedTime(started)).ConfigureAwait(false);
            return status;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }
}

public interface IScheduledCheckSettingsStore
{
    Task<ScheduledCheckSettings> GetScheduledCheckSettingsAsync(CancellationToken cancellationToken);
    Task SaveScheduledCheckSettingsAsync(ScheduledCheckSettings settings, CancellationToken cancellationToken);
    Task<ScheduledCheckStatus> GetScheduledCheckStatusAsync(CancellationToken cancellationToken, TimeSpan? lockWaitLimit = null);
    Task SaveScheduledCheckStatusAsync(ScheduledCheckStatus status, CancellationToken cancellationToken, TimeSpan? lockWaitLimit = null);
}

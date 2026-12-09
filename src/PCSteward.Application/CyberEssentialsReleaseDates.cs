using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>FR-CE-04a: one waiting update's version whose release date PC Steward hasn't read yet.</summary>
public sealed record CeReleaseDateRequest(string SourceId, string PackageId, string Version);

/// <summary>What reading a release date found.</summary>
public enum CeReleaseDateReadOutcome
{
    /// <summary>The source gives a release date for that version.</summary>
    Dated,
    /// <summary>The source answered for that version but gives no release date. Saved, so it isn't asked again.</summary>
    NoDate,
    /// <summary>No usable answer (timeout, error, unexpected output). Not saved, so the next check asks again.</summary>
    Failed
}

public sealed record CeReleaseDateRead(CeReleaseDateReadOutcome Outcome, DateOnly? ReleasedOn = null)
{
    public static CeReleaseDateRead Failed { get; } = new(CeReleaseDateReadOutcome.Failed);
    public static CeReleaseDateRead NoDate { get; } = new(CeReleaseDateReadOutcome.NoDate);
    public static CeReleaseDateRead Dated(DateOnly releasedOn) => new(CeReleaseDateReadOutcome.Dated, releasedOn);
}

/// <summary>A read worth keeping: a date, or the source's answer that it has none.</summary>
public sealed record CeReleaseDateAnswer(CeReleaseDateRequest Request, DateOnly? ReleasedOn, DateTimeOffset CheckedAtUtc);

/// <summary>FR-CE-04a: reads the release date a source gives for one exact package version. Read only; never installs.</summary>
public interface ICeReleaseDateSource
{
    /// <summary>Whether this source can give release dates for packages from <paramref name="sourceId"/>.</summary>
    bool Reads(string sourceId);

    Task<CeReleaseDateRead> ReadAsync(CeReleaseDateRequest request, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>FR-CE-04a: saved release-date answers, kept per source, package and version.</summary>
public interface ICeReleaseDateStore
{
    /// <summary>The first-seen version of each waiting update that has no saved answer, oldest waiting first.</summary>
    Task<IReadOnlyList<CeReleaseDateRequest>> GetCeReleaseDatesToReadAsync(CancellationToken cancellationToken);

    Task SaveCeReleaseDatesAsync(IReadOnlyList<CeReleaseDateAnswer> answers, CancellationToken cancellationToken);
}

/// <summary>
/// FR-CE-04a: release dates for the 14-day clock. Before the clock is read, each waiting update whose first-seen version has no
/// saved answer is asked once, within a fixed number of reads and time; answers are saved, so a version is asked about only once.
/// Anything that goes wrong here leaves the clock counting from first seen; it never stops the clock being read.
/// </summary>
public static class CeReleaseDateRefresh
{
    public const int MaximumReadsPerCheck = 24;
    public static readonly TimeSpan PerRead = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    public static async Task<IReadOnlyList<CeOutstandingUpdate>> ReadClockAsync(
        Func<CancellationToken, Task<IReadOnlyList<CeReleaseDateRequest>>> toRead,
        ICeReleaseDateSource? source,
        Func<IReadOnlyList<CeReleaseDateAnswer>, CancellationToken, Task> save,
        Func<CancellationToken, Task<IReadOnlyList<CeOutstandingUpdate>>> readClock,
        CancellationToken cancellationToken,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(toRead);
        ArgumentNullException.ThrowIfNull(save);
        ArgumentNullException.ThrowIfNull(readClock);
        if (source is not null)
        {
            try { await FillAsync(toRead, source, save, time ?? TimeProvider.System, cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested) { }
        }

        return await readClock(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks for the missing dates in the order given (oldest waiting first) and saves the answers; returns how many were saved.</summary>
    public static async Task<int> FillAsync(
        Func<CancellationToken, Task<IReadOnlyList<CeReleaseDateRequest>>> toRead,
        ICeReleaseDateSource source,
        Func<IReadOnlyList<CeReleaseDateAnswer>, CancellationToken, Task> save,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(toRead);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(save);
        ArgumentNullException.ThrowIfNull(time);
        IReadOnlyList<CeReleaseDateRequest> requests = await toRead(cancellationToken).ConfigureAwait(false);
        List<CeReleaseDateAnswer> answers = [];
        long started = time.GetTimestamp();
        HashSet<(string, string, string)> asked = [];
        foreach (CeReleaseDateRequest request in requests.Where(request => source.Reads(request.SourceId)))
        {
            if (asked.Count >= MaximumReadsPerCheck || !asked.Add((request.SourceId, request.PackageId, request.Version))) continue;
            TimeSpan left = Budget - time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero) break;
            CeReleaseDateRead read;
            try { read = await source.ReadAsync(request, left < PerRead ? left : PerRead, cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested) { read = CeReleaseDateRead.Failed; }
            if (read.Outcome == CeReleaseDateReadOutcome.Failed) continue;
            answers.Add(new(request, read.Outcome == CeReleaseDateReadOutcome.Dated ? read.ReleasedOn : null, time.GetUtcNow()));
        }

        if (answers.Count != 0) await save(answers, cancellationToken).ConfigureAwait(false);
        return answers.Count;
    }
}

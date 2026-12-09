using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PCSteward.Domain;

namespace PCSteward.Readiness.Windows;

/// <summary>
/// FR-CE-07: reads Windows Update's own view of the patch level, unelevated and read only, through the Windows Update Agent's COM
/// objects (<c>Microsoft.Update.Session</c> and <c>Microsoft.Update.AutoUpdate</c>) with late binding:
/// <list type="bullet">
/// <item>when Windows Update last searched successfully (<c>IAutomaticUpdates2.Results.LastSearchSuccessDate</c>, UTC);</item>
/// <item>the software updates its last search found not installed, hidden ones included, from its local store
/// (the searcher's <c>Online</c> property set to false, so no new search goes online); optional (browse-only) updates and feature upgrades are
/// left out; each update's <c>LastDeploymentChangeTime</c> (UTC) is its publish date;</item>
/// <item>the most recent successful install of a Windows cumulative (quality) update, from the update history;</item>
/// <item>deferral and managed-update-server policy, from the registry.</item>
/// </list>
/// It never installs, hides, downloads or changes anything. Anything that can't be read is left null, so the check says "not read"
/// or "Confirm", never Pass.
/// </summary>
internal static partial class WindowsUpdatePatchReader
{
    /// <summary>The longest the read may take; the Windows Update service can be slow to start.</summary>
    public static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(45);

    private const string SessionProgId = "Microsoft.Update.Session";
    private const string AutoUpdateProgId = "Microsoft.Update.AutoUpdate";
    private const int MaximumPending = 200;
    private const int MaximumHistory = 500;

    /// <summary>
    /// Runs the read on its own single-threaded-apartment thread (the Windows Update Agent's objects are apartment-threaded) and
    /// abandons it, unawaited, if it runs out of time.
    /// </summary>
    public static async Task<CeWindowsPatchFacts?> ReadAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<CeWindowsPatchFacts?> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            try { done.TrySetResult(Read()); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { done.TrySetResult(null); }
        }) { IsBackground = true, Name = "PC Steward Windows Update read" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Task finished = await Task.WhenAny(done.Task, Task.Delay(ReadLimit, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return finished == done.Task ? await done.Task.ConfigureAwait(false) : null;
    }

    private static CeWindowsPatchFacts? Read()
    {
        IReadOnlyList<CeWindowsUpdatePolicy> policies = Policies();
        DateTimeOffset? lastSearch = Try(LastSearchSuccess);
        Type? sessionType = Type.GetTypeFromProgID(SessionProgId, throwOnError: false);
        if (sessionType is null) return new(lastSearch, null, null, policies);
        object? session = null, searcher = null;
        try
        {
            session = Activator.CreateInstance(sessionType);
            if (session is null) return new(lastSearch, null, null, policies);
            searcher = ((dynamic)session).CreateUpdateSearcher();
            ((dynamic)searcher!).Online = false;
            IReadOnlyList<CeWindowsPendingUpdate>? pending = Try(() => Pending(searcher));
            DateTimeOffset? quality = Try(() => LastQualityUpdate(searcher));
            return new(lastSearch, pending, quality, policies);
        }
        finally
        {
            ComObjects.Release(searcher);
            ComObjects.Release(session);
        }
    }

    // Hidden updates are left out unless asked for, so the criteria name both (top-level OR is allowed).
    private const string PendingCriteria = "(IsInstalled=0 and IsHidden=0 and Type='Software') or (IsInstalled=0 and IsHidden=1 and Type='Software')";

    private static List<CeWindowsPendingUpdate>? Pending(object searcher)
    {
        object? result = null, updates = null;
        try
        {
            result = ((dynamic)searcher).Search(PendingCriteria);
            // OperationResultCode: 2 succeeded, 3 succeeded with errors. Anything else is not read.
            int code = (int)((dynamic)result!).ResultCode;
            if (code is not (2 or 3)) return null;
            updates = ((dynamic)result).Updates;
            int count = (int)((dynamic)updates!).Count;
            List<CeWindowsPendingUpdate> pending = [];
            for (int index = 0; index < Math.Min(count, MaximumPending); index++)
            {
                object? update = ((dynamic)updates).Item(index);
                try
                {
                    if (update is null || (bool)((dynamic)update).BrowseOnly || IsUpgrade(update)) continue;
                    string title = Clean((string?)((dynamic)update).Title) ?? "Windows update";
                    DateTimeOffset? published = Utc(Try(() => (object?)((dynamic)update).LastDeploymentChangeTime));
                    pending.Add(new(title, published, (bool)((dynamic)update).IsHidden));
                }
                finally
                {
                    ComObjects.Release(update);
                }
            }

            return pending;
        }
        finally
        {
            ComObjects.Release(updates);
            ComObjects.Release(result);
        }
    }

    /// <summary>Feature updates (the "Upgrades" classification) move Windows to a new version; the lifecycle check covers those.</summary>
    private static bool IsUpgrade(object update)
    {
        object? categories = null;
        try
        {
            categories = ((dynamic)update).Categories;
            int count = (int)((dynamic)categories!).Count;
            for (int index = 0; index < count; index++)
            {
                object? category = ((dynamic)categories).Item(index);
                try
                {
                    if (category is not null && string.Equals((string?)((dynamic)category).Type, "UpdateClassification", StringComparison.Ordinal) &&
                        string.Equals((string?)((dynamic)category).Name, "Upgrades", StringComparison.Ordinal)) return true;
                }
                finally
                {
                    ComObjects.Release(category);
                }
            }

            return false;
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            ComObjects.Release(categories);
        }
    }

    /// <summary>The newest successful install (operation 1, result 2 or 3) whose title is a Windows cumulative or security update.</summary>
    private static DateTimeOffset? LastQualityUpdate(object searcher)
    {
        int total = (int)((dynamic)searcher).GetTotalHistoryCount();
        if (total <= 0) return null;
        object? history = ((dynamic)searcher).QueryHistory(0, Math.Min(total, MaximumHistory));
        try
        {
            int count = (int)((dynamic)history!).Count;
            DateTimeOffset? newest = null;
            for (int index = 0; index < count; index++)
            {
                object? entry = ((dynamic)history).Item(index);
                try
                {
                    if (entry is null || (int)((dynamic)entry).Operation != 1 || (int)((dynamic)entry).ResultCode is not (2 or 3)) continue;
                    if (!IsQualityUpdateTitle((string?)((dynamic)entry).Title)) continue;
                    if (Utc(Try(() => (object?)((dynamic)entry).Date)) is { } at && (newest is null || at > newest)) newest = at;
                }
                finally
                {
                    ComObjects.Release(entry);
                }
            }

            return newest;
        }
        finally
        {
            ComObjects.Release(history);
        }
    }

    /// <summary>
    /// A monthly Windows quality update, by title: "… Cumulative Update for Windows 11 …" (not .NET), or the shorter titles that end
    /// with the build it installs, such as "Security Update (KB5060842) (26100.4349)".
    /// </summary>
    internal static bool IsQualityUpdateTitle(string? title) =>
        title is not null && !title.Contains(".NET", StringComparison.OrdinalIgnoreCase) && QualityTitle().IsMatch(title);

    [GeneratedRegex(@"Cumulative Update (Preview )?for Windows 1[01]\b|\b(Security|Cumulative) Update\b.*\(KB[0-9]{6,8}\)\s*\((2[0-9]{4})\.[0-9]{1,6}\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex QualityTitle();

    private static DateTimeOffset? LastSearchSuccess()
    {
        Type? type = Type.GetTypeFromProgID(AutoUpdateProgId, throwOnError: false);
        if (type is null) return null;
        object? automatic = null, results = null;
        try
        {
            automatic = Activator.CreateInstance(type);
            results = ((dynamic)automatic!).Results;
            return Utc(Try(() => (object?)((dynamic)results!).LastSearchSuccessDate));
        }
        finally
        {
            ComObjects.Release(results);
            ComObjects.Release(automatic);
        }
    }

    /// <summary>
    /// Deferral of quality updates (Group Policy, MDM, or the older Settings value) and a managed update server (WSUS) set by
    /// policy. Read-only registry reads; any value that can't be read is treated as not set.
    /// </summary>
    internal static IReadOnlyList<CeWindowsUpdatePolicy> Policies()
    {
        List<CeWindowsUpdatePolicy> policies = [];
        const string group = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
        int? days = null;
        if (RegistryValues.Dword(RegistryHive.LocalMachine, group, "DeferQualityUpdates") == 1)
            days = RegistryValues.Dword(RegistryHive.LocalMachine, group, "DeferQualityUpdatesPeriodInDays") ?? 0;
        days = Max(days, Positive(RegistryValues.Dword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\PolicyManager\current\device\Update", "DeferQualityUpdatesPeriodInDays")));
        days = Max(days, Positive(RegistryValues.Dword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "DeferQualityUpdatesPeriodInDays")));
        if (days is { } deferred) policies.Add(new(CeWindowsUpdatePolicyKind.QualityUpdatesDeferred, deferred));
        if (RegistryValues.Dword(RegistryHive.LocalMachine, group + @"\AU", "UseWUServer") == 1 &&
            !string.IsNullOrWhiteSpace(RegistryValues.Text(RegistryHive.LocalMachine, group, "WUServer")))
            policies.Add(new(CeWindowsUpdatePolicyKind.ManagedUpdateServer));
        return policies;
    }

    private static int? Positive(int? value) => value is > 0 ? value : null;
    private static int? Max(int? a, int? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    /// <summary>The agent returns dates as UTC <see cref="DateTime"/> values; an empty or year-1 date is "not known".</summary>
    private static DateTimeOffset? Utc(object? value) => value is DateTime date && date.Year > 2000
        ? new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc))
        : null;

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string cleaned = new([.. text.Where(character => !char.IsControl(character))]);
        return cleaned.Length > 200 ? cleaned[..200] : cleaned.Trim();
    }

    private static T? Try<T>(Func<T?> read)
    {
        try { return read(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return default; }
    }
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace PCSteward.Domain;

/// <summary>
/// FR-CE-04: an app update that is still waiting, with when PC Steward first saw it. <see cref="FirstSeenUtc"/> is the first
/// successful check that offered an update for the package, kept while any update stays waiting, so a newer release never resets
/// the clock on an older unpatched one.
/// </summary>
public sealed record CeOutstandingUpdate(string SourceId, string PackageId, string Name, string? InstalledVersion, string AvailableVersion, DateTimeOffset FirstSeenUtc);

/// <summary>Where a waiting update stands against the 14-day limit.</summary>
public enum CePatchState
{
    InTime,
    DueSoon,
    Overdue
}

/// <summary>
/// FR-CE-04 (ADR-036 amendment 1): Cyber Essentials' 14-day rule for app updates. The scheme requires high-risk and critical
/// updates within 14 days of release and treats an update whose maker gives no severity as critical; WinGet gives no severity, so
/// every waiting update is held to 14 days. PC Steward can only count from when it first saw the update, which is never before
/// its release, so the real deadline may be earlier; the page says so.
/// </summary>
public static class CePatchClock
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(14);

    /// <summary>An update with this little time or less left is due soon.</summary>
    public static readonly TimeSpan DueSoonWithin = TimeSpan.FromDays(3);

    public static DateTimeOffset Deadline(CeOutstandingUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return update.FirstSeenUtc + Window;
    }

    /// <summary>Whole days left before the deadline (0 on its last day), or negative days past it.</summary>
    public static int DaysLeft(CeOutstandingUpdate update, DateTimeOffset nowUtc) =>
        (int)Math.Floor((Deadline(update) - nowUtc).TotalDays);

    public static CePatchState State(CeOutstandingUpdate update, DateTimeOffset nowUtc)
    {
        TimeSpan left = Deadline(update) - nowUtc;
        return left < TimeSpan.Zero ? CePatchState.Overdue : left <= DueSoonWithin ? CePatchState.DueSoon : CePatchState.InTime;
    }

    /// <summary>
    /// Whether the source offers an update for this package. A newer version counts; so does a version PC Steward can't compare
    /// that differs from the installed one, because Cyber Essentials can't be met by assuming an update isn't needed.
    /// </summary>
    public static bool IsOutstanding(SourcePackageRecord package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (string.IsNullOrWhiteSpace(package.AvailableVersion)) return false;
        VersionComparisonResult result = VersionComparison.Compare(new(package.InstalledVersion, package.AvailableVersion, package.RequiresConnectorSpecificVersionSemantics));
        return result.Outcome switch
        {
            VersionComparisonOutcome.Newer => true,
            VersionComparisonOutcome.Incomparable or VersionComparisonOutcome.ConnectorDeferred =>
                !string.IsNullOrWhiteSpace(package.InstalledVersion) && !string.Equals(package.InstalledVersion.Trim(), package.AvailableVersion.Trim(), StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }
}

/// <summary>One installed app as the latest scan listed it.</summary>
public sealed record CeInstalledApp(string Name, string? Version);

/// <summary>A product whose maker has stopped security updates, matched by its installed name (and version, where the name has none).</summary>
public sealed record CeEndOfLifeEntry(string Product, string NamePattern, string? VersionPattern, DateOnly EndOfSupport)
{
    private readonly Regex name = new(NamePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private readonly Regex? version = VersionPattern is null ? null : new(VersionPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public bool Matches(CeInstalledApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!name.IsMatch(app.Name)) return false;
        return version is null || app.Version is { } installed && version.IsMatch(installed);
    }
}

/// <summary>An installed app that matches an end-of-support entry whose date has passed.</summary>
public sealed record CeUnsupportedApp(CeInstalledApp App, CeEndOfLifeEntry Entry);

/// <summary>
/// FR-CE-04: software that no longer gets security updates, compiled in and dated. Cyber Essentials requires such software to be
/// removed (or moved out of scope). The list is deliberately short and certain; anything not on it still needs the owner's eye,
/// so finding nothing is Review, never Pass. Entries take effect only once their date has passed.
/// </summary>
public static class CeEndOfLifeCatalog
{
    /// <summary>When the list was last checked against the makers' lifecycle pages.</summary>
    public static readonly DateOnly CheckedOn = new(2026, 12, 8);

    private const string DotNet = @"^Microsoft (\.NET(?! Framework)|Windows Desktop|ASP\.NET Core)\b.*?\b";

    public static IReadOnlyList<CeEndOfLifeEntry> Entries { get; } =
    [
        new("Adobe Flash Player", @"^Adobe Flash Player\b", null, new(2020, 12, 31)),
        new("Microsoft Silverlight", @"^Microsoft Silverlight\b", null, new(2021, 10, 12)),
        new("QuickTime for Windows", @"^QuickTime\b", null, new(2016, 4, 14)),
        new("Java 6", @"^Java(\(TM\))? 6 Update\b", null, new(2018, 12, 31)),
        new("Java 7", @"^Java(\(TM\))? 7 Update\b", null, new(2022, 7, 19)),
        new("Python 2.7", @"^Python 2\.\d", null, new(2020, 1, 1)),
        new("Python 3.8", @"^Python 3\.8\.", null, new(2024, 10, 7)),
        new("Python 3.9", @"^Python 3\.9\.", null, new(2025, 10, 31)),
        new("Node.js 16", @"^Node\.js$", @"^16\.", new(2023, 9, 11)),
        new("Node.js 18", @"^Node\.js$", @"^18\.", new(2025, 4, 30)),
        new("Node.js 20", @"^Node\.js$", @"^20\.", new(2026, 4, 30)),
        new("Microsoft Office 2010", @"^Microsoft Office\b.*\b2010\b", null, new(2020, 10, 13)),
        new("Microsoft Office 2013", @"^Microsoft Office\b.*\b2013\b", null, new(2023, 4, 11)),
        new("Microsoft Office 2016", @"^Microsoft Office\b.*\b2016\b", null, new(2025, 10, 14)),
        new("Microsoft Office 2019", @"^Microsoft Office\b.*\b2019\b", null, new(2025, 10, 14)),
        new("Microsoft Office 2021", @"^Microsoft Office (?!LTSC)\b.*\b2021\b", null, new(2026, 10, 13)),
        new("Visual C++ 2005 runtime", @"^Microsoft Visual C\+\+ 2005 Redistributable\b", null, new(2016, 4, 12)),
        new("Visual C++ 2008 runtime", @"^Microsoft Visual C\+\+ 2008 Redistributable\b", null, new(2018, 4, 10)),
        new("Visual C++ 2010 runtime", @"^Microsoft Visual C\+\+ 2010\b.*Redistributable\b", null, new(2020, 7, 14)),
        new("Visual C++ 2012 runtime", @"^Microsoft Visual C\+\+ 2012 Redistributable\b", null, new(2023, 1, 10)),
        new("Visual C++ 2013 runtime", @"^Microsoft Visual C\+\+ 2013 Redistributable\b", null, new(2024, 4, 9)),
        new(".NET Core 3.1", DotNet + @"3\.1\.\d+", null, new(2022, 12, 13)),
        new(".NET 5", DotNet + @"5\.0\.\d+", null, new(2022, 5, 10)),
        new(".NET 6", DotNet + @"6\.0\.\d+", null, new(2024, 11, 12)),
        new(".NET 7", DotNet + @"7\.0\.\d+", null, new(2024, 5, 14)),
        new(".NET 8", DotNet + @"8\.0\.\d+", null, new(2026, 11, 10)),
        new(".NET 9", DotNet + @"9\.0\.\d+", null, new(2026, 11, 10))
    ];

    /// <summary>Installed apps whose product's support has ended on or before <paramref name="today"/>, in name order.</summary>
    public static IReadOnlyList<CeUnsupportedApp> Unsupported(IEnumerable<CeInstalledApp> apps, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(apps);
        return [.. apps
            .Select(app => (App: app, Entry: Entries.FirstOrDefault(entry => entry.EndOfSupport < today && entry.Matches(app))))
            .Where(match => match.Entry is not null)
            .Select(match => new CeUnsupportedApp(match.App, match.Entry!))
            .OrderBy(match => match.App.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public static string DateText(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

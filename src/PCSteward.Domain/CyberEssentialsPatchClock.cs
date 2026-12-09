using System.Globalization;
using System.Text.RegularExpressions;

namespace PCSteward.Domain;

/// <summary>
/// FR-CE-04: an app update that is still waiting, with when PC Steward first saw it. <see cref="FirstSeenUtc"/> is the first
/// successful check that offered an update for the package, kept while any update stays waiting, so a newer release never resets
/// the clock on an older unpatched one. <see cref="ReleasedOn"/> (FR-CE-04a) is the release date the WinGet source gives for the
/// version first seen, where it gives one.
/// </summary>
public sealed record CeOutstandingUpdate(string SourceId, string PackageId, string Name, string? InstalledVersion, string AvailableVersion, DateTimeOffset FirstSeenUtc, DateOnly? ReleasedOn = null)
{
    /// <summary>
    /// Whether the owner pinned, ignored or skipped this app's update in PC Steward. It never takes the update off the clock: a
    /// held update still counts for Cyber Essentials, and the page and report say who held it.
    /// </summary>
    public CeOwnerHold Hold { get; init; }

    /// <summary>
    /// When the 14 days start: the start (UTC) of the release date if it is known, otherwise first seen. A release date can only
    /// bring the deadline forward (the earlier of the two is used), so a wrong date never gives the owner more time.
    /// </summary>
    public DateTimeOffset ClockStartUtc => CeReleaseDates.Usable(ReleasedOn, FirstSeenUtc) is { } released &&
        new DateTimeOffset(released.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) is var start && start < FirstSeenUtc
            ? start
            : FirstSeenUtc;

    /// <summary>
    /// Whether the release date is known. Without it, first seen only says the update is at least that old, so the clock can show
    /// an update is overdue but never that it is within 14 days (<see cref="CePatchState.AgeUnknown"/>).
    /// </summary>
    public bool CountsFromRelease => CeReleaseDates.Usable(ReleasedOn, FirstSeenUtc) is not null;
}

/// <summary>FR-CE-04a: which release dates the 14-day clock may use.</summary>
public static class CeReleaseDates
{
    /// <summary>Dates before this are treated as wrong (WinGet's first release was 2020; this leaves room for older manifests).</summary>
    public static readonly DateOnly Earliest = new(2000, 1, 1);

    /// <summary>
    /// The release date if it is plausible: not before <see cref="Earliest"/> and not after the day PC Steward first saw the
    /// update (an update can't be seen before it is released, so a later date is wrong). Otherwise null: the age is unknown.
    /// </summary>
    public static DateOnly? Usable(DateOnly? releasedOn, DateTimeOffset firstSeenUtc) =>
        releasedOn is { } date && date >= Earliest && date <= DateOnly.FromDateTime(firstSeenUtc.UtcDateTime) ? date : null;
}

/// <summary>A decision the owner made in PC Steward to hold back an app's update.</summary>
public enum CeOwnerHold
{
    None,
    Pinned,
    Ignored,
    Skipped
}

/// <summary>Where a waiting update stands against the 14-day limit.</summary>
public enum CePatchState
{
    InTime,
    DueSoon,
    Overdue,
    /// <summary>FR-CE-04a: no release date and first seen within 14 days, so it may already be overdue. The owner confirms it.</summary>
    AgeUnknown
}

/// <summary>
/// FR-CE-04 (ADR-036 amendment 1): Cyber Essentials' 14-day rule for app updates. The scheme requires high-risk and critical
/// updates within 14 days of release and treats an update whose maker gives no severity as critical; WinGet gives no severity, so
/// every waiting update is held to 14 days. The clock counts from the release date WinGet gives for the version first seen
/// (FR-CE-04a). Without one, first seen (never before release) can prove an update overdue but not in time: it is
/// <see cref="CePatchState.AgeUnknown"/>, for the owner to confirm.
/// </summary>
public static class CePatchClock
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(14);

    /// <summary>An update with this little time or less left is due soon.</summary>
    public static readonly TimeSpan DueSoonWithin = TimeSpan.FromDays(3);

    /// <summary>FR-CE-04b: "no app updates waiting" counts only when the update sources checked within this long.</summary>
    public static readonly TimeSpan CheckFreshFor = TimeSpan.FromDays(3);

    public static DateTimeOffset Deadline(CeOutstandingUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return update.ClockStartUtc + Window;
    }

    /// <summary>Whole days left before the deadline (0 on its last day), or negative days past it.</summary>
    public static int DaysLeft(CeOutstandingUpdate update, DateTimeOffset nowUtc) =>
        (int)Math.Floor((Deadline(update) - nowUtc).TotalDays);

    public static CePatchState State(CeOutstandingUpdate update, DateTimeOffset nowUtc)
    {
        TimeSpan left = Deadline(update) - nowUtc;
        return left < TimeSpan.Zero ? CePatchState.Overdue
            : !update.CountsFromRelease ? CePatchState.AgeUnknown
            : left <= DueSoonWithin ? CePatchState.DueSoon : CePatchState.InTime;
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

/// <summary>
/// One installed app as the latest scan listed it. <see cref="NoUpdateSource"/>: no update source identifies it, so PC Steward
/// can't tell whether an update is waiting for it.
/// </summary>
public sealed record CeInstalledApp(string Name, string? Version, bool NoUpdateSource = false)
{
    /// <summary>FR-CE-10: where PC Steward found it. Apps from the main inventory are <see cref="CeAppOrigin.ThisAccount"/>.</summary>
    public CeAppOrigin Origin { get; init; }

    /// <summary>FR-CE-10: the other account's name, or the program's path under the folder searched; null for this account's apps.</summary>
    public string? Where { get; init; }

    /// <summary>FR-AIV-10: the app's key in the inventory, so an AI page-check finding can be shown beside it; null when it has none.</summary>
    public string? StableProductKey { get; init; }
}

/// <summary>FR-CE-10: where an installed app was found.</summary>
public enum CeAppOrigin
{
    /// <summary>Installed for everyone, or for the account that ran the check (the main inventory).</summary>
    ThisAccount,
    /// <summary>Installed only for another account on this PC.</summary>
    OtherAccount,
    /// <summary>A program in a searched folder that no installer registered (a portable app).</summary>
    Portable
}

/// <summary>FR-CE-10: whether another account's apps could be read.</summary>
public enum CeAccountAppsRead
{
    Read,
    /// <summary>The account isn't signed in, so Windows hasn't loaded its settings.</summary>
    SignedOut,
    /// <summary>The account is signed in, but Windows only lets that account or an elevated administrator read its settings.</summary>
    NoAccess
}

/// <summary>FR-CE-10: an account, other than the one that ran the check, that has signed in to this PC.</summary>
public sealed record CeOtherAccount(string Name, CeAccountAppsRead Read);

/// <summary>
/// FR-CE-10: how far the app inventory reached beyond the main scan: every other account that has signed in to this PC and
/// whether its apps were read, and the folders searched for portable programs.
/// </summary>
public sealed record CeAppCoverage(IReadOnlyList<CeOtherAccount> OtherAccounts, IReadOnlyList<string> PortableFolders, bool PortableSearchStopped)
{
    /// <summary>The other accounts whose apps couldn't be read, by name, in order.</summary>
    public string[] UnreadAccounts =>
        [.. OtherAccounts.Where(account => account.Read != CeAccountAppsRead.Read).Select(account => account.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
}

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

    /// <summary>Oracle JDK, Eclipse Temurin, Azul Zulu and Microsoft's OpenJDK, followed by the feature release number.</summary>
    private const string Jdk = @"^(Java\(TM\) SE Development Kit|Java SE Development Kit|Eclipse Temurin (JDK|JRE)( with Hotspot)?|Zulu|Azul Zulu|Microsoft Build of OpenJDK|OpenJDK)\b[^0-9]*\b(?=[0-9])(?:jdk-?)?";

    private const string Office = @"^Microsoft (Office|Visio|Project)\b.*\b";

    private const string DotNet = @"^Microsoft (\.NET(?! Framework)|Windows Desktop|ASP\.NET Core)\b.*?\b";

    public static IReadOnlyList<CeEndOfLifeEntry> Entries { get; } =
    [
        new("Adobe Flash Player", @"^Adobe Flash Player\b", null, new(2020, 12, 31)),
        new("Microsoft Silverlight", @"^Microsoft Silverlight\b", null, new(2021, 10, 12)),
        new("QuickTime for Windows", @"^QuickTime\b", null, new(2016, 4, 14)),
        new("Java 6", @"^Java(\(TM\))? 6 Update\b", null, new(2018, 12, 31)),
        new("Java 7", @"^Java(\(TM\))? 7 Update\b", null, new(2022, 7, 19)),
        // Short-term (non-LTS) Java releases get six months of updates, until the next release ships (Oracle Java SE roadmap).
        new("Java 22 (short-term)", Jdk + "22(?![0-9])", null, new(2024, 9, 17)),
        new("Java 23 (short-term)", Jdk + "23(?![0-9])", null, new(2025, 3, 18)),
        new("Java 24 (short-term)", Jdk + "24(?![0-9])", null, new(2025, 9, 16)),
        new("Java 26 (short-term)", Jdk + "26(?![0-9])", null, new(2026, 9, 15)),
        new("Python 2.7", @"^Python 2\.\d", null, new(2020, 1, 1)),
        new("Python 3.8", @"^Python 3\.8\.", null, new(2024, 10, 7)),
        new("Python 3.9", @"^Python 3\.9\.", null, new(2025, 10, 31)),
        new("Python 3.10", @"^Python 3\.10\.", null, new(2026, 10, 1)),
        new("Node.js 16", @"^Node\.js$", @"^16\.", new(2023, 9, 11)),
        new("Node.js 18", @"^Node\.js$", @"^18\.", new(2025, 4, 30)),
        new("Node.js 20", @"^Node\.js$", @"^20\.", new(2026, 4, 30)),
        // Odd-numbered Node.js lines never become LTS; each ends on 1 June after it ships.
        new("Node.js 17", @"^Node\.js$", @"^17\.", new(2022, 6, 1)),
        new("Node.js 19", @"^Node\.js$", @"^19\.", new(2023, 6, 1)),
        new("Node.js 21", @"^Node\.js$", @"^21\.", new(2024, 6, 1)),
        new("Node.js 23", @"^Node\.js$", @"^23\.", new(2025, 6, 1)),
        new("Node.js 25", @"^Node\.js$", @"^25\.", new(2026, 6, 1)),
        // Office, Visio and Project share each version's end date; Office LTSC 2021 ended with Office 2021 (Microsoft lifecycle).
        new("Microsoft Office 2010", Office + "2010" + @"\b", null, new(2020, 10, 13)),
        new("Microsoft Office 2013", Office + "2013" + @"\b", null, new(2023, 4, 11)),
        new("Microsoft Office 2016", Office + "2016" + @"\b", null, new(2025, 10, 14)),
        new("Microsoft Office 2019", Office + "2019" + @"\b", null, new(2025, 10, 14)),
        new("Microsoft Office 2021", Office + "2021" + @"\b", null, new(2026, 10, 13)),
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

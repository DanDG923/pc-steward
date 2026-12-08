using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>FR-CE-10: what the extra app search found: other accounts' apps, portable programs, and how far it reached.</summary>
public sealed record CeAppCoverageRead(IReadOnlyList<CeInstalledApp> Apps, CeAppCoverage Coverage);

/// <summary>
/// FR-CE-10: reads apps the main inventory doesn't: apps installed only for other accounts that have signed in to this PC, and
/// portable programs in a few well-known folders. Read only: nothing is run, changed or sent anywhere.
/// </summary>
public interface ICeAppCoverageSource
{
    Task<CeAppCoverageRead> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>FR-CE-10: one portable program as found on disk, before it becomes an app.</summary>
public sealed record CePortableFile(string RelativePath, string? ProductName, string? FileDescription, string? ProductVersion, string? FileVersion);

/// <summary>
/// FR-CE-10: the rules for the portable program search, kept apart from the file system so they can be tested. A program in a
/// folder that has an uninstaller was installed (the main inventory lists it); installers and updaters in Downloads aren't
/// programs anyone runs day to day, so they are left out by name.
/// </summary>
public static partial class CePortablePrograms
{
    /// <summary>How deep under each folder the search goes.</summary>
    public const int MaximumDepth = 3;
    /// <summary>The most files and folders looked at across every folder; past this the search stops and says so.</summary>
    public const int MaximumEntries = 20_000;
    /// <summary>The most programs whose version is read.</summary>
    public const int MaximumPrograms = 400;
    /// <summary>The longest the search may take.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);
    private const int MaximumTextLength = 200;

    /// <summary>Folders never searched: they hold code and packages, not programs a person runs.</summary>
    public static bool SkipFolder(string folderName) =>
        folderName.StartsWith('.') || folderName.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || folderName.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase);

    /// <summary>An uninstaller in a folder means an installer put the folder there.</summary>
    public static bool IsUninstaller(string fileName) => UninstallerName().IsMatch(fileName);

    /// <summary>Setup programs, installers, updaters and redistributable packages, by file name or description.</summary>
    public static bool IsInstaller(string fileName, string? fileDescription) =>
        InstallerName().IsMatch(fileName) || (fileDescription is not null && InstallerDescription().IsMatch(fileDescription));

    /// <summary>The app a portable program is, or null when it is an installer.</summary>
    public static CeInstalledApp? Describe(CePortableFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        string fileName = FileName(file.RelativePath);
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || IsUninstaller(fileName) || IsInstaller(fileName, file.FileDescription)) return null;
        string name = Clean(file.ProductName) ?? Clean(file.FileDescription) ?? Clean(fileName[..^4]) ?? fileName;
        string? version = Version(file.ProductVersion) ?? Version(file.FileVersion);
        return new(name, version, NoUpdateSource: true) { Origin = CeAppOrigin.Portable, Where = Clean(file.RelativePath) };
    }

    /// <summary>
    /// The main inventory, then each other account's apps once per account, then each portable program once by name and
    /// version, leaving out one the main inventory already lists at that version.
    /// </summary>
    public static IReadOnlyList<CeInstalledApp> Merge(IReadOnlyList<CeInstalledApp>? inventory, CeAppCoverageRead? extra)
    {
        if (extra is null) return inventory ?? [];
        HashSet<string> listed = new(inventory?.Select(Key) ?? [], StringComparer.OrdinalIgnoreCase);
        HashSet<string> added = new(StringComparer.OrdinalIgnoreCase);
        List<CeInstalledApp> merged = [.. inventory ?? []];
        foreach (CeInstalledApp app in extra.Apps)
        {
            bool portable = app.Origin == CeAppOrigin.Portable;
            if (portable && listed.Contains(Key(app))) continue;
            if (added.Add(Key(app) + "|" + app.Origin + "|" + (portable ? string.Empty : app.Where))) merged.Add(app);
        }
        return merged;
    }

    private static string Key(CeInstalledApp app) => app.Name + "|" + app.Version;

    private static string FileName(string path)
    {
        int slash = path.LastIndexOfAny(['\\', '/']);
        return slash < 0 ? path : path[(slash + 1)..];
    }

    /// <summary>Old-style "1, 2, 3, 4" versions become "1.2.3.4"; anything not shaped like a version is dropped.</summary>
    private static string? Version(string? text)
    {
        string? clean = Clean(text);
        if (clean is null) return null;
        clean = CommaVersion().Replace(clean, ".");
        return VersionShape().IsMatch(clean) ? clean : null;
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        StringBuilder clean = new(Math.Min(text.Length, MaximumTextLength));
        foreach (char c in text.Trim())
        {
            if (clean.Length == MaximumTextLength) break;
            if (!char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format) clean.Append(c);
        }
        string result = clean.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    [GeneratedRegex(@"\A(unins\d*|uninst(all)?[^\\/]*)\.exe\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex UninstallerName();

    [GeneratedRegex(@"(setup|install|unins|updat|bootstrap|redist|downloader|[-_ ]web\.exe\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex InstallerName();

    [GeneratedRegex(@"\b(setup|installer|install(ation)? (wizard|program)|uninstall(er)?|updater|bootstrapper|self-extracting)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex InstallerDescription();

    [GeneratedRegex(@"\s*,\s*", RegexOptions.CultureInvariant, 100)]
    private static partial Regex CommaVersion();

    [GeneratedRegex(@"\A[0-9]+(\.[0-9]+){0,3}([-+ ][0-9A-Za-z.+-]{1,40})?\z", RegexOptions.CultureInvariant, 100)]
    private static partial Regex VersionShape();
}

/// <summary>FR-CE-10: plain words for where the app search looked.</summary>
public static class CeAppCoverageText
{
    public static string Account(CeOtherAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.Read switch
        {
            CeAccountAppsRead.Read => $"Apps installed only for {account.Name}.",
            CeAccountAppsRead.SignedOut => $"Not read: apps installed only for {account.Name}, who isn't signed in.",
            _ => $"Not read: apps installed only for {account.Name}. Windows lets only that account, or an administrator, read them."
        };
    }

    public static string PortableFolders(CeAppCoverage coverage)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        if (coverage.PortableFolders.Count == 0) return "Portable programs: none of the folders PC Steward searches is on this PC.";
        string folders = string.Join(", ", coverage.PortableFolders);
        return coverage.PortableSearchStopped
            ? $"Portable programs in {folders}, up to {CePortablePrograms.MaximumDepth} folders deep. The search stopped at its limit before it finished, so some may be missing."
            : $"Portable programs in {folders}, up to {CePortablePrograms.MaximumDepth} folders deep.";
    }
}

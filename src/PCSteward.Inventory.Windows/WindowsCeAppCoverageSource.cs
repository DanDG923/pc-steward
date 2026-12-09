using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Inventory.Windows;

/// <summary>
/// FR-CE-10: the app search beyond the main inventory, for the Cyber Essentials check. It reads, and never changes:
/// <list type="bullet">
/// <item>the list of accounts that have signed in to this PC (the machine's profile list), and for each other account the apps
/// registered only for it, when Windows lets this account read them. Windows loads an account's settings only while it is
/// signed in and lets only that account or an elevated administrator read them, so an account that can't be read is named,
/// never skipped.</item>
/// <item>programs (.exe files) in the current account's Desktop and Downloads, the public desktop, and the usual portable app
/// folders, by their version resources. Nothing is run, and files kept only online (such as OneDrive files not on this PC) are
/// skipped so reading them doesn't download them.</item>
/// </list>
/// </summary>
public sealed partial class WindowsCeAppCoverageSource : ICeAppCoverageSource
{
    private const string ProfileListPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Files kept only online, links and system files: never opened.</summary>
    private const FileAttributes SkippedAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.System
        | (FileAttributes)0x00040000 /* RECALL_ON_OPEN */ | (FileAttributes)0x00400000 /* RECALL_ON_DATA_ACCESS */;

    public Task<CeAppCoverageRead> ReadAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        List<CeInstalledApp> apps = [];
        List<CeOtherAccount> accounts = ReadOtherAccounts(apps, cancellationToken);
        (List<string> folders, bool stopped) = SearchPortablePrograms(apps, cancellationToken);
        return new CeAppCoverageRead(apps, new CeAppCoverage(accounts, folders, stopped));
    }, cancellationToken);

    private static List<CeOtherAccount> ReadOtherAccounts(List<CeInstalledApp> apps, CancellationToken cancellationToken)
    {
        List<CeOtherAccount> accounts = [];
        string? currentSid;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) currentSid = identity.User?.Value;
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? profiles = machine.OpenSubKey(ProfileListPath, writable: false);
        if (profiles is null) return accounts;
        foreach (string sid in profiles.GetSubKeyNames())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Real people's accounts only (local or domain users); the system, service and app container profiles are left out.
            if (!UserSid().IsMatch(sid) || string.Equals(sid, currentSid, StringComparison.OrdinalIgnoreCase)) continue;
            string name = AccountName(profiles, sid);
            accounts.Add(new CeOtherAccount(name, ReadAccountApps(sid, name, apps)));
        }
        return accounts;
    }

    private static string AccountName(RegistryKey profiles, string sid)
    {
        try
        {
            string translated = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
            int slash = translated.LastIndexOf('\\');
            return slash < 0 ? translated : translated[(slash + 1)..];
        }
        catch (Exception exception) when (exception is IdentityNotMappedException or SystemException)
        {
            using RegistryKey? profile = profiles.OpenSubKey(sid, writable: false);
            string? path = profile?.GetValue("ProfileImagePath") as string;
            return string.IsNullOrWhiteSpace(path) ? sid : Path.GetFileName(path.TrimEnd('\\'));
        }
    }

    private static CeAccountAppsRead ReadAccountApps(string sid, string account, List<CeInstalledApp> apps)
    {
        try
        {
            using RegistryKey users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
            using RegistryKey? hive = users.OpenSubKey(sid, writable: false);
            if (hive is null) return CeAccountAppsRead.SignedOut;
            using RegistryKey? uninstall = hive.OpenSubKey(UninstallPath, writable: false);
            if (uninstall is null) return CeAccountAppsRead.Read;
            int read = 0;
            foreach (string keyName in uninstall.GetSubKeyNames())
            {
                if (++read > RegistryInventoryProvider.MaximumEntriesPerView) break;
                if (ReadAccountApp(uninstall, keyName, account) is { } app) apps.Add(app);
            }
            return CeAccountAppsRead.Read;
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            return CeAccountAppsRead.NoAccess;
        }
    }

    private static CeInstalledApp? ReadAccountApp(RegistryKey uninstall, string keyName, string account)
    {
        try
        {
            using RegistryKey? entry = uninstall.OpenSubKey(keyName, writable: false);
            if (entry is null || entry.GetValue("SystemComponent") is int hidden && hidden == 1) return null;
            if (entry.GetValue("DisplayName") is not string displayName || string.IsNullOrWhiteSpace(displayName)) return null;
            string? version = entry.GetValue("DisplayVersion") as string;
            return new CeInstalledApp(Trim(displayName), string.IsNullOrWhiteSpace(version) ? null : Trim(version), NoUpdateSource: true)
                { Origin = CeAppOrigin.OtherAccount, Where = account };
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static (List<string> Folders, bool Stopped) SearchPortablePrograms(List<CeInstalledApp> apps, CancellationToken cancellationToken)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        (string Label, string Path)[] roots =
        [
            ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            ("Downloads", Path.Combine(profile, "Downloads")),
            ("Public desktop", Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)),
            ("PortableApps", Path.Combine(profile, "PortableApps")),
            (Path.Combine(systemDrive, "PortableApps"), Path.Combine(systemDrive, "PortableApps")),
            (Path.Combine(systemDrive, "Tools"), Path.Combine(systemDrive, "Tools")),
        ];
        Search search = new(Stopwatch.StartNew(), cancellationToken);
        List<string> searched = [];
        foreach ((string label, string root) in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            searched.Add(label);
            Walk(root, label, 0, search, apps);
            if (search.Stopped) break;
        }
        return (searched, search.Stopped);
    }

    private sealed class Search(Stopwatch clock, CancellationToken cancellationToken)
    {
        public int Entries;
        public int Programs;
        public bool Stopped;
        public bool OverBudget()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Entries > CePortablePrograms.MaximumEntries || Programs > CePortablePrograms.MaximumPrograms || clock.Elapsed > CePortablePrograms.Budget) Stopped = true;
            return Stopped;
        }
    }

    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = SkippedAttributes,
        ReturnSpecialDirectories = false,
    };

    private static void Walk(string folder, string relative, int depth, Search search, List<CeInstalledApp> apps)
    {
        string[] programs;
        string[] subfolders;
        try
        {
            programs = [.. new DirectoryInfo(folder).EnumerateFiles("*.exe", OneLevel).Select(file => file.Name)];
            subfolders = depth >= CePortablePrograms.MaximumDepth ? [] : [.. new DirectoryInfo(folder).EnumerateDirectories("*", OneLevel).Select(directory => directory.Name)];
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or SecurityException)
        {
            return;
        }
        search.Entries += programs.Length + subfolders.Length;
        // A folder with an uninstaller was put there by an installer, so the main inventory lists it.
        if (programs.Any(CePortablePrograms.IsUninstaller)) return;
        foreach (string program in programs)
        {
            if (search.OverBudget()) return;
            search.Programs++;
            if (ReadProgram(Path.Combine(folder, program), relative + "\\" + program) is { } app) apps.Add(app);
        }
        foreach (string subfolder in subfolders)
        {
            if (search.OverBudget()) return;
            if (CePortablePrograms.SkipFolder(subfolder)) continue;
            Walk(Path.Combine(folder, subfolder), relative + "\\" + subfolder, depth + 1, search, apps);
        }
    }

    /// <summary>Reads the program's version resources only; the program is never run.</summary>
    private static CeInstalledApp? ReadProgram(string path, string relative)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            return CePortablePrograms.Describe(new CePortableFile(relative, info.ProductName, info.FileDescription, info.ProductVersion, info.FileVersion));
        }
        catch (Exception exception) when (exception is FileNotFoundException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            return null;
        }
    }

    private static string Trim(string text) => text.Trim()[..Math.Min(text.Trim().Length, 1024)];

    [GeneratedRegex(@"\AS-1-5-21-[0-9]+-[0-9]+-[0-9]+-[0-9]+\z", RegexOptions.CultureInvariant, 100)]
    private static partial Regex UserSid();
}

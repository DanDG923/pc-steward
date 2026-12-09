using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Security.Principal;
using Microsoft.Win32;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Readiness.Windows;

/// <summary>
/// FR-CE-01 (ADR-036): reads this PC's settings for the Cyber Essentials readiness check, unelevated and read only. Each group is
/// read on its own; a group that throws or times out is left null and shows as "not read", never as a pass. It opens registry keys
/// read-only, reads the Windows Firewall policy object's get-properties, runs two fixed WMI queries (Security Center products and
/// local accounts) and reads the account lockout threshold. FR-CE-07 adds Windows Update's own last search, history and policy
/// (<see cref="WindowsUpdatePatchReader"/>). It never writes a setting, calls a WMI method, starts a process or uses the network.
/// </summary>
public sealed class WindowsCeDeviceFactsSource : ICeDeviceFactsSource
{
    /// <summary>The longest the whole read may take; anything still running after it is reported as not read.</summary>
    public static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(20);

    public async Task<CeDeviceFacts> ReadAsync(CancellationToken cancellationToken)
    {
        // WMI and the firewall object are synchronous COM calls with no timeout of their own, so the read runs off the caller's
        // thread and is abandoned, not awaited, if it runs out of time.
        // FR-CE-07: Windows Update's view is read alongside, on its own thread and with its own limit.
        Task<CeWindowsPatchFacts?> patches = WindowsUpdatePatchReader.ReadAsync(cancellationToken);
        Task<CeDeviceFacts> read = Task.Run(Read, CancellationToken.None);
        Task finished = await Task.WhenAny(read, Task.Delay(ReadLimit, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        CeDeviceFacts facts = finished == read ? await read.ConfigureAwait(false) : new CeDeviceFacts();
        return facts with { WindowsPatches = await patches.ConfigureAwait(false) };
    }

    private static CeDeviceFacts Read()
    {
        string? currentSid = Try(() => WindowsIdentity.GetCurrent().User?.Value);
        return new()
        {
            Firewall = Try(ReadFirewall),
            AutoPlay = Try(ReadAutoPlay),
            LocalAccounts = Try(() => ReadLocalAccounts(currentSid)),
            LockoutThreshold = Try(LockoutPolicy.ReadThreshold),
            Lockout = Try(LockoutPolicy.Read),
            Management = Try(ReadManagement),
            Unlock = Try(ReadUnlock),
            Windows = Try(ReadWindows),
            WindowsUpdate = Try(ReadWindowsUpdate),
            UserAccess = Try(ReadUserAccess),
            Antimalware = Try(() => SecurityCenter.Products("AntiVirusProduct")),
            SmartScreen = Try(ReadSmartScreen)
        };
    }

    private static T? Try<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        // A group that can't be read for any reason is "not read"; it never stops the other groups or fails the page.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static int? Try(Func<int?> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // ---- Firewalls -------------------------------------------------------------------------------------------------------------

    private const string FirewallPolicyProgId = "HNetCfg.FwPolicy2";

    /// <summary>NET_FW_PROFILE_TYPE2: domain, private and public, with the names Windows Security uses.</summary>
    private static readonly (int Type, string Name)[] FirewallProfiles = [(1, "Domain"), (2, "Private"), (4, "Public")];

    /// <summary>
    /// The effective policy (local settings merged with Group Policy) from <c>INetFwPolicy2</c>: only the <c>FirewallEnabled</c> and
    /// <c>DefaultInboundAction</c> get-properties are read, through late binding with <see cref="BindingFlags.GetProperty"/>.
    /// </summary>
    private static CeFirewallFacts? ReadFirewall()
    {
        Type? type = Type.GetTypeFromProgID(FirewallPolicyProgId, throwOnError: false);
        if (type is null) return null;
        object? policy = null;
        try
        {
            policy = Activator.CreateInstance(type);
            if (policy is null) return null;
            List<CeFirewallProfile> profiles = [];
            foreach ((int profileType, string name) in FirewallProfiles)
            {
                bool? enabled = ReadFirewallProperty(type, policy, "FirewallEnabled", profileType) is bool on ? on : null;
                // NET_FW_ACTION: 0 is block, 1 is allow.
                bool? blocks = ReadFirewallProperty(type, policy, "DefaultInboundAction", profileType) is int action and (0 or 1) ? action == 0 : null;
                profiles.Add(new(name, enabled, blocks));
            }

            return new(profiles, Try(() => SecurityCenter.Products("FirewallProduct")) is { } others ? [.. others.Where(product => product.Enabled).Select(product => product.Name)] : null);
        }
        finally
        {
            ComObjects.Release(policy);
        }
    }

    private static object? ReadFirewallProperty(Type type, object policy, string name, int profileType)
    {
        try
        {
            return type.InvokeMember(name, BindingFlags.GetProperty, null, policy, [profileType], CultureInfo.InvariantCulture);
        }
        catch (TargetInvocationException)
        {
            return null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    // ---- Secure configuration --------------------------------------------------------------------------------------------------

    private const string ExplorerPolicies = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    private static CeAutoPlayFacts ReadAutoPlay() => new(
        RegistryValues.Dword(RegistryHive.LocalMachine, ExplorerPolicies, "NoDriveTypeAutoRun"),
        RegistryValues.Dword(RegistryHive.CurrentUser, ExplorerPolicies, "NoDriveTypeAutoRun"),
        RegistryValues.Dword(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers", "DisableAutoplay"));

    private static List<CeLocalAccount>? ReadLocalAccounts(string? currentSid)
    {
        List<Dictionary<string, object?>>? rows = Wmi.Query(@"root\cimv2", "SELECT Name, SID, Disabled FROM Win32_UserAccount WHERE LocalAccount = TRUE", ["Name", "SID", "Disabled"]);
        if (rows is null) return null;
        List<CeLocalAccount> accounts = [];
        foreach (Dictionary<string, object?> row in rows)
        {
            if (row["Name"] is not string name || row["SID"] is not string sid) continue;
            int dash = sid.LastIndexOf('-');
            if (dash < 0 || !long.TryParse(sid.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long rid)) continue;
            bool enabled = row["Disabled"] is not true;
            accounts.Add(new(name, rid, enabled, string.Equals(sid, currentSid, StringComparison.OrdinalIgnoreCase)));
        }

        return accounts;
    }

    /// <summary>
    /// ADR-037 review item 5: whether an organisation manages this PC, from reads any account can make: the domain join
    /// (<c>NetGetJoinInformation</c>), a Microsoft Entra ID join (a certificate under <c>CloudDomainJoin\JoinInfo</c>), and an
    /// active device management enrollment (an <c>Enrollments</c> entry that is enrolled, with a provider and a user).
    /// </summary>
    private static CeManagementFacts ReadManagement()
    {
        LockoutPolicy.DomainJoin? join = Try(LockoutPolicy.ReadDomainJoin);
        string[]? entra = RegistryValues.SubKeyNames(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");
        const string enrollments = @"SOFTWARE\Microsoft\Enrollments";
        bool? managed = RegistryValues.SubKeyNames(RegistryHive.LocalMachine, enrollments) is { } entries
            ? entries.Where(entry => Guid.TryParse(entry, out _)).Any(entry =>
                RegistryValues.Dword(RegistryHive.LocalMachine, enrollments + "\\" + entry, "EnrollmentState") == 1 &&
                !string.IsNullOrWhiteSpace(RegistryValues.Text(RegistryHive.LocalMachine, enrollments + "\\" + entry, "ProviderID")) &&
                !string.IsNullOrWhiteSpace(RegistryValues.Text(RegistryHive.LocalMachine, enrollments + "\\" + entry, "UPN")))
            : null;
        return new(join?.Joined, entra is null ? null : entra.Length > 0, managed, join?.Name);
    }

    // ---- Security update management ---------------------------------------------------------------------------------------------

    private static CeWindowsFacts? ReadWindows()
    {
        const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        string? buildText = RegistryValues.Text(RegistryHive.LocalMachine, key, "CurrentBuildNumber");
        if (!int.TryParse(buildText, NumberStyles.None, CultureInfo.InvariantCulture, out int build)) return null;
        return new(build, RegistryValues.Text(RegistryHive.LocalMachine, key, "EditionID"), RegistryValues.Text(RegistryHive.LocalMachine, key, "DisplayVersion"));
    }

    /// <summary>The pause of all updates (Settings' "Pause updates") and the pause of quality updates (policy or Settings).</summary>
    private static readonly string[] PauseValues = ["PauseUpdatesExpiryTime", "PauseQualityUpdatesEndTime"];

    /// <summary>
    /// FR-CE-09: the Windows Hello PIN minimum set by policy (Group Policy's PIN Complexity) and the local password policy's
    /// minimum length. The password minimum must be read for the check to count as read.
    /// </summary>
    private static CeUnlockFacts? ReadUnlock()
    {
        int? pin = RegistryValues.Dword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\PassportForWork\PINComplexity", "MinimumPINLength");
        return LockoutPolicy.ReadMinimumPasswordLength() is { } password ? new(pin is > 0 ? pin : null, password) : null;
    }

    private static CeWindowsUpdateFacts ReadWindowsUpdate()
    {
        bool disabled = RegistryValues.Dword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate") == 1;
        const string settings = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
        DateTimeOffset? paused = PauseValues
            .Select(name => RegistryValues.Text(RegistryHive.LocalMachine, settings, name))
            .Select(text => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at) ? at : (DateTimeOffset?)null)
            .Max();
        return new(disabled, paused);
    }

    // ---- User access control ----------------------------------------------------------------------------------------------------

    private const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>
    /// The signed-in account counts as an administrator when its token has the Administrators group, whether enabled (elevated or
    /// UAC off) or deny-only (an administrator that UAC is keeping unelevated).
    /// </summary>
    private static CeUserAccessFacts ReadUserAccess()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        bool administrator = identity.Groups?.Any(group => group.Value == AdministratorsSid) == true
            || identity.Claims.Any(claim => claim.Type == ClaimTypes.DenyOnlySid && claim.Value == AdministratorsSid);
        const string system = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        return new(administrator, RegistryValues.Dword(RegistryHive.LocalMachine, system, "EnableLUA"), RegistryValues.Dword(RegistryHive.LocalMachine, system, "ConsentPromptBehaviorAdmin"));
    }

    // ---- Malware protection -----------------------------------------------------------------------------------------------------

    private static CeSmartScreenFacts ReadSmartScreen()
    {
        const string edge = @"SOFTWARE\Policies\Microsoft\Edge";
        return new(
            RegistryValues.Dword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen"),
            RegistryValues.Dword(RegistryHive.LocalMachine, edge, "SmartScreenEnabled") ?? RegistryValues.Dword(RegistryHive.CurrentUser, edge, "SmartScreenEnabled"));
    }
}

/// <summary>Windows Security Center's product list (<c>root\SecurityCenter2</c>): names and the documented-by-use state bits.</summary>
internal static class SecurityCenter
{
    /// <summary>
    /// <c>productState</c>'s second byte is 0x10 or 0x11 when the product is on; its low byte is 0x00 when its definitions are up to
    /// date and 0x10 when they are out of date.
    /// </summary>
    internal static CeAntimalwareProduct Decode(string name, long state) => new(name, (state & 0x1000) != 0, (state & 0x10) == 0);

    internal static List<CeAntimalwareProduct>? Products(string className)
    {
        if (className is not ("AntiVirusProduct" or "FirewallProduct")) throw new ArgumentOutOfRangeException(nameof(className));
        List<Dictionary<string, object?>>? rows = Wmi.Query(@"root\SecurityCenter2", $"SELECT displayName, productState FROM {className}", ["displayName", "productState"]);
        if (rows is null) return null;
        return [.. rows
            .Where(row => row["displayName"] is string)
            .Select(row => Decode((string)row["displayName"]!, row["productState"] switch { int i => i, uint u => u, long l => l, _ => 0 }))];
    }
}

/// <summary>
/// Fixed, read-only WMI queries through the scripting locator: <c>ConnectServer</c> on this PC, one <c>ExecQuery</c>, then
/// <c>Count</c>, <c>ItemIndex</c> and the named properties' values. No method is executed and nothing is written.
/// </summary>
internal static class Wmi
{
    private const string LocatorProgId = "WbemScripting.SWbemLocator";

    internal static List<Dictionary<string, object?>>? Query(string wmiNamespace, string wql, IReadOnlyList<string> properties)
    {
        Type? type = Type.GetTypeFromProgID(LocatorProgId, throwOnError: false);
        if (type is null) return null;
        object? locator = null, services = null, results = null;
        try
        {
            locator = Activator.CreateInstance(type);
            services = ((dynamic)locator!).ConnectServer(".", wmiNamespace);
            results = ((dynamic)services!).ExecQuery(wql);
            int count = (int)((dynamic)results!).Count;
            List<Dictionary<string, object?>> rows = new(Math.Min(count, 256));
            for (int index = 0; index < count && index < 256; index++)
            {
                object? item = ((dynamic)results).ItemIndex(index);
                try
                {
                    Dictionary<string, object?> row = new(StringComparer.Ordinal);
                    foreach (string property in properties) row[property] = Value(item!, property);
                    rows.Add(row);
                }
                finally
                {
                    ComObjects.Release(item);
                }
            }

            return rows;
        }
        finally
        {
            ComObjects.Release(results);
            ComObjects.Release(services);
            ComObjects.Release(locator);
        }
    }

    private static object? Value(object item, string property)
    {
        object? properties = ((dynamic)item).Properties_;
        object? value = null;
        try
        {
            value = ((dynamic)properties!).Item(property);
            return (object?)((dynamic)value!).Value;
        }
        finally
        {
            ComObjects.Release(value);
            ComObjects.Release(properties);
        }
    }
}

/// <summary>Registry values read from keys opened read-only in the 64-bit view. Null means the value isn't set.</summary>
internal static class RegistryValues
{
    internal static int? Dword(RegistryHive hive, string path, string name) => Read(hive, path, name) switch
    {
        int value => value,
        _ => null
    };

    internal static string? Text(RegistryHive hive, string path, string name) => Read(hive, path, name) as string;

    /// <summary>The names of a key's subkeys; an empty list when the key isn't there, null when it couldn't be read.</summary>
    internal static string[]? SubKeyNames(RegistryHive hive, string path)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using RegistryKey? key = Open(root, path);
            return key?.GetSubKeyNames() ?? [];
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static object? Read(RegistryHive hive, string path, string name)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using RegistryKey? key = Open(root, path);
        return key?.GetValue(name);
    }

    private static RegistryKey? Open(RegistryKey root, string path) => root.OpenSubKey(path, writable: false);
}

/// <summary>The account lockout threshold from <c>NetUserModalsGet</c> level 3 on this PC.</summary>
internal static class LockoutPolicy
{
    private const int Success = 0;
    private const int ThresholdOffset = 8; // USER_MODALS_INFO_3: lockout_duration, lockout_observation_window, lockout_threshold.

    /// <summary>USER_MODALS_INFO_0: usrmod0_min_passwd_len is the first field.</summary>
    internal static int? ReadMinimumPasswordLength()
    {
        if (NetUserModalsGet(null, 0, out IntPtr buffer) != Success || buffer == IntPtr.Zero) return null;
        try
        {
            return Marshal.ReadInt32(buffer, 0);
        }
        finally
        {
            _ = NetApiBufferFree(buffer);
        }
    }

    /// <summary>ADR-037 review item 6: the whole <c>USER_MODALS_INFO_3</c> the lockout fix reads (seconds, seconds, attempts).</summary>
    internal static CeLockoutPolicy? Read()
    {
        if (NetUserModalsGet(null, 3, out IntPtr buffer) != Success || buffer == IntPtr.Zero) return null;
        try
        {
            return new(unchecked((uint)Marshal.ReadInt32(buffer, 0)), unchecked((uint)Marshal.ReadInt32(buffer, 4)), unchecked((uint)Marshal.ReadInt32(buffer, ThresholdOffset)));
        }
        finally
        {
            _ = NetApiBufferFree(buffer);
        }
    }

    private const int NetSetupDomainName = 3;

    /// <summary>Whether this PC is joined to a domain, and its name. Any account can call it.</summary>
    internal static DomainJoin? ReadDomainJoin()
    {
        if (NetGetJoinInformation(null, out IntPtr name, out int status) != Success) return null;
        try
        {
            return new(status == NetSetupDomainName, status == NetSetupDomainName && name != IntPtr.Zero ? Marshal.PtrToStringUni(name) : null);
        }
        finally
        {
            if (name != IntPtr.Zero) _ = NetApiBufferFree(name);
        }
    }

    internal sealed record DomainJoin(bool Joined, string? Name);

    internal static int? ReadThreshold()
    {
        if (NetUserModalsGet(null, 3, out IntPtr buffer) != Success || buffer == IntPtr.Zero) return null;
        try
        {
            return Marshal.ReadInt32(buffer, ThresholdOffset);
        }
        finally
        {
            _ = NetApiBufferFree(buffer);
        }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetUserModalsGet(string? serverName, int level, out IntPtr buffer);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr name, out int status);
}

internal static class ComObjects
{
    internal static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }
}

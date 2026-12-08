using System.Runtime.InteropServices;
using Microsoft.Win32;
using PCSteward.Domain;

namespace PCSteward.Execution;

/// <summary>
/// FR-CE-05 (ADR-037): the Windows side of the settings fix session, running elevated. Each fix reads the setting, asks
/// <see cref="CeFixRules"/> whether and what to write, writes only that, and reads it back. Every key name, value name and call
/// is compiled here: nothing comes from the request but the fix's name. Two fixed registry keys under HKLM (64-bit view) and
/// four netapi32 calls on the local machine are the whole reach; no process is started and no file is touched.
/// </summary>
internal sealed class WindowsCeSettingsMachine : ICeSettingsMachine
{
    internal const string ExplorerPolicies = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    internal const string SystemPolicies = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    internal const string AutoRunValue = "NoDriveTypeAutoRun";
    internal const string EnableLuaValue = "EnableLUA";
    internal const string ConsentPromptValue = "ConsentPromptBehaviorAdmin";
    private const int GuestRid = 501;

    public CeFixApplyOutcome Apply(CeFixId fix)
    {
        if (!OperatingSystem.IsWindows()) return CeFixApplyOutcome.Failed;
        try
        {
            return fix switch
            {
                CeFixId.AutoPlayOff => AutoPlayOff(),
                CeFixId.GuestAccountOff => GuestAccountOff(),
                CeFixId.LockoutAtTen => LockoutAtTen(),
                CeFixId.UacOn => UacOn(),
                _ => CeFixApplyOutcome.Failed
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return CeFixApplyOutcome.Failed;
        }
    }

    private static CeFixApplyOutcome AutoPlayOff()
    {
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = machine.CreateSubKey(ExplorerPolicies, writable: true);
        if (key is null) return CeFixApplyOutcome.Failed;
        if (!TryReadDword(key, AutoRunValue, out int? current)) return CeFixApplyOutcome.Failed;
        if (CeFixRules.AutoPlayPolicy(current) is not { } value) return CeFixApplyOutcome.AlreadySet;
        key.SetValue(AutoRunValue, value, RegistryValueKind.DWord);
        return TryReadDword(key, AutoRunValue, out int? after) && after == value ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.Failed;
    }

    private static CeFixApplyOutcome UacOn()
    {
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = machine.OpenSubKey(SystemPolicies, writable: true);
        if (key is null) return CeFixApplyOutcome.Failed;
        if (!TryReadDword(key, EnableLuaValue, out int? lua) || !TryReadDword(key, ConsentPromptValue, out int? consent)) return CeFixApplyOutcome.Failed;
        if (CeFixRules.Uac(lua, consent) is not { } change) return CeFixApplyOutcome.AlreadySet;
        if (change.EnableLua is { } newLua) key.SetValue(EnableLuaValue, newLua, RegistryValueKind.DWord);
        if (change.ConsentPromptBehaviorAdmin is { } newConsent) key.SetValue(ConsentPromptValue, newConsent, RegistryValueKind.DWord);
        if (!TryReadDword(key, EnableLuaValue, out int? luaAfter) || !TryReadDword(key, ConsentPromptValue, out int? consentAfter) ||
            change.EnableLua is { } wantedLua && luaAfter != wantedLua ||
            change.ConsentPromptBehaviorAdmin is { } wantedConsent && consentAfter != wantedConsent)
            return CeFixApplyOutcome.Failed;
        return change.EnableLua is null ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.AppliedRestartNeeded;
    }

    /// <summary>A missing value reads as null; a value of another kind refuses (it is never overwritten blindly).</summary>
    private static bool TryReadDword(RegistryKey key, string name, out int? value)
    {
        value = null;
        object? raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null) return true;
        if (key.GetValueKind(name) != RegistryValueKind.DWord || raw is not int number) return false;
        value = number;
        return true;
    }

    private static CeFixApplyOutcome GuestAccountOff()
    {
        if (!TryFindGuest(out string name, out int flags)) return CeFixApplyOutcome.Failed;
        if (CeFixRules.GuestFlags(flags) is not { } newFlags) return CeFixApplyOutcome.AlreadySet;
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(buffer, newFlags);
            if (NativeMethods.NetUserSetInfo(IntPtr.Zero, name, 1008, buffer, out _) != 0) return CeFixApplyOutcome.Failed;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return TryFindGuest(out _, out int after) && (after & CeFixRules.AccountDisabledFlag) != 0 ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.Failed;
    }

    /// <summary>The local account with relative ID 501 (the Guest account, under whatever name), from <c>USER_INFO_20</c>.</summary>
    private static bool TryFindGuest(out string name, out int flags)
    {
        name = string.Empty;
        flags = 0;
        int resume = 0;
        int size = (3 * IntPtr.Size) + 8;
        int status;
        do
        {
            status = NativeMethods.NetUserEnum(IntPtr.Zero, 20, NativeMethods.FilterNormalAccount, out IntPtr buffer, NativeMethods.MaxPreferredLength,
                out int read, out _, ref resume);
            try
            {
                if (status is not (0 or NativeMethods.ErrorMoreData)) return false;
                for (int index = 0; index < read; index++)
                {
                    IntPtr entry = buffer + (index * size);
                    if (Marshal.ReadInt32(entry, (3 * IntPtr.Size) + 4) != GuestRid) continue;
                    name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(entry, 0)) ?? string.Empty;
                    flags = Marshal.ReadInt32(entry, 3 * IntPtr.Size);
                    return name.Length > 0;
                }
            }
            finally
            {
                if (buffer != IntPtr.Zero) _ = NativeMethods.NetApiBufferFree(buffer);
            }
        }
        while (status == NativeMethods.ErrorMoreData);
        return false;
    }

    private static CeFixApplyOutcome LockoutAtTen()
    {
        if (!TryReadLockout(out CeLockoutPolicy? current) || current is null) return CeFixApplyOutcome.Failed;
        if (CeFixRules.Lockout(current) is not { } wanted) return CeFixApplyOutcome.AlreadySet;
        IntPtr buffer = Marshal.AllocHGlobal(3 * sizeof(uint));
        try
        {
            Marshal.WriteInt32(buffer, 0, unchecked((int)wanted.DurationSeconds));
            Marshal.WriteInt32(buffer, 4, unchecked((int)wanted.ObservationWindowSeconds));
            Marshal.WriteInt32(buffer, 8, unchecked((int)wanted.Threshold));
            if (NativeMethods.NetUserModalsSet(IntPtr.Zero, 3, buffer, out _) != 0) return CeFixApplyOutcome.Failed;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return TryReadLockout(out CeLockoutPolicy? after) && after == wanted ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.Failed;
    }

    /// <summary><c>USER_MODALS_INFO_3</c>: duration, observation window, threshold.</summary>
    private static bool TryReadLockout(out CeLockoutPolicy? policy)
    {
        policy = null;
        if (NativeMethods.NetUserModalsGet(IntPtr.Zero, 3, out IntPtr buffer) != 0 || buffer == IntPtr.Zero) return false;
        try
        {
            policy = new(unchecked((uint)Marshal.ReadInt32(buffer, 0)), unchecked((uint)Marshal.ReadInt32(buffer, 4)), unchecked((uint)Marshal.ReadInt32(buffer, 8)));
            return true;
        }
        finally
        {
            _ = NativeMethods.NetApiBufferFree(buffer);
        }
    }

    private static class NativeMethods
    {
        internal const int FilterNormalAccount = 2;
        internal const int MaxPreferredLength = -1;
        internal const int ErrorMoreData = 234;

        [DllImport("netapi32.dll")]
        internal static extern int NetUserEnum(IntPtr serverName, int level, int filter, out IntPtr buffer, int preferredMaximumLength,
            out int entriesRead, out int totalEntries, ref int resumeHandle);

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern int NetUserSetInfo(IntPtr serverName, string userName, int level, IntPtr buffer, out int parameterError);

        [DllImport("netapi32.dll")]
        internal static extern int NetUserModalsGet(IntPtr serverName, int level, out IntPtr buffer);

        [DllImport("netapi32.dll")]
        internal static extern int NetUserModalsSet(IntPtr serverName, int level, IntPtr buffer, out int parameterError);

        [DllImport("netapi32.dll")]
        internal static extern int NetApiBufferFree(IntPtr buffer);
    }
}

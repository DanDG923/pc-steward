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

    public CeFixApplyResult Apply(CeFixId fix)
    {
        if (!OperatingSystem.IsWindows()) return new(fix, CeFixApplyOutcome.Failed);
        try
        {
            return fix switch
            {
                CeFixId.AutoPlayOff => AutoPlayOff(),
                CeFixId.GuestAccountOff => GuestAccountOff(),
                CeFixId.LockoutAtTen => LockoutAtTen(),
                CeFixId.UacOn => UacOn(),
                _ => new(fix, CeFixApplyOutcome.Failed)
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new(fix, CeFixApplyOutcome.Failed);
        }
    }

    private static CeFixApplyResult Failed(CeFixId fix, IReadOnlyList<long?>? before = null, IReadOnlyList<long?>? after = null) =>
        new(fix, CeFixApplyOutcome.Failed, before, after);

    private static CeFixApplyResult AutoPlayOff()
    {
        const CeFixId fix = CeFixId.AutoPlayOff;
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = machine.CreateSubKey(ExplorerPolicies, writable: true);
        if (key is null || !TryReadDword(key, AutoRunValue, out int? current)) return Failed(fix);
        long?[] before = [current];
        if (CeFixRules.AutoPlayPolicy(current) is not { } value) return new(fix, CeFixApplyOutcome.AlreadySet, before);
        try { key.SetValue(AutoRunValue, value, RegistryValueKind.DWord); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return Failed(fix, before); }
        if (!TryReadDword(key, AutoRunValue, out int? after)) return Failed(fix, before);
        return new(fix, after == value ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.Failed, before, [after]);
    }

    /// <summary>
    /// UAC is two values. Each is written only if the rule says so; if the second write fails after the first succeeded, the
    /// result is Failed and its After shows which value changed (ADR-037 review item 7).
    /// </summary>
    private static CeFixApplyResult UacOn()
    {
        const CeFixId fix = CeFixId.UacOn;
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = machine.OpenSubKey(SystemPolicies, writable: true);
        if (key is null || !TryReadDword(key, EnableLuaValue, out int? lua) || !TryReadDword(key, ConsentPromptValue, out int? consent)) return Failed(fix);
        long?[] before = [lua, consent];
        if (CeFixRules.Uac(lua, consent) is not { } change) return new(fix, CeFixApplyOutcome.AlreadySet, before);
        bool written = true;
        try
        {
            if (change.EnableLua is { } newLua) key.SetValue(EnableLuaValue, newLua, RegistryValueKind.DWord);
            if (change.ConsentPromptBehaviorAdmin is { } newConsent) key.SetValue(ConsentPromptValue, newConsent, RegistryValueKind.DWord);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            written = false;
        }
        if (!TryReadDword(key, EnableLuaValue, out int? luaAfter) || !TryReadDword(key, ConsentPromptValue, out int? consentAfter)) return Failed(fix, before);
        long?[] after = [luaAfter, consentAfter];
        bool matches = (change.EnableLua is not { } wantedLua || luaAfter == wantedLua) &&
            (change.ConsentPromptBehaviorAdmin is not { } wantedConsent || consentAfter == wantedConsent);
        if (!written || !matches) return Failed(fix, before, after);
        return new(fix, change.EnableLua is null ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.AppliedRestartNeeded, before, after);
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

    private static CeFixApplyResult GuestAccountOff()
    {
        const CeFixId fix = CeFixId.GuestAccountOff;
        if (!TryFindGuest(out string name, out int flags)) return Failed(fix);
        long?[] before = [Disabled(flags)];
        if (CeFixRules.GuestFlags(flags) is not { } newFlags) return new(fix, CeFixApplyOutcome.AlreadySet, before);
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(buffer, newFlags);
            if (NativeMethods.NetUserSetInfo(IntPtr.Zero, name, 1008, buffer, out _) != 0) return Failed(fix, before);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        if (!TryFindGuest(out _, out int after)) return Failed(fix, before);
        return new(fix, Disabled(after) == 1 ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.Failed, before, [Disabled(after)]);
    }

    private static long Disabled(int flags) => (flags & CeFixRules.AccountDisabledFlag) != 0 ? 1 : 0;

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

    private static CeFixApplyResult LockoutAtTen()
    {
        const CeFixId fix = CeFixId.LockoutAtTen;
        if (!TryReadLockout(out CeLockoutPolicy? current) || current is null) return Failed(fix);
        long?[] before = Values(current);
        if (CeFixRules.Lockout(current) is not { } wanted) return new(fix, CeFixApplyOutcome.AlreadySet, before);
        IntPtr buffer = Marshal.AllocHGlobal(3 * sizeof(uint));
        try
        {
            Marshal.WriteInt32(buffer, 0, unchecked((int)wanted.DurationSeconds));
            Marshal.WriteInt32(buffer, 4, unchecked((int)wanted.ObservationWindowSeconds));
            Marshal.WriteInt32(buffer, 8, unchecked((int)wanted.Threshold));
            if (NativeMethods.NetUserModalsSet(IntPtr.Zero, 3, buffer, out _) != 0) return Failed(fix, before);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        if (!TryReadLockout(out CeLockoutPolicy? after) || after is null) return Failed(fix, before);
        return new(fix, after == wanted ? CeFixApplyOutcome.Applied : CeFixApplyOutcome.Failed, before, Values(after));
    }

    private static long?[] Values(CeLockoutPolicy policy) => [policy.DurationSeconds, policy.ObservationWindowSeconds, policy.Threshold];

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

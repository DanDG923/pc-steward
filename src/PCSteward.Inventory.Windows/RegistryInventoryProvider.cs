using Microsoft.Win32;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Inventory.Windows;

public enum RegistryViewKind { Machine64, Machine32, CurrentUser }

public sealed record RegistryUninstallEntry(string KeyName, IReadOnlyDictionary<string, object?> Values, string? ReadWarning = null);
public sealed record RegistryInventoryRecord(string Provider, string KeyName, string? DisplayName, string? DisplayVersion, string? Publisher, string? InstallDate, string Scope, string Architecture);
public sealed record RegistryInventoryResult(IReadOnlyCollection<RegistryInventoryRecord> Records, IReadOnlyCollection<string> Warnings);

public interface IUninstallRegistry
{
    IEnumerable<RegistryUninstallEntry> ReadUninstallEntries(RegistryViewKind view);
}

/// <summary>
/// FR-AIV-02 (ADR-038 rule 3): the uninstall entries' own update and about addresses, read only for the AI version check, never by
/// the scan. Only the values in <see cref="WindowsUninstallRegistry.DeclaredUrlValueNames"/> are read.
/// </summary>
public interface IUninstallRegistryDeclaredUrls
{
    IEnumerable<RegistryUninstallEntry> ReadDeclaredUrlEntries(RegistryViewKind view);
}

public sealed class WindowsUninstallRegistry : IUninstallRegistry, IUninstallRegistryDeclaredUrls
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>The only values inventory reads from an uninstall entry (Codex security scan finding 8: never every value).</summary>
    internal static readonly string[] InventoryValueNames = ["DisplayName", "DisplayVersion", "Publisher", "InstallDate", "SystemComponent"];

    /// <summary>The only values the AI version check reads from an uninstall entry: its two addresses, and whether Windows hides it.</summary>
    internal static readonly string[] DeclaredUrlValueNames = ["URLUpdateInfo", "URLInfoAbout", "SystemComponent"];

    public IEnumerable<RegistryUninstallEntry> ReadDeclaredUrlEntries(RegistryViewKind view) => ReadEntries(view, DeclaredUrlValueNames);

    /// <summary>
    /// Lazy: one entry is opened and read per step, so the caller's budget and cancellation checks stop the walk between
    /// entries instead of after the whole view has been read.
    /// </summary>
    public IEnumerable<RegistryUninstallEntry> ReadUninstallEntries(RegistryViewKind view) => ReadEntries(view, InventoryValueNames);

    private static IEnumerable<RegistryUninstallEntry> ReadEntries(RegistryViewKind view, string[] valueNames)
    {
        RegistryHive hive = view == RegistryViewKind.CurrentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        RegistryView registryView = view == RegistryViewKind.Machine32 ? RegistryView.Registry32 : RegistryView.Registry64;
        using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, registryView);
        using RegistryKey? uninstallKey = baseKey.OpenSubKey(UninstallPath, writable: false);
        if (uninstallKey is null) yield break;
        foreach (string keyName in uninstallKey.GetSubKeyNames())
        {
            RegistryUninstallEntry? entry = ReadEntry(uninstallKey, keyName, valueNames);
            if (entry is not null) yield return entry;
        }
    }

    private static RegistryUninstallEntry? ReadEntry(RegistryKey uninstallKey, string keyName, string[] valueNames)
    {
        try
        {
            using RegistryKey? entry = uninstallKey.OpenSubKey(keyName, writable: false);
            if (entry is null) return null;
            Dictionary<string, object?> values = new(StringComparer.OrdinalIgnoreCase);
            foreach (string name in valueNames)
            {
                object? value = entry.GetValue(name);
                if (value is not null) values[name] = value;
            }
            return new RegistryUninstallEntry(keyName, values);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
        {
            return new RegistryUninstallEntry(keyName, new Dictionary<string, object?>(), "unreadable");
        }
    }
}

public sealed class RegistryInventoryProvider
{
    private const int MaximumFieldLength = 1024;
    private readonly IUninstallRegistry registry;
    public RegistryInventoryProvider(IUninstallRegistry registry) => this.registry = registry;

    /// <summary>
    /// The most uninstall entries read from one registry view (Codex security scan finding 8). A real PC has a few hundred;
    /// past this the view is reported as over budget and the rest is not read.
    /// </summary>
    public const int MaximumEntriesPerView = 4096;

    public RegistryInventoryResult ReadAll(CancellationToken cancellationToken = default)
    {
        List<RegistryInventoryRecord> records = [];
        List<string> warnings = [];
        foreach (RegistryViewKind view in Enum.GetValues<RegistryViewKind>())
        {
            try
            {
                int read = 0;
                foreach (RegistryUninstallEntry entry in registry.ReadUninstallEntries(view))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++read > MaximumEntriesPerView)
                    {
                        warnings.Add($"{view}:entry-budget-exceeded");
                        break;
                    }
                    if (entry.ReadWarning is not null)
                    {
                        warnings.Add($"{view}:{Text(entry.KeyName)}:{entry.ReadWarning}");
                        continue;
                    }
                    if (IsSystemComponent(entry)) continue;
                    try { records.Add(ToRecord(entry, view)); }
                    catch (Exception exception) when (exception is ArgumentException or InvalidCastException) { warnings.Add($"{view}:{entry.KeyName}:malformed"); }
                }
            }
            catch (UnauthorizedAccessException) { warnings.Add($"{view}:access-denied"); }
            catch (System.Security.SecurityException) { warnings.Add($"{view}:security-error"); }
            catch (IOException) { warnings.Add($"{view}:io-error"); }
        }
        return new RegistryInventoryResult(records, warnings);
    }

    /// <summary>
    /// An entry Windows hides from its installed apps list (<c>SystemComponent</c> = 1): a part installed by another setup, such
    /// as the hidden MSI behind each .NET Desktop Runtime bundle (owner's PC, 2026-11-13). It shares the app's display name with
    /// an internal version (for example 64.132.61678), so listing it made a second, ambiguous copy of the app. The WinGet machine
    /// helper already skips these entries.
    /// </summary>
    internal static bool IsSystemComponent(RegistryUninstallEntry entry) =>
        entry.Values.TryGetValue("SystemComponent", out object? value) && value is int flag && flag == 1;

    private static RegistryInventoryRecord ToRecord(RegistryUninstallEntry entry, RegistryViewKind view) => new(RegistryInventoryIdentity.Provider, Text(entry.KeyName), Value(entry, "DisplayName"), Value(entry, "DisplayVersion"), Value(entry, "Publisher"), Value(entry, "InstallDate"), RegistryInventoryIdentity.Scope(view), RegistryInventoryIdentity.Architecture(view));
    private static string? Value(RegistryUninstallEntry entry, string name) => entry.Values.TryGetValue(name, out object? value) ? Text(value?.ToString()) : null;
    internal static string Text(string? text) => string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim()[..Math.Min(text.Trim().Length, MaximumFieldLength)];
}

/// <summary>
/// How a registry app is identified. <see cref="ProductId"/> and <see cref="InstanceId"/> are the scan's own working ids, one per
/// entry. The inventory then stores each app under <see cref="ProductKey"/>, which other readers of the same uninstall entry (the
/// AI version check's address reader) must use to name the same app.
/// </summary>
public static class RegistryInventoryIdentity
{
    public const string Provider = "registry";

    public static string Scope(RegistryViewKind view) => view == RegistryViewKind.CurrentUser ? "User" : "Machine";

    public static string Architecture(RegistryViewKind view) => view == RegistryViewKind.Machine32 ? "x86" : "x64";

    public static Guid ProductId(string provider, string keyName, string scope, string architecture) => StableGuid($"{provider}|{keyName}|{scope}|{architecture}");

    public static Guid InstanceId(string provider, string keyName, string scope, string architecture) => StableGuid($"instance|{provider}|{keyName}|{scope}|{architecture}");

    /// <summary>
    /// The product's stable key as the inventory stores it: the fingerprint the scan's normalization gives the entry, not
    /// <see cref="ProductId"/>. It holds the key name only, so the same key name in two registry views is one app.
    /// </summary>
    public static string ProductKey(string keyName) => InventoryNormalization.ProductFingerprint(
        new RawInstallEvidence(Provider, keyName, keyName, null, null, "Unknown", "Unknown", null, "Application", Provider));

    private static Guid StableGuid(string value) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}

public sealed record RegistryDeclaredUrlResult(IReadOnlyCollection<AiVersionDeclaredUrls> Apps, IReadOnlyCollection<string> Warnings);

/// <summary>
/// FR-AIV-02: reads each visible app's <c>URLUpdateInfo</c> and <c>URLInfoAbout</c> when the owner opens the AI check, under the
/// scan's own limits (entries per view, field length, hidden entries skipped). An app with an entry in more than one view is given
/// once, with the first address of each kind. Nothing here is stored.
/// </summary>
public sealed class RegistryDeclaredUrlReader(IUninstallRegistryDeclaredUrls registry)
{
    public RegistryDeclaredUrlResult ReadAll(CancellationToken cancellationToken = default)
    {
        OrderedDictionary<string, AiVersionDeclaredUrls> apps = new(StringComparer.Ordinal);
        List<string> warnings = [];
        foreach (RegistryViewKind view in Enum.GetValues<RegistryViewKind>())
        {
            try
            {
                int read = 0;
                foreach (RegistryUninstallEntry entry in registry.ReadDeclaredUrlEntries(view))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++read > RegistryInventoryProvider.MaximumEntriesPerView)
                    {
                        warnings.Add($"{view}:entry-budget-exceeded");
                        break;
                    }
                    if (entry.ReadWarning is not null)
                    {
                        warnings.Add($"{view}:{RegistryInventoryProvider.Text(entry.KeyName)}:{entry.ReadWarning}");
                        continue;
                    }
                    if (RegistryInventoryProvider.IsSystemComponent(entry)) continue;
                    string? update = Url(entry, "URLUpdateInfo");
                    string? about = Url(entry, "URLInfoAbout");
                    if (update is null && about is null) continue;
                    string key = RegistryInventoryIdentity.ProductKey(RegistryInventoryProvider.Text(entry.KeyName));
                    AiVersionDeclaredUrls? earlier = apps.GetValueOrDefault(key);
                    apps[key] = new(key, earlier?.UpdateInfoUrl ?? update, earlier?.AboutUrl ?? about);
                }
            }
            catch (UnauthorizedAccessException) { warnings.Add($"{view}:access-denied"); }
            catch (System.Security.SecurityException) { warnings.Add($"{view}:security-error"); }
            catch (IOException) { warnings.Add($"{view}:io-error"); }
        }
        return new([.. apps.Values], warnings);
    }

    /// <summary>Text values only: an address stored as any other registry type is ignored.</summary>
    private static string? Url(RegistryUninstallEntry entry, string name) =>
        entry.Values.TryGetValue(name, out object? value) && value is string text && !string.IsNullOrWhiteSpace(text) ? RegistryInventoryProvider.Text(text) : null;
}

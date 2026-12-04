using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCSteward.Application;
using PCSteward.Domain;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace PCSteward.Provider.WinGet;

public sealed record WingetProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut,
    bool OutputLimitExceeded = false, bool Cancelled = false, bool OutputIncomplete = false, Task? OwnedCompletion = null,
    bool ExecutionUncertain = false);
internal interface IWingetProcess
{
    Task<WingetProcessResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);
    Task<WingetProcessResult> RunObservedQueryAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
        RunAsync(arguments, timeout, cancellationToken);
    Task<WingetProcessResult> RunUpgradeAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
        RunAsync(arguments, timeout, cancellationToken);
    Task<WingetProcessResult> RunUpgradeAsync(IReadOnlyList<string> arguments, TimeSpan timeout, UpdateItemProgress? progress, CancellationToken cancellationToken) =>
        RunUpgradeAsync(arguments, timeout, cancellationToken);
}
public interface IWingetUpdateExecutor
{
    Task<WingetProcessResult> ExecuteAsync(ImmutableUpdateJob job, CancellationToken cancellationToken);
    Task<WingetProcessResult> ExecuteAsync(ImmutableUpdateJob job, UpdateItemProgress? progress, CancellationToken cancellationToken) =>
        ExecuteAsync(job, cancellationToken);
}
public sealed record WingetInstalledRecord(string Name, string Id, string Version, string? Source);
public sealed record WingetInventoryResult(IReadOnlyCollection<WingetInstalledRecord> Records, IReadOnlyCollection<string> Warnings);
/// <summary>
/// One row of WinGet's upgrade output. <see cref="UpdatesItself"/>: the row is in the table of packages that "require explicit targeting"
/// (the manifest's <c>RequireExplicitUpgrade</c>, set for apps that update themselves).
/// </summary>
public sealed record WingetAvailableUpdateRecord(string Name, string Id, string InstalledVersion, string AvailableVersion, string Source, bool UpdatesItself = false);
public sealed record WingetAvailableUpdateResult(string? ProviderVersion, IReadOnlyCollection<WingetAvailableUpdateRecord> Records, IReadOnlyCollection<string> Warnings);

/// <summary>
/// Desktop-facing display inventory. A single bounded WinGet list supplies package display data,
/// while scope and architecture deliberately remain non-actionable until structured local evidence
/// is reviewed through a separate product mapping.
/// </summary>
public sealed class WingetLocalInventoryProvider : ILocalInventoryProvider
{
    private readonly Func<bool> enabled;
    private readonly WingetInstalledInventoryProvider provider;

    public WingetLocalInventoryProvider(Func<bool> enabled) : this(enabled, new WingetInstalledInventoryProvider()) { }

    internal WingetLocalInventoryProvider(Func<bool> enabled, WingetInstalledInventoryProvider provider)
    {
        this.enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public string Name => "WinGet installed inventory";
    public TimeSpan Timeout => TimeSpan.FromSeconds(35);

    public async Task<ProviderScanResult> ScanAsync(CancellationToken cancellationToken)
    {
        if (!enabled()) return new ProviderScanResult([], [], [], ["disabled"]);

        WingetInventoryResult result;
        try
        {
            result = await provider.ReadInstalledAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ProviderScanResult([], [], [], [InventoryFailureWarning(exception)]);
        }

        List<CanonicalProduct> products = [];
        List<InstallationInstance> instances = [];
        List<RawProviderRecord> raw = [];
        List<string> warnings = [.. result.Warnings];
        foreach (WingetInstalledRecord record in result.Records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string? sourceId = record.Source?.Trim().ToLowerInvariant() switch
                {
                    "winget" => "winget",
                    "msstore" => "msstore",
                    _ => null
                };
                string sourceKey = sourceId ?? "unknown";
                Guid productId = StableGuid("product|winget|" + sourceKey + "|" + record.Id);
                products.Add(new CanonicalProduct(productId, "winget:" + sourceKey + ":" + record.Id, record.Name));
                instances.Add(new InstallationInstance(
                    StableGuid("instance|winget|" + sourceKey + "|" + record.Id + "|" + record.Version),
                    productId,
                    "winget",
                    record.Id,
                    record.Version,
                    "Unknown",
                    "Unknown",
                    Classification: "Application",
                    SourceId: sourceId));
                raw.Add(new RawProviderRecord(
                    Guid.NewGuid(),
                    Guid.Empty,
                    "winget",
                    record.Id,
                    $"name={record.Name};version={record.Version};source={sourceId ?? "unknown"};compatibility=display-only"));
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                warnings.Add("winget:invalid-installed-record");
            }
        }

        return new ProviderScanResult(products, instances, raw, warnings.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static string InventoryFailureWarning(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "winget:executable-access-denied",
        IOException => "winget:executable-unavailable",
        Win32Exception => "winget:executable-launch-failed",
        _ => "winget:runtime-error"
    };

    private static Guid StableGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}

public sealed partial class WingetInstalledInventoryProvider
{
    private const int MaximumOutputLength = 1_000_000;
    private const int MaximumFieldLength = 256;
    private readonly IWingetProcess process;
    public WingetInstalledInventoryProvider() : this(new WindowsWingetProcess()) { }
    internal WingetInstalledInventoryProvider(IWingetProcess process) => this.process = process;
    public static IReadOnlyList<string> BuildInstalledListArguments() => ["list", "--disable-interactivity"];
    internal static IReadOnlyList<string> BuildInstalledExportArguments(UpdateSource source, string outputPath) =>
    ["export", "--output", outputPath, "--include-versions", "--source", source == UpdateSource.WinGet ? "winget" : "msstore", "--disable-interactivity"];
    public async Task<WingetInventoryResult> ReadInstalledAsync(CancellationToken cancellationToken)
    {
        WingetProcessResult result = await process.RunAsync(BuildInstalledListArguments(), TimeSpan.FromSeconds(30), cancellationToken);
        if (result.OutputLimitExceeded || result.StandardOutput.Length > MaximumOutputLength) return new WingetInventoryResult([], ["winget:output-too-large"]);
        if (result.TimedOut) return new WingetInventoryResult([], ["winget:timeout"]);
        if (result.ExitCode != 0) return new WingetInventoryResult([], [$"winget:exit-{result.ExitCode}"]);
        return ParseTable(result.StandardOutput);
    }
    public async Task<bool> HasExactExpectedVersionAsync(ImmutableUpdateJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Selection.Provider != UpdateProvider.WinGet) return false;
        string output = Path.Combine(Path.GetTempPath(), "pcsteward-winget-export-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            WingetProcessResult result = await process.RunAsync(BuildInstalledExportArguments(job.Selection.Source, output), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (result is { TimedOut: true } || result.OutputLimitExceeded || result.ExitCode != 0 || !File.Exists(output)) return false;
            FileInfo exported = new(output);
            if (exported.Length is <= 0 or > MaximumOutputLength) return false;
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(output, cancellationToken).ConfigureAwait(false));
            return ContainsExactExportedPackage(document.RootElement, job.Selection);
        }
        catch (IOException) { return false; }
        catch (JsonException) { return false; }
        finally { try { File.Delete(output); } catch (IOException) { } }
    }
    public static WingetInventoryResult ParseTable(string output)
    {
        List<WingetInstalledRecord> records = []; List<string> warnings = [];
        string[] lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        int separator = TableSeparator(lines);
        if (separator < 1) return new WingetInventoryResult([], ["winget:unrecognized-output"]);
        int[] columnStarts = HeaderColumns().Matches(lines[separator - 1]).Select(match => match.Index).ToArray();
        if (columnStarts.Length is < 3 or > 5 || columnStarts[0] != 0) return new WingetInventoryResult([], ["winget:unrecognized-output"]);
        foreach (string line in lines.Skip(separator + 1))
        {
            string[] columns = columnStarts.Select((start, index) =>
                line.Length <= start
                    ? string.Empty
                    : line[start..(index + 1 < columnStarts.Length ? Math.Min(line.Length, columnStarts[index + 1]) : line.Length)].Trim()).ToArray();
            bool optionalColumnsValid = columns.Length switch
            {
                3 => true,
                4 => ValidOptionalAvailable(columns[3]) || ValidSource(columns[3]),
                5 => ValidOptionalAvailable(columns[3]) && ValidSource(columns[4]),
                _ => false
            };
            if (columns.Length < 3 ||
                !ValidDisplayField(columns[0]) ||
                !PackageId().IsMatch(columns[1]) ||
                !optionalColumnsValid)
            {
                warnings.Add("winget:malformed-row");
                continue;
            }
            if (InexactInstalledVersion().IsMatch(columns[2]))
            {
                warnings.Add("winget:inexact-installed-version-skipped");
                continue;
            }
            if (!ValidInstalledVersion(columns[2]))
            {
                warnings.Add("winget:malformed-row");
                continue;
            }
            string? source = columns.Length switch
            {
                4 when ValidSource(columns[3]) => columns[3],
                5 => columns[4],
                _ => null
            };
            records.Add(new WingetInstalledRecord(columns[0], columns[1], columns[2], source));
        }
        return new WingetInventoryResult(records, warnings.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static int TableSeparator(string[] lines) => Enumerable.Range(0, lines.Length).FirstOrDefault(index => lines[index].Length >= 3 && lines[index].All(character => character is '-' or ' ' or '\t'), -1);
    private static bool ContainsExactExportedPackage(JsonElement root, UpdateJobSelection selection)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Sources", out JsonElement sources) || sources.ValueKind != JsonValueKind.Array) return false;
        string expectedSource = selection.Source == UpdateSource.WinGet ? "winget" : "msstore";
        List<(string Id, string Version)> matches = [];
        foreach (JsonElement source in sources.EnumerateArray())
        {
            if (!source.TryGetProperty("SourceDetails", out JsonElement details) || !details.TryGetProperty("Name", out JsonElement name) || !string.Equals(name.GetString(), expectedSource, StringComparison.OrdinalIgnoreCase) || !source.TryGetProperty("Packages", out JsonElement packages) || packages.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement package in packages.EnumerateArray())
            {
                if (!package.TryGetProperty("PackageIdentifier", out JsonElement id) || !package.TryGetProperty("Version", out JsonElement version) || id.ValueKind != JsonValueKind.String || version.ValueKind != JsonValueKind.String) return false;
                matches.Add((id.GetString()!, version.GetString()!));
            }
        }
        // An MSIX package's export shows Windows' four-part version (6.28899.6.0) for the manifest's 6.28899.6: WinGet's own equality.
        return matches.Count(match => string.Equals(match.Id, selection.PackageId, StringComparison.OrdinalIgnoreCase) && WingetVersionText.SameVersion(match.Version, selection.CandidateVersion)) == 1;
    }
    private static bool ValidDisplayField(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumFieldLength && value.All(character => !char.IsControl(character));
    private static bool ValidInstalledVersion(string value) => ValidDisplayField(value) && value.All(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '+' or '_');
    private static bool ValidOptionalAvailable(string value) => value.Length == 0 || ValidInstalledVersion(value);
    private static bool ValidSource(string value) => value is "winget" or "msstore";
    [GeneratedRegex(@"\S+")]
    private static partial Regex HeaderColumns();
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.+-]{0,255}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageId();
    [GeneratedRegex(@"^[<>]=?\s+[A-Za-z0-9][A-Za-z0-9._+-]{0,252}$")]
    private static partial Regex InexactInstalledVersion();
}

/// <summary>Read-only, fixed-argument WinGet source connector. Parsed rows remain update intelligence only.</summary>
public sealed partial class WingetUpdateSourceConnector : IUpdateSourceConnector
{
    private const int MaximumOutputLength = 1_000_000;
    private const int MaximumFieldLength = 256;
    private const int MaximumCompatibilityQueries = 64;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DefaultCompatibilityBudget = TimeSpan.FromSeconds(30);
    private readonly IWingetProcess process;
    private readonly IWinGetCandidateCompatibilityQuery? compatibility;
    private readonly TimeSpan compatibilityBudget;
    public WingetUpdateSourceConnector(string sourceId) : this(new WindowsWingetProcess(), sourceId, new WinGetComCandidateCompatibilityQuery()) { }
    internal WingetUpdateSourceConnector(IWingetProcess process, string sourceId, IWinGetCandidateCompatibilityQuery? compatibility = null, TimeSpan? compatibilityBudget = null)
    {
        this.process = process;
        SourceId = CanonicalSource(sourceId);
        this.compatibility = compatibility;
        this.compatibilityBudget = compatibilityBudget ?? DefaultCompatibilityBudget;
    }
    public string SourceId { get; }
    /// <summary>The whole refresh: three WinGet commands of at most 45 seconds each, then the structured compatibility read.</summary>
    public TimeSpan Timeout => TimeSpan.FromSeconds(120);
    public static IReadOnlyList<string> BuildInstalledSourceArguments(string sourceId) => ["list", "--source", CanonicalSource(sourceId), "--disable-interactivity"];
    public static IReadOnlyList<string> BuildAvailableUpdateArguments(string sourceId) => ["upgrade", "--source", CanonicalSource(sourceId), "--disable-interactivity"];
    public async Task<SourceSnapshot> RefreshAsync(CancellationToken cancellationToken)
    {
        WingetProcessResult versionResult = await process.RunAsync(["--version"], CommandTimeout, cancellationToken).ConfigureAwait(false);
        string? providerVersion = ReadVersion(versionResult);
        WingetProcessResult installedResult = await process.RunAsync(BuildInstalledSourceArguments(SourceId), CommandTimeout, cancellationToken).ConfigureAwait(false);
        WingetInventoryResult installed = ClassifyInstalled(installedResult);
        List<string> warnings = [.. installed.Warnings];
        if (HasFatalWarning(installed.Warnings))
        {
            throw new InvalidOperationException(string.Join(",", installed.Warnings));
        }
        WingetProcessResult availableResult = await process.RunAsync(BuildAvailableUpdateArguments(SourceId), CommandTimeout, cancellationToken).ConfigureAwait(false);
        WingetAvailableUpdateResult parsed = Classify(availableResult, providerVersion, SourceId);
        bool updateCheckAvailable = true;
        if (HasFatalWarning(parsed.Warnings))
        {
            throw new InvalidOperationException(string.Join(",", parsed.Warnings));
        }
        IGrouping<string, WingetAvailableUpdateRecord>[] upgradeGroups = parsed.Records
            .GroupBy(record => record.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        HashSet<string> duplicateUpdateIds = upgradeGroups
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string duplicateId in duplicateUpdateIds
            .Where(UpdateJobSelection.IsWinGetPackageId) // a warning is skipped, never thrown, if the parser's rule and this one ever differ
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .Take(SourceWarningText.MaximumDuplicateIdWarnings))
        {
            warnings.Add(SourceWarningText.DuplicateUpdateId(SourceId, duplicateId));
        }
        Dictionary<string, WingetAvailableUpdateRecord> upgrades = upgradeGroups
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        IGrouping<string, WingetInstalledRecord>[] installedGroups = installed.Records
            .Where(record => record.Source is null || string.Equals(record.Source, SourceId, StringComparison.OrdinalIgnoreCase))
            .GroupBy(record => record.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (string duplicateId in installedGroups
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .Where(UpdateJobSelection.IsWinGetPackageId) // a warning is skipped, never thrown, if the parser's rule and this one ever differ
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .Take(SourceWarningText.MaximumDuplicateIdWarnings))
        {
            warnings.Add(SourceWarningText.DuplicateInstalledId(SourceId, duplicateId));
        }
        WingetInstalledRecord[] sourceManaged = installedGroups
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .OrderBy(record => record.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        WingetInstalledRecord[] withUpdate = sourceManaged.Where(record => upgrades.ContainsKey(record.Id)).ToArray();
        IReadOnlyDictionary<string, WingetCandidateCompatibility> compatible = await ReadCompatibilityAsync(withUpdate, upgrades, warnings, cancellationToken).ConfigureAwait(false);
        SourcePackageRecord[] packages = sourceManaged
            .Select(record => upgrades.GetValueOrDefault(record.Id) is WingetAvailableUpdateRecord update
                ? compatible.GetValueOrDefault(record.Id) is WingetCandidateCompatibility evidence
                    ? new SourcePackageRecord(SourceId, record.Id, record.Name, evidence.Publisher, record.Version, update.AvailableVersion, evidence.Scope, evidence.Architecture, evidence.Channel,
                        ProviderSuppliedStableProductKey: evidence.LinkedProductKey, InstallerFit: update.UpdatesItself ? SourceInstallerFit.UpdatesItself : evidence.InstallerFit)
                    : new SourcePackageRecord(SourceId, record.Id, record.Name, null, record.Version, update.AvailableVersion, "Unknown", "Unknown", null,
                        InstallerFit: update.UpdatesItself ? SourceInstallerFit.UpdatesItself : SourceInstallerFit.NoObjection)
                : new SourcePackageRecord(SourceId, record.Id, record.Name, null, record.Version, updateCheckAvailable && !duplicateUpdateIds.Contains(record.Id) ? record.Version : null, "Unknown", "Unknown", null))
            .ToArray();
        warnings.AddRange(parsed.Warnings);
        return new(SourceId, parsed.ProviderVersion, DateTimeOffset.UtcNow, SourceSnapshotState.Live,
            packages, warnings.Distinct(StringComparer.Ordinal).ToArray());
    }
    /// <summary>
    /// Reads the scope, architecture and channel of each update from WinGet's structured API (<see cref="WingetCandidateCompatibilityRules"/>).
    /// Anything it can't read keeps the Unknown values the display table gives, so that update stays a review item, never an offer.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, WingetCandidateCompatibility>> ReadCompatibilityAsync(
        WingetInstalledRecord[] withUpdate,
        Dictionary<string, WingetAvailableUpdateRecord> upgrades,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        Dictionary<string, WingetCandidateCompatibility> result = new(StringComparer.OrdinalIgnoreCase);
        if (compatibility is null || withUpdate.Length == 0) return result;
        if (withUpdate.Length > MaximumCompatibilityQueries) warnings.Add("winget:compatibility-limit");
        WingetInstalledRecord[] queried = withUpdate.Take(MaximumCompatibilityQueries).ToArray();
        WinGetCandidateCompatibilityRead read;
        try
        {
            using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(compatibilityBudget);
            string[] ids = queried.Select(record => record.Id).ToArray();
            read = await Task.Run(() => compatibility.QueryAsync(SourceId, ids, budget.Token), CancellationToken.None)
                .WaitAsync(compatibilityBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            warnings.Add("winget:compatibility-unavailable");
            return result;
        }

        int unused = 0;
        foreach (WingetInstalledRecord record in queried)
        {
            WinGetCandidateCompatibilityObservation[] matching = read.Observations
                .Where(observation => string.Equals(observation.RequestedPackageId, record.Id, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            string? whyNot = matching.Length switch
            {
                1 => WingetCandidateCompatibilityRules.WhyNotUsed(matching[0], SourceId, record.Id, record.Version, upgrades[record.Id].AvailableVersion),
                0 => read.Unread.GetValueOrDefault(record.Id) ?? "not-read",
                _ => "more-than-one-answer"
            };
            if (whyNot is null)
            {
                if (WingetCandidateCompatibilityRules.Evaluate(matching[0], SourceId, record.Id, record.Version, upgrades[record.Id].AvailableVersion) is { } evidence) result[record.Id] = evidence;
            }
            else if (unused++ < SourceWarningText.MaximumDetailUnusedWarnings)
            {
                warnings.Add(SourceWarningText.DetailUnused(SourceId, record.Id, whyNot));
            }
        }

        return result;
    }
    private static WingetInventoryResult ClassifyInstalled(WingetProcessResult result)
    {
        if (result.OutputLimitExceeded || result.StandardOutput.Length > MaximumOutputLength) return new([], ["winget:output-too-large"]);
        if (result.TimedOut) return new([], ["winget:timeout"]);
        if (result.ExitCode != 0) return new([], [$"winget:exit-{result.ExitCode}"]);
        return WingetInstalledInventoryProvider.ParseTable(result.StandardOutput);
    }
    private static bool HasFatalWarning(IEnumerable<string> warnings) => warnings.Any(warning => warning is "winget:timeout" or "winget:output-too-large" or "winget:unrecognized-output" or "winget:malformed-row" or "winget:malformed-update-row" or "winget:invalid-update-row" || warning.StartsWith("winget:exit-", StringComparison.Ordinal));
    public static WingetAvailableUpdateResult Classify(WingetProcessResult result, string? providerVersion, string sourceId)
    {
        string expectedSource = CanonicalSource(sourceId);
        if (result.OutputLimitExceeded || result.StandardOutput.Length > MaximumOutputLength) return new(providerVersion, [], ["winget:output-too-large"]);
        if (result.TimedOut) return new(providerVersion, [], ["winget:timeout"]);
        if (result.ExitCode != 0) return new(providerVersion, [], [$"winget:exit-{result.ExitCode}"]);
        return ParseAvailableTable(result.StandardOutput, providerVersion, expectedSource);
    }
    public static WingetAvailableUpdateResult ParseAvailableTable(string output, string? providerVersion, string expectedSource)
    {
        List<WingetAvailableUpdateRecord> records = []; List<string> warnings = [];
        string[] lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (output.Contains("No applicable upgrade found", StringComparison.OrdinalIgnoreCase)) return new(providerVersion, [], providerVersion is null ? ["winget:provider-version-unavailable"] : []);
        // When no installed app has an update from the source (the Microsoft Store source on a PC whose only Store app has no update
        // yet), WinGet prints this line and exits 0. Owner report 2026-12-04 (0.1.21): with nothing to update from the WinGet
        // source, WinGet follows it with its unknown-versions notice, which was read as unrecognised output, so the source fell back
        // to the 25 Nov results on every check. Accepted only as the first line, followed by nothing but the exact count, pin and
        // unknown-version notices; never inside or next to a table.
        if (lines.Length >= 1 && string.Equals(lines[0].Trim(), "No installed package found matching input criteria.", StringComparison.Ordinal) &&
            lines.Skip(1).All(line => IsUpgradeNotice(line) && !string.Equals(line.Trim(), ExplicitTargetingLine, StringComparison.Ordinal)))
            return new(providerVersion, [], providerVersion is null ? ["winget:provider-version-unavailable"] : []);
        int separator = TableSeparator(lines);
        if (separator < 1)
        {
            return new(providerVersion, [], ["winget:unrecognized-output"]);
        }
        // WinGet prints a count line after the table, may print notices (pins, unknown versions) and may print a second table of
        // packages that need explicit targeting (apps that update themselves; their rows are marked and never offered). Each
        // table is read with its own header's columns; only the exact notice lines below are skipped, anything else stays a
        // malformed row.
        int[] separators = Enumerable.Range(separator, lines.Length - separator).Where(index => IsSeparatorLine(lines[index])).ToArray();
        for (int table = 0; table < separators.Length; table++)
        {
            int start = separators[table];
            int end = table + 1 < separators.Length ? separators[table + 1] - 1 : lines.Length;
            int[] columnStarts = Regex.Matches(lines[start - 1], @"\S+").Select(match => match.Index).ToArray();
            if (columnStarts.Length < 4) return new(providerVersion, [], ["winget:unrecognized-output"]);
            // Owner decision 2026-11-25 (Discord): a table that follows WinGet's explicit-targeting line lists apps that update themselves.
            bool updatesItself = start >= 2 && string.Equals(lines[start - 2].Trim(), ExplicitTargetingLine, StringComparison.Ordinal);
            for (int index = start + 1; index < end; index++)
            {
                string line = lines[index];
                if (IsUpgradeNotice(line)) continue;
                string[] columns = columnStarts.Select((columnStart, column) => line.Length <= columnStart ? string.Empty : line[columnStart..(column + 1 < columnStarts.Length ? Math.Min(line.Length, columnStarts[column + 1]) : line.Length)].Trim()).ToArray();
                if (!LooksLikeUpdateRow(columns)) columns = Regex.Split(line.Trim(), @"\s{2,}").Where(value => value.Length > 0).ToArray();
                if (columns.Length < 4) { warnings.Add("winget:malformed-update-row"); continue; }
                string name = columns[0]; string id = columns[1]; string installed = columns[2]; string available = columns[3]; string source = columns.Length > 4 ? columns[^1] : expectedSource;
                if (!Valid(name) || !PackageId().IsMatch(id) || !Version(installed) || !Version(available) || !string.Equals(source, expectedSource, StringComparison.OrdinalIgnoreCase)) { warnings.Add("winget:invalid-update-row"); continue; }
                records.Add(new(name, id, installed, available, expectedSource, updatesItself));
            }
        }
        if (providerVersion is null) warnings.Add("winget:provider-version-unavailable");
        return new(providerVersion, records, warnings.Distinct(StringComparer.Ordinal).ToArray());
    }
    private static string? ReadVersion(WingetProcessResult result) => result is { TimedOut: false, ExitCode: 0 } && Version(result.StandardOutput.Trim()) ? result.StandardOutput.Trim() : null;
    private static bool LooksLikeUpdateRow(string[] columns) => columns.Length >= 4 && PackageId().IsMatch(columns[1]) && Version(columns[2]) && Version(columns[3]);
    private static bool Valid(string value) => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= MaximumFieldLength && value.All(character => !char.IsControl(character));
    private static bool Version(string value) => Valid(value) && value.All(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '+' or '_');
    private static int TableSeparator(string[] lines) => Enumerable.Range(0, lines.Length).FirstOrDefault(index => IsSeparatorLine(lines[index]), -1);
    private static bool IsSeparatorLine(string line) => line.Length >= 3 && line.All(character => character is '-' or ' ' or '\t');
    /// <summary>The fixed WinGet 1.29 notice lines that can follow an upgrade table (English output, which the parser already requires).</summary>
    private static bool IsUpgradeNotice(string line) => UpgradeNotice().IsMatch(line.Trim());
    private const string ExplicitTargetingLine = "The following packages have an upgrade available, but require explicit targeting for upgrade:";
    private static string CanonicalSource(string sourceId) => sourceId.Trim().ToLowerInvariant() switch { "winget" => "winget", "msstore" => "msstore", _ => throw new ArgumentOutOfRangeException(nameof(sourceId), "Only the fixed WinGet and Microsoft Store sources are supported.") };
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.+-]{0,255}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageId();
    [GeneratedRegex(@"^(?:[0-9]{1,6} upgrades? available\.|[0-9]{1,6} package\(s\) have (?:version numbers that cannot be determined|pins that prevent upgrade)\. Use [^\p{C}]{1,160}|The following packages have an upgrade available, but require explicit targeting for upgrade:)$")]
    private static partial Regex UpgradeNotice();
}

/// <summary>Provider-owned construction for an exact, user-scope WinGet update operation.</summary>
/// <summary>
/// Stage C4 (Task 54 R1; FR-UPD-15, FR-UPD-01/03, AC-UPD-03): the only non-elevated WinGet update executor. It runs a per-user
/// reviewed operation on <see cref="UpdateRouteContract.WinGetUserSilentV1"/> and builds its arguments from that operation alone,
/// through <see cref="WingetReviewedUpdateArguments.Build"/>; it never reads a mode-less job. The legacy mode-less user builder was
/// removed, and an architecture test pins that the desktop composes this executor.
/// </summary>
public interface IWingetReviewedUserUpdateExecutor
{
    Task<WingetProcessResult> ExecuteAsync(ReviewedUpdateOperation operation, UpdateItemProgress? progress, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IWingetReviewedUserUpdateExecutor"/>
public sealed class WingetReviewedUserUpdateExecutor : IWingetReviewedUserUpdateExecutor
{
    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(15);
    private readonly IWingetProcess process;

    public WingetReviewedUserUpdateExecutor() : this(new WindowsWingetProcess()) { }
    internal WingetReviewedUserUpdateExecutor(IWingetProcess process) => this.process = process ?? throw new ArgumentNullException(nameof(process));

    public Task<WingetProcessResult> ExecuteAsync(ReviewedUpdateOperation operation, UpdateItemProgress? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!WingetUserReviewedRoute.Admits(operation))
            throw new ArgumentException("Only an admitted per-user reviewed WinGet operation can run without elevation.", nameof(operation));
        return process.RunUpgradeAsync(WingetReviewedUpdateArguments.Build(operation), UpdateTimeout, progress, cancellationToken);
    }
}

internal sealed class WindowsWingetProcess : IWingetProcess
{
    private const int MaximumCapturedOutputLength = 1_000_000;

    public Task<WingetProcessResult> RunUpgradeAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
        RunUpgradeAsync(arguments, timeout, null, cancellationToken);

    public async Task<WingetProcessResult> RunUpgradeAsync(IReadOnlyList<string> arguments, TimeSpan timeout, UpdateItemProgress? progress, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        Process process = StartOwnedProcess(arguments, cancellationToken);
        progress?.ProcessStarted();
        OwnedProcessReadResult result = await OwnedProcessWork.RunStartedAsync(process, timeout, cancellationToken).ConfigureAwait(false);
        return new(result.ExitCode, result.StandardOutput, result.StandardError, result.TimedOut,
            result.OutputLimitExceeded, result.Cancelled, result.OutputIncomplete, result.Teardown.OwnedCompletion,
            !result.Teardown.DirectProcessExitObserved || !result.Teardown.OwnedIoCompleted);
    }

    public Task<WingetProcessResult> RunObservedQueryAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        return ObserveStartedQueryAsync(StartOwnedProcess(arguments, cancellationToken), timeout, cancellationToken);
    }

    internal static async Task<WingetProcessResult> ObserveStartedQueryAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        OwnedProcessReadResult result = await OwnedProcessWork.RunStartedAsync(process, timeout, cancellationToken,
            confirmOwnershipWithinBudget: true).ConfigureAwait(false);
        return new(result.ExitCode, result.StandardOutput, result.StandardError, result.TimedOut,
            result.OutputLimitExceeded, result.Cancelled, result.OutputIncomplete, result.Teardown.OwnedCompletion,
            !result.Teardown.DirectProcessExitObserved || !result.Teardown.OwnedIoCompleted || !result.Teardown.PipeEofObserved ||
            result.Teardown.KillFailed || !result.Teardown.OwnedCompletion.IsCompletedSuccessfully);
    }

    private static Process StartOwnedProcess(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();
        ProcessStartInfo start = new() { FileName = ResolveWingetExecutable(), UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        Process process = new() { StartInfo = start };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("The provider process did not start.");
        }
        catch { process.Dispose(); throw; }
        return process;
    }

    public async Task<WingetProcessResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ProcessStartInfo start = new() { FileName = ResolveWingetExecutable(), UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = new() { StartInfo = start };
        process.Start();
        TaskCompletionSource overflow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<BoundedRead> output = ReadBoundedAsync(process.StandardOutput, overflow);
        Task<BoundedRead> error = ReadBoundedAsync(process.StandardError, overflow);
        Task exit = process.WaitForExitAsync(CancellationToken.None);
        Task cancellation = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); Task delay = Task.Delay(timeout, CancellationToken.None);
        Task completed = await Task.WhenAny(exit, delay, cancellation, overflow.Task);
        if (completed == cancellation)
        {
            Terminate(process); await exit; await Task.WhenAll(output, error); cancellationToken.ThrowIfCancellationRequested();
        }
        if (completed == overflow.Task)
        {
            Terminate(process); await exit; BoundedRead stdout = await output; BoundedRead stderr = await error;
            return new WingetProcessResult(-1, stdout.Text, stderr.Text, false, true);
        }
        if (completed == delay)
        {
            Terminate(process); await exit; BoundedRead stdout = await output; BoundedRead stderr = await error;
            return new WingetProcessResult(-1, stdout.Text, stderr.Text, true, stdout.ExceededLimit || stderr.ExceededLimit);
        }
        BoundedRead completedOutput = await output; BoundedRead completedError = await error;
        return new WingetProcessResult(process.ExitCode, completedOutput.Text, completedError.Text, false, completedOutput.ExceededLimit || completedError.ExceededLimit);
    }

    private static async Task<BoundedRead> ReadBoundedAsync(StreamReader reader, TaskCompletionSource overflow)
    {
        StringBuilder captured = new(Math.Min(MaximumCapturedOutputLength, 4096)); char[] buffer = new char[4096]; bool exceededLimit = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false)) != 0)
        {
            int available = MaximumCapturedOutputLength - captured.Length;
            if (available > 0) captured.Append(buffer, 0, Math.Min(available, read));
            if (read > available)
            {
                exceededLimit = true;
                overflow.TrySetResult();
            }
        }
        return new BoundedRead(captured.ToString(), exceededLimit);
    }

    private sealed record BoundedRead(string Text, bool ExceededLimit);
    private static void Terminate(Process process) { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    private static string ResolveWingetExecutable()
    {
        return MachineTrustedWinget.ResolveExecutable();
    }
}

/// <summary>Resolves only the Microsoft-signed App Installer binary registered by the current user's Windows package catalog.
/// Current-user aliases, PATH lookup, reparse points, unsigned binaries and unexpected signers are denied.</summary>
internal static class MachineTrustedWinget
{
    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    internal static string ResolveExecutable()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Machine WinGet resolution requires Windows.");
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(programFiles) || !Path.IsPathFullyQualified(programFiles)) throw new IOException("The machine Program Files root is unavailable.");
        string root = Path.GetFullPath(Path.Combine(programFiles, "WindowsApps"));
        RejectReparse(root);
        string[] candidates;
        try
        {
            candidates = new PackageManager().FindPackagesForUser(string.Empty)
                .Where(IsDesktopAppInstaller)
                .Select(package => package.InstalledLocation?.Path)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.Combine(path!, "winget.exe"))
                .Where(File.Exists)
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw new IOException("The App Installer package catalog is unavailable.", exception);
        }
        foreach (string candidate in candidates)
        {
            try
            {
                string full = Path.GetFullPath(candidate);
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                RejectReparse(Path.GetDirectoryName(full)!); RejectReparse(full);
                if (IsMicrosoftTrusted(full)) return full;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        throw new IOException("No machine-trusted Microsoft App Installer WinGet executable is available.");
    }

    private static bool IsDesktopAppInstaller(Package package) =>
        string.Equals(package.Id.Name, "Microsoft.DesktopAppInstaller", StringComparison.Ordinal) &&
        string.Equals(package.Id.PublisherId, "8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase) &&
        !package.IsFramework &&
        !package.IsResourcePackage;

    internal static bool IsMicrosoftTrusted(string path)
    {
        if (!File.Exists(path) || !VerifyTrust(path)) return false;
        try
        {
#pragma warning disable SYSLIB0057
            using X509Certificate certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return certificate.Subject.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase);
        }
        catch (CryptographicException) { return false; }
    }

    private static void RejectReparse(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path)) throw new IOException("The expected machine App Installer path is unavailable.");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("A reparse point is not an accepted machine WinGet path.");
    }

    private static bool VerifyTrust(string path)
    {
        IntPtr pathPointer = Marshal.StringToCoTaskMemUni(path);
        WinTrustFileInfo fileInfo = new() { Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(), FilePath = pathPointer };
        IntPtr fileInfoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPointer, false);
            WinTrustData data = new() { Size = (uint)Marshal.SizeOf<WinTrustData>(), UiChoice = 2, UnionChoice = 1, FileInfo = fileInfoPointer, ProviderFlags = 0x1000 };
            return WinVerifyTrust(IntPtr.Zero, ActionGenericVerifyV2, ref data) == 0;
        }
        finally { Marshal.FreeHGlobal(fileInfoPointer); Marshal.FreeCoTaskMem(pathPointer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WinTrustFileInfo { public uint Size; public IntPtr FilePath; public IntPtr FileHandle; public IntPtr KnownSubject; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WinTrustData { public uint Size; public IntPtr PolicyCallbackData; public IntPtr SipClientData; public uint UiChoice; public uint RevocationChecks; public uint UnionChoice; public IntPtr FileInfo; public uint StateAction; public IntPtr StateData; public IntPtr UrlReference; public uint ProviderFlags; public uint UiContext; public IntPtr SignatureSettings; }
    [DllImport("wintrust.dll", SetLastError = true)] private static extern int WinVerifyTrust(IntPtr windowHandle, in Guid actionId, ref WinTrustData trustData);
}

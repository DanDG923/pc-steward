using System.Globalization;
using System.Text.RegularExpressions;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Provider.WinGet;

/// <summary>
/// FR-CE-04a: reads the release date the WinGet source gives for one exact package version, with
/// <c>winget show --id &lt;id&gt; --exact --version &lt;version&gt; --source winget</c>. WinGet's COM API has no release date, so this is
/// the only place it can be read. It is a query: nothing is installed, and the package ID and version are checked against
/// WinGet's own identifier and version characters before they are passed as separate arguments (never a command string). An
/// answer counts only if WinGet names the same package and version; anything else is <see cref="CeReleaseDateReadOutcome.Failed"/>,
/// which leaves the clock counting from first seen.
/// </summary>
public sealed partial class WingetReleaseDateSource : ICeReleaseDateSource
{
    private const int MaximumOutputLength = 65_536;
    private const string Source = "winget";
    private readonly IWingetProcess process;

    public WingetReleaseDateSource() : this(new WindowsWingetProcess()) { }

    internal WingetReleaseDateSource(IWingetProcess process) => this.process = process ?? throw new ArgumentNullException(nameof(process));

    /// <summary>Only the WinGet community source has release dates; the Microsoft Store source and Chocolatey don't.</summary>
    public bool Reads(string sourceId) => string.Equals(sourceId, Source, StringComparison.Ordinal);

    /// <summary>The fixed query, or null when the ID or version isn't one WinGet could have given.</summary>
    public static IReadOnlyList<string>? BuildArguments(string packageId, string version) =>
        UpdateJobSelection.IsWinGetPackageId(packageId) && VersionText().IsMatch(version ?? "")
            ? Array.AsReadOnly(new[] { "show", "--id", packageId, "--exact", "--version", version!, "--source", Source, "--disable-interactivity" })
            : null;

    public async Task<CeReleaseDateRead> ReadAsync(CeReleaseDateRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Reads(request.SourceId) || timeout <= TimeSpan.Zero || BuildArguments(request.PackageId, request.Version) is not { } arguments) return CeReleaseDateRead.Failed;
        WingetProcessResult result = await process.RunAsync(arguments, timeout, cancellationToken).ConfigureAwait(false);
        if (result.TimedOut || result.OutputLimitExceeded || result.ExitCode != 0) return CeReleaseDateRead.Failed;
        return Parse(result.StandardOutput, request.PackageId, request.Version);
    }

    /// <summary>
    /// Reads <c>winget show</c> output (English, as the rest of the WinGet connector requires). It must name the package
    /// (<c>Found … [id]</c>) and the version asked for (<c>Version: …</c>). Each <c>Release Date: yyyy-MM-dd</c> line is read, at any
    /// indent; if there are several, the earliest is used, because an earlier date can only make the clock stricter.
    /// </summary>
    public static CeReleaseDateRead Parse(string? output, string packageId, string version)
    {
        if (string.IsNullOrEmpty(output) || output.Length > MaximumOutputLength) return CeReleaseDateRead.Failed;
        // WinGet's progress spinner rewrites the line with carriage returns; keep only what each line finally shows.
        string[] lines = [.. output.Split('\n').Select(line => line.Split('\r').LastOrDefault(part => part.Trim().Length != 0) ?? "")];
        bool named = false, versioned = false;
        DateOnly? earliest = null;
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (FoundLine().Match(line.Trim()) is { Success: true } found && string.Equals(found.Groups["id"].Value, packageId, StringComparison.OrdinalIgnoreCase)) named = true;
            else if (line.StartsWith("Version:", StringComparison.Ordinal) && string.Equals(line["Version:".Length..].Trim(), version, StringComparison.OrdinalIgnoreCase)) versioned = true;
            else if (ReleaseDateLine().Match(line.Trim()) is { Success: true } dated)
            {
                if (!DateOnly.TryParseExact(dated.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)) return CeReleaseDateRead.Failed;
                if (earliest is null || date < earliest) earliest = date;
            }
        }

        if (!named || !versioned) return CeReleaseDateRead.Failed;
        return earliest is { } released ? CeReleaseDateRead.Dated(released) : CeReleaseDateRead.NoDate;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.+_-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionText();

    [GeneratedRegex(@"\AFound .{1,256} \[(?<id>[^\[\]\s]{1,256})\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex FoundLine();

    [GeneratedRegex(@"\ARelease Date:\s*(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseDateLine();
}

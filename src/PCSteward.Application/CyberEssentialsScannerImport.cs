using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>FR-CE-08: the vulnerability scanners whose exports PC Steward can read.</summary>
public enum CeScannerKind
{
    /// <summary>Tenable Nessus, <c>.nessus</c> (NessusClientData_v2).</summary>
    Nessus,
    /// <summary>Greenbone / OpenVAS XML report export.</summary>
    Greenbone
}

public enum CeScanSeverity
{
    Info,
    Low,
    Medium,
    High,
    Critical
}

/// <summary>One finding from an imported scanner report, as the report states it. Untrusted text: shown, never acted on.</summary>
public sealed record CeScanFinding(string Title, CeScanSeverity Severity, string Host, IReadOnlyList<string> Cves);

/// <summary>
/// FR-CE-08: an imported scanner report. <see cref="Hosts"/> are the hosts it covers; <see cref="MatchedHost"/> is the one taken as
/// this PC (its name matched), or null when none matched and every host's findings were kept.
/// </summary>
public sealed record CeScanReport(CeScannerKind Scanner, string FileName, DateTimeOffset? ScannedAtUtc, IReadOnlyList<string> Hosts, string? MatchedHost, IReadOnlyList<CeScanFinding> Findings);

/// <summary>Why an import was refused.</summary>
public enum CeScanImportError
{
    TooLarge,
    NotXml,
    UnknownFormat,
    NoFindings
}

/// <summary>
/// FR-CE-08 (second review item 3): reads a Nessus or Greenbone XML export the owner picked. The file is untrusted: no DTD, no
/// external entity or resolver, a size cap, and a cap on findings; only the fields below are read. Nothing is sent anywhere and
/// nothing is acted on.
/// </summary>
public static partial class CeScanReportParser
{
    public const long MaximumBytes = 64L * 1024 * 1024;
    public const int MaximumFindings = 20_000;
    private const int MaximumText = 300;

    public static string ImportLabel => "Import scanner report";
    public static string ImportHelp => "Compare these results with a Nessus (.nessus) or Greenbone (.xml) report you choose. The file is only read on this PC.";

    public static bool TryParse(string xml, string fileName, string? thisPcName, out CeScanReport? report, out CeScanImportError error)
    {
        report = null;
        error = CeScanImportError.NotXml;
        if (xml is null || xml.Length > MaximumBytes)
        {
            error = CeScanImportError.TooLarge;
            return false;
        }

        XmlDocument document = new() { XmlResolver = null, PreserveWhitespace = false };
        try
        {
            using StringReader text = new(xml);
            using XmlReader reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0, MaxCharactersInDocument = MaximumBytes,
                IgnoreComments = true, IgnoreProcessingInstructions = true
            });
            document.Load(reader);
        }
        catch (XmlException)
        {
            return false;
        }

        XmlElement? root = document.DocumentElement;
        (CeScannerKind Kind, DateTimeOffset? At, List<CeScanFinding> Findings)? read = root?.Name switch
        {
            "NessusClientData_v2" => ReadNessus(root),
            "report" => ReadGreenbone(root),
            _ => null
        };
        if (read is not { } parsed)
        {
            error = CeScanImportError.UnknownFormat;
            return false;
        }
        if (parsed.Findings.Count == 0)
        {
            error = CeScanImportError.NoFindings;
            return false;
        }

        string[] hosts = [.. parsed.Findings.Select(finding => finding.Host).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        string? matched = thisPcName is { Length: > 0 } ? hosts.FirstOrDefault(host => HostIs(host, thisPcName)) : null;
        IReadOnlyList<CeScanFinding> kept = matched is null ? parsed.Findings : [.. parsed.Findings.Where(finding => string.Equals(finding.Host, matched, StringComparison.OrdinalIgnoreCase))];
        report = new(parsed.Kind, Clean(fileName?[(fileName.LastIndexOfAny(['\\', '/']) + 1)..]) ?? "report", parsed.At, hosts, matched, kept);
        return true;
    }

    /// <summary>A host label is this PC when its first DNS label, or the whole label, is the PC's name.</summary>
    private static bool HostIs(string host, string pc)
    {
        int dot = host.IndexOf('.', StringComparison.Ordinal);
        string first = dot > 0 ? host[..dot] : host;
        return string.Equals(host, pc, StringComparison.OrdinalIgnoreCase) || (!IpAddress().IsMatch(host) && string.Equals(first, pc, StringComparison.OrdinalIgnoreCase));
    }

    private static (CeScannerKind, DateTimeOffset?, List<CeScanFinding>) ReadNessus(XmlElement root)
    {
        List<CeScanFinding> findings = [];
        DateTimeOffset? at = null;
        foreach (XmlElement host in root.SelectNodes("Report/ReportHost")?.OfType<XmlElement>() ?? [])
        {
            string name = HostName(host);
            DateTimeOffset? ended = NessusTime(host);
            if (ended is { } end && (at is null || end > at)) at = end;
            foreach (XmlElement item in host.SelectNodes("ReportItem")?.OfType<XmlElement>() ?? [])
            {
                if (findings.Count >= MaximumFindings) break;
                CeScanSeverity severity = item.GetAttribute("severity") switch
                {
                    "4" => CeScanSeverity.Critical, "3" => CeScanSeverity.High, "2" => CeScanSeverity.Medium, "1" => CeScanSeverity.Low, _ => CeScanSeverity.Info
                };
                if (Clean(item.GetAttribute("pluginName")) is not { } title) continue;
                findings.Add(new(title, severity, name, Cves(item.SelectNodes("cve"))));
            }
        }

        return (CeScannerKind.Nessus, at, findings);
    }

    private static string HostName(XmlElement host)
    {
        foreach (string tag in new[] { "netbios-name", "host-fqdn", "hostname" })
            if (Clean(host.SelectSingleNode($"HostProperties/tag[@name='{tag}']")?.InnerText) is { } named) return named;
        return Clean(host.GetAttribute("name")) ?? "unknown host";
    }

    private static DateTimeOffset? NessusTime(XmlElement host)
    {
        if (long.TryParse(host.SelectSingleNode("HostProperties/tag[@name='HOST_END_TIMESTAMP']")?.InnerText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds) && seconds > 0)
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        // "Tue Dec  8 10:00:00 2026" (local time of the scanner; read as UTC, to the day).
        string? text = host.SelectSingleNode("HostProperties/tag[@name='HOST_END']")?.InnerText;
        return text is not null && DateTime.TryParseExact(Regex.Replace(text.Trim(), @"\s+", " "), "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed)
            ? new DateTimeOffset(parsed, TimeSpan.Zero) : null;
    }

    private static (CeScannerKind, DateTimeOffset?, List<CeScanFinding>) ReadGreenbone(XmlElement root)
    {
        List<CeScanFinding> findings = [];
        foreach (XmlElement result in root.SelectNodes("//results/result")?.OfType<XmlElement>() ?? [])
        {
            if (findings.Count >= MaximumFindings) break;
            if (Clean(result.SelectSingleNode("name")?.InnerText) is not { } title) continue;
            XmlNode? hostNode = result.SelectSingleNode("host");
            string host = Clean(hostNode?.SelectSingleNode("hostname")?.InnerText) ?? Clean(hostNode?.ChildNodes.OfType<XmlText>().FirstOrDefault()?.Value) ?? "unknown host";
            findings.Add(new(title, GreenboneSeverity(result), host, Cves(result.SelectNodes("nvt/refs/ref[@type='cve']/@id"))));
        }

        DateTimeOffset? at = null;
        foreach (string path in new[] { "//scan_end", "//scan_start", "//creation_time" })
            if (DateTimeOffset.TryParse(root.SelectSingleNode(path)?.InnerText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset when)) { at = when; break; }
        return (CeScannerKind.Greenbone, at, findings);
    }

    /// <summary>The CVSS score where given (9+ critical, 7+ high, 4+ medium, above 0 low), else the threat label.</summary>
    private static CeScanSeverity GreenboneSeverity(XmlElement result)
    {
        if (double.TryParse(result.SelectSingleNode("severity")?.InnerText, NumberStyles.Float, CultureInfo.InvariantCulture, out double score))
            return score >= 9 ? CeScanSeverity.Critical : score >= 7 ? CeScanSeverity.High : score >= 4 ? CeScanSeverity.Medium : score > 0 ? CeScanSeverity.Low : CeScanSeverity.Info;
        return result.SelectSingleNode("threat")?.InnerText.Trim() switch
        {
            "Critical" => CeScanSeverity.Critical, "High" => CeScanSeverity.High, "Medium" => CeScanSeverity.Medium, "Low" => CeScanSeverity.Low, _ => CeScanSeverity.Info
        };
    }

    private static string[] Cves(XmlNodeList? nodes) =>
        nodes is null ? [] : [.. nodes.OfType<XmlNode>().Select(node => node.Value ?? node.InnerText).Select(value => value?.Trim() ?? "")
            .Where(value => CveId().IsMatch(value)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20)];

    /// <summary>Untrusted text: control characters removed, length capped, blank is null.</summary>
    internal static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string cleaned = new([.. text.Where(character => !char.IsControl(character))]);
        cleaned = cleaned.Trim();
        return cleaned.Length == 0 ? null : cleaned.Length > MaximumText ? cleaned[..MaximumText] : cleaned;
    }

    [GeneratedRegex(@"\ACVE-[0-9]{4}-[0-9]{4,7}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CveId();

    [GeneratedRegex(@"\A[0-9]{1,3}(\.[0-9]{1,3}){3}\z|:", RegexOptions.CultureInvariant)]
    private static partial Regex IpAddress();
}

/// <summary>One line of the comparison: a scanner finding and the PC Steward item it matched, if any.</summary>
public sealed record CeScanMatch(CeScanFinding Finding, string? PcStewardItem);

/// <summary>
/// FR-CE-08: the side-by-side view. <see cref="ScannerOnly"/> are high or critical findings PC Steward shows no waiting update for
/// (the ones that matter for the 14-day rule), naming the installed app where one matched; <see cref="Both"/> are findings that match something PC Steward shows; <see cref="PcStewardOnly"/>
/// are waiting updates the scanner didn't report. Lower-severity scanner-only findings are counted, not listed.
/// </summary>
public sealed record CeScanReconciliation(CeScanReport Report, IReadOnlyList<CeScanMatch> ScannerOnly, IReadOnlyList<CeScanMatch> Both, IReadOnlyList<string> PcStewardOnly, int LowerSeverityScannerOnly)
{
    public string Headline => ScannerOnly.Count == 0
        ? "The scanner found no high or critical issue that PC Steward doesn't show."
        : $"The scanner found {ScannerOnly.Count} high or critical {(ScannerOnly.Count == 1 ? "issue" : "issues")} that PC Steward doesn't show. Check each one.";

    /// <summary>Replaces the coverage disclaimer while a report is imported.</summary>
    public string SourceLine(CultureInfo culture) =>
        $"Compared with a {(Report.Scanner == CeScannerKind.Nessus ? "Nessus" : "Greenbone")} report, {Report.FileName}" +
        (Report.ScannedAtUtc is { } at ? $", scanned on {at.UtcDateTime.ToString("d MMMM yyyy", culture)}" : ", scan date not given") +
        (Report.MatchedHost is { } host ? $", for {host}." : $", covering {Report.Hosts.Count} {(Report.Hosts.Count == 1 ? "host" : "hosts")} (none named this PC).") +
        " Imported findings are evidence to review, not a verdict.";
}

/// <summary>
/// FR-CE-08: compares an imported report with what PC Steward shows. A finding matches a waiting app update or an installed app
/// when every distinctive word of the app's name is in the finding's title, and a Windows update when they name the same KB
/// number. Matching is a guide for the owner, never a verdict, and never changes a check's result.
/// </summary>
public static partial class CeScanReconciler
{
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "x64", "x86", "arm64", "bit", "64-bit", "32-bit", "en", "us", "gb", "the", "and", "for", "version", "edition", "update", "updates",
        "app", "apps", "inc", "ltd", "llc", "corporation", "corp", "(x64", "x64)", "setup", "installer"
    };

    public static CeScanReconciliation Reconcile(CeScanReport report, IReadOnlyList<CeOutstandingUpdate>? appUpdates, IReadOnlyList<CeInstalledApp>? apps, IReadOnlyList<CeWindowsPendingUpdate>? windowsPending)
    {
        ArgumentNullException.ThrowIfNull(report);
        List<(string Label, string[] Words, string? Kb, bool Waiting)> items = [];
        foreach (CeOutstandingUpdate update in appUpdates ?? []) items.Add(($"{update.Name} (update waiting)", Words(update.Name), null, true));
        foreach (CeWindowsPendingUpdate update in windowsPending ?? []) items.Add(($"{update.Title} (Windows update waiting)", [], Kb(update.Title), true));
        foreach (CeInstalledApp app in apps ?? []) items.Add(($"{app.Name} (installed)", Words(app.Name), null, false));

        List<CeScanMatch> scannerOnly = [], both = [];
        HashSet<string> matchedWaiting = new(StringComparer.Ordinal);
        int lower = 0;
        foreach (CeScanFinding finding in report.Findings.Where(finding => finding.Severity != CeScanSeverity.Info))
        {
            HashSet<string> title = [.. Words(finding.Title)];
            string? kb = Kb(finding.Title);
            bool Matches((string Label, string[] Words, string? Kb, bool Waiting) item) =>
                (item.Kb is not null && string.Equals(item.Kb, kb, StringComparison.OrdinalIgnoreCase)) || (item.Words.Length != 0 && item.Words.All(title.Contains));
            string? waiting = items.Where(item => item.Waiting).FirstOrDefault(Matches).Label;
            if (waiting is not null)
            {
                both.Add(new(finding, waiting));
                matchedWaiting.Add(waiting);
            }
            // A finding for an app PC Steward shows with no update waiting is still something PC Steward missed; the app is named.
            else if (finding.Severity >= CeScanSeverity.High) scannerOnly.Add(new(finding, items.Where(item => !item.Waiting).FirstOrDefault(Matches).Label));
            else lower++;
        }

        string[] stewardOnly = [.. items.Where(item => item.Waiting && !matchedWaiting.Contains(item.Label)).Select(item => item.Label)];
        return new(report, [.. scannerOnly.OrderByDescending(match => match.Finding.Severity).ThenBy(match => match.Finding.Title, StringComparer.CurrentCultureIgnoreCase)],
            both, stewardOnly, lower);
    }

    /// <summary>Lower-case words of a name, without numbers, short words and generic words.</summary>
    internal static string[] Words(string? name) => name is null ? [] :
        [.. WordPattern().Matches(name.ToLowerInvariant()).Select(match => match.Value).Where(word => word.Length >= 3 && !word.All(char.IsDigit) && !Ignored.Contains(word)).Distinct(StringComparer.Ordinal)];

    private static string? Kb(string? text) => text is null ? null : KbPattern().Match(text) is { Success: true } match ? match.Value.ToUpperInvariant() : null;

    [GeneratedRegex(@"[a-z0-9+#]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\bKB[0-9]{6,8}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KbPattern();
}

/// <summary>FR-CE-08: the words the page and report use for the comparison.</summary>
public static class CeScanText
{
    public static string SeverityLabel(CeScanSeverity severity) => severity switch
    {
        CeScanSeverity.Critical => "Critical",
        CeScanSeverity.High => "High",
        CeScanSeverity.Medium => "Medium",
        CeScanSeverity.Low => "Low",
        _ => "Information"
    };

    public static string Detail(CeScanMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        string where = "Reported for " + match.Finding.Host + (match.Finding.Cves.Count == 0 ? "" : " (" + string.Join(", ", match.Finding.Cves.Take(5)) + (match.Finding.Cves.Count > 5 ? ", …" : "") + ")");
        return match.PcStewardItem is { } item
            ? $"{where}. PC Steward shows {item} with no update waiting."
            : $"{where}. PC Steward shows nothing for this.";
    }

    public static string Summary(CeScanReconciliation scan)
    {
        ArgumentNullException.ThrowIfNull(scan);
        string matched = scan.Both.Count == 1 ? "1 finding matches" : $"{scan.Both.Count} findings match";
        string lower = scan.LowerSeverityScannerOnly == 0 ? "" : $" {scan.LowerSeverityScannerOnly} lower-severity {(scan.LowerSeverityScannerOnly == 1 ? "finding isn't" : "findings aren't")} listed.";
        return $"{matched} something PC Steward shows. {scan.PcStewardOnly.Count} waiting {(scan.PcStewardOnly.Count == 1 ? "update wasn't" : "updates weren't")} reported by the scanner.{lower} Matching is by name and KB number, so check each line yourself.";
    }
}

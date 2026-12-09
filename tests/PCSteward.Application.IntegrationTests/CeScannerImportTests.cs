using System.Globalization;
using PCSteward.Domain;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-CE-08 (second review item 3): an imported Nessus or Greenbone report is read as untrusted data and compared with PC Steward's
/// results. Findings are evidence to review; the comparison replaces the coverage disclaimer but never changes a check.
/// </summary>
[TestClass]
public sealed class CeScannerImportTests
{
    private static readonly string[] NessusHosts = ["DAN-PC", "OTHER-PC"];
    private static readonly string[] FirefoxCves = ["CVE-2026-1001"];
    private static readonly string[] VlcCves = ["CVE-2026-2001"];
    private static readonly string[] BothSides = ["Mozilla Firefox (x64 en-GB) (update waiting)", "2026-11 Cumulative Update for Windows 11 Version 25H2 (KB5070000) (Windows update waiting)"];
    private static readonly string[] StewardOnly = ["VLC media player (update waiting)"];

    private const string Nessus = """
        <?xml version="1.0" ?>
        <NessusClientData_v2>
          <Report name="Office">
            <ReportHost name="192.168.1.20">
              <HostProperties>
                <tag name="HOST_END_TIMESTAMP">1796025600</tag>
                <tag name="netbios-name">DAN-PC</tag>
              </HostProperties>
              <ReportItem port="0" severity="3" pluginID="1" pluginName="Mozilla Firefox &lt; 146.0.1 Multiple Vulnerabilities"><cve>CVE-2026-1001</cve><cve>not-a-cve</cve></ReportItem>
              <ReportItem port="0" severity="4" pluginID="2" pluginName="7-Zip &lt; 25.01 Code Execution"><cve>CVE-2026-1002</cve></ReportItem>
              <ReportItem port="0" severity="3" pluginID="3" pluginName="KB5070000: Windows 11 version 25H2 Security Update (November 2026)" />
              <ReportItem port="445" severity="2" pluginID="4" pluginName="SMB Signing not required" />
              <ReportItem port="0" severity="0" pluginID="5" pluginName="OS Identification" />
            </ReportHost>
            <ReportHost name="192.168.1.30">
              <HostProperties><tag name="netbios-name">OTHER-PC</tag></HostProperties>
              <ReportItem port="0" severity="4" pluginID="6" pluginName="Something on another PC" />
            </ReportHost>
          </Report>
        </NessusClientData_v2>
        """;

    private const string Greenbone = """
        <report id="r1" format_id="a994b278" extension="xml" content_type="text/xml">
          <creation_time>2026-12-07T09:00:00Z</creation_time>
          <report id="r1">
            <scan_start>2026-12-07T09:00:00Z</scan_start>
            <results start="1" max="2">
              <result id="1"><name>VLC Media Player Multiple Vulnerabilities (Windows)</name><host>192.168.1.20<hostname>dan-pc.home</hostname></host>
                <nvt oid="1.3.6"><refs><ref type="cve" id="CVE-2026-2001"/><ref type="url" id="https://example.invalid"/></refs></nvt><threat>High</threat><severity>8.8</severity></result>
              <result id="2"><name>TCP timestamps</name><host>192.168.1.20<hostname>dan-pc.home</hostname></host><threat>Log</threat><severity>0.0</severity></result>
            </results>
          </report>
        </report>
        """;

    [TestMethod]
    [TestCategory("FR-CE-08")]
    public void ANessusReportIsReadForThisPcOnly()
    {
        Assert.IsTrue(CeScanReportParser.TryParse(Nessus, @"C:\Users\Dan\scan.nessus", "DAN-PC", out CeScanReport? report, out _));
        Assert.AreEqual(CeScannerKind.Nessus, report!.Scanner);
        Assert.AreEqual("scan.nessus", report.FileName);
        Assert.AreEqual("DAN-PC", report.MatchedHost);
        CollectionAssert.AreEquivalent(NessusHosts, report.Hosts.ToArray());
        Assert.HasCount(5, report.Findings, "only this PC's findings");
        Assert.AreEqual(CeScanSeverity.Critical, report.Findings.Single(finding => finding.Title.StartsWith("7-Zip", StringComparison.Ordinal)).Severity);
        CollectionAssert.AreEqual(FirefoxCves, report.Findings[0].Cves.ToArray(), "only well-formed CVE IDs");
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1796025600), report.ScannedAtUtc);
    }

    [TestMethod]
    [TestCategory("FR-CE-08")]
    public void AGreenboneReportIsReadAndHostsMatchByTheirFirstLabel()
    {
        Assert.IsTrue(CeScanReportParser.TryParse(Greenbone, "report.xml", "DAN-PC", out CeScanReport? report, out _));
        Assert.AreEqual(CeScannerKind.Greenbone, report!.Scanner);
        Assert.AreEqual("dan-pc.home", report.MatchedHost);
        Assert.AreEqual(CeScanSeverity.High, report.Findings[0].Severity);
        CollectionAssert.AreEqual(VlcCves, report.Findings[0].Cves.ToArray());
        Assert.AreEqual(CeScanSeverity.Info, report.Findings[1].Severity);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero), report.ScannedAtUtc);
    }

    [TestMethod]
    [TestCategory("FR-CE-08")]
    public void UntrustedFilesAreRefusedSafely()
    {
        const string entity = """<?xml version="1.0"?><!DOCTYPE r [<!ENTITY x SYSTEM "file:///c:/windows/win.ini">]><NessusClientData_v2>&x;</NessusClientData_v2>""";
        Assert.IsFalse(CeScanReportParser.TryParse(entity, "a.nessus", null, out _, out CeScanImportError error));
        Assert.AreEqual(CeScanImportError.NotXml, error, "no DTD, no external entity");
        Assert.IsFalse(CeScanReportParser.TryParse("not xml", "a.xml", null, out _, out error));
        Assert.AreEqual(CeScanImportError.NotXml, error);
        Assert.IsFalse(CeScanReportParser.TryParse("<html><body/></html>", "a.xml", null, out _, out error));
        Assert.AreEqual(CeScanImportError.UnknownFormat, error);
        Assert.IsFalse(CeScanReportParser.TryParse("<NessusClientData_v2><Report/></NessusClientData_v2>", "a.nessus", null, out _, out error));
        Assert.AreEqual(CeScanImportError.NoFindings, error);
    }

    [TestMethod]
    [TestCategory("FR-CE-08")]
    public void TheComparisonShowsWhatEachSideMissed()
    {
        Assert.IsTrue(CeScanReportParser.TryParse(Nessus, "scan.nessus", "DAN-PC", out CeScanReport? report, out _));
        DateTimeOffset now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        CeOutstandingUpdate[] waiting =
        [
            new("winget", "Mozilla.Firefox", "Mozilla Firefox (x64 en-GB)", "146.0", "146.0.1", now),
            new("winget", "VideoLAN.VLC", "VLC media player", "3.0.20", "3.0.21", now)
        ];
        CeInstalledApp[] apps = [new("7-Zip 24.08 (x64)", "24.08"), new("Mozilla Firefox (x64 en-GB)", "146.0")];
        CeWindowsPendingUpdate[] windows = [new("2026-11 Cumulative Update for Windows 11 Version 25H2 (KB5070000)", now.AddDays(-3), false)];
        CeScanReconciliation scan = CeScanReconciler.Reconcile(report!, waiting, apps, windows);

        Assert.HasCount(1, scan.ScannerOnly, "7-Zip: installed, but PC Steward shows no update waiting");
        Assert.AreEqual("7-Zip 24.08 (x64) (installed)", scan.ScannerOnly[0].PcStewardItem);
        StringAssert.Contains(CeScanText.Detail(scan.ScannerOnly[0]), "with no update waiting");
        CollectionAssert.AreEquivalent(BothSides,
            scan.Both.Select(match => match.PcStewardItem).ToArray());
        CollectionAssert.AreEqual(StewardOnly, scan.PcStewardOnly.ToArray());
        Assert.AreEqual(1, scan.LowerSeverityScannerOnly, "SMB signing (medium) is counted, not listed; information is left out");
        StringAssert.StartsWith(scan.SourceLine(CultureInfo.GetCultureInfo("en-GB")), "Compared with a Nessus report, scan.nessus, scanned on ");
    }

    [TestMethod]
    [TestCategory("FR-CE-08")]
    public void TheReportCarriesTheComparisonInsteadOfTheDisclaimer()
    {
        Assert.IsTrue(CeScanReportParser.TryParse(Nessus, "scan.nessus", "DAN-PC", out CeScanReport? imported, out _));
        CeScanReconciliation scan = CeScanReconciler.Reconcile(imported!, [], [], []);
        DateTimeOffset at = new(2026, 12, 8, 14, 30, 0, TimeSpan.Zero);
        CeEvidenceInput input = new("DAN-PC", "0.1.22", null, at, CeReadinessRules.Evaluate(new CeDeviceFacts(), at), null, [], null, scan);
        string html = CeEvidenceReportBuilder.Build(input, CultureInfo.GetCultureInfo("en-GB"), TimeZoneInfo.Utc).Html;
        Assert.IsFalse(html.Contains(System.Net.WebUtility.HtmlEncode(CeReadinessPresenter.CoverageDisclaimer), StringComparison.Ordinal));
        StringAssert.Contains(html, "Compared with a vulnerability scan");
        StringAssert.Contains(html, "Mozilla Firefox &lt; 146.0.1 Multiple Vulnerabilities", "scanner text is encoded");
    }
}

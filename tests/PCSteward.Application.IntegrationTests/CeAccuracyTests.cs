using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Application.IntegrationTests;

/// <summary>FR-CE-11: PC Steward scored against an imported scan, and any score in plain words.</summary>
[TestClass]
public sealed class CeAccuracyTests
{
    private static CeScanMatch Finding(string title, string? item = null) => new(new(title, CeScanSeverity.High, "DAN-PC", []), item);

    private static CeScanReconciliation Scan(CeScanMatch[] scannerOnly, CeScanMatch[] both, string[] pcStewardOnly) =>
        new(new(CeScannerKind.Nessus, "scan.nessus", null, ["DAN-PC"], "DAN-PC", []), scannerOnly, both, pcStewardOnly, 0);

    [TestMethod]
    [TestCategory("FR-CE-11")]
    public void ScanFindingsShownAgreeMissedOnesAreMissedAndUnreportedUpdatesAreExtra()
    {
        CeScanReconciliation scan = Scan([Finding("7-Zip < 24.09")], [Finding("Mozilla Firefox < 133", "Mozilla Firefox"), Finding("KB5048685", "2024-12 Cumulative Update")], ["Notepad++"]);
        IReadOnlyList<AccuracyCase> cases = CeScanAccuracy.Cases(scan);
        Assert.AreEqual(new AccuracyScore(2, 0, 0, 1, 1, 0), AccuracyScore.Of(cases));
        Assert.AreEqual("PC Steward showed 2 of the scanner's 3 high or critical findings (67%). 1 waiting update wasn't in the scan.", CeScanAccuracy.Line(scan));
        StringAssert.Contains(AccuracyText.ToInspect(cases), "Missed: 7-Zip < 24.09 (detected nothing, reference 7-Zip < 24.09)");
        StringAssert.Contains(AccuracyText.ToInspect(cases), "Extra: Notepad++");
        Assert.IsFalse(AccuracyText.ToInspect(cases).Contains("Firefox", StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("FR-CE-11")]
    public void AMatchedLowerSeverityFindingIsNeitherAnAgreementNorExtra()
    {
        // Codex review on PR #196: a matched medium finding must not lift the high-or-critical score.
        CeScanMatch medium = new(new("Notepad++ < 8.7", CeScanSeverity.Medium, "DAN-PC", []), "Notepad++");
        CeScanReconciliation scan = Scan([Finding("7-Zip < 24.09")], [medium], []);
        Assert.AreEqual(new AccuracyScore(0, 0, 0, 1, 0, 0), AccuracyScore.Of(CeScanAccuracy.Cases(scan)));
        Assert.AreEqual("PC Steward showed 0 of the scanner's 1 high or critical finding (0%).", CeScanAccuracy.Line(scan));
    }

    [TestMethod]
    [TestCategory("FR-CE-11")]
    public void AnEmptyComparisonSaysSoRatherThanAPercentage()
    {
        Assert.AreEqual("The scanner reported no high or critical findings to compare.", CeScanAccuracy.Line(Scan([], [], [])));
        Assert.AreEqual("0 scored: 0 agree, 0 disagree, 0 unknown, 0 missed, 0 extra, 0 neither found. Agreement n/a, found n/a, correct n/a.", AccuracyText.Summary(AccuracyScore.Of(Array.Empty<AccuracyOutcome>())));
    }
}

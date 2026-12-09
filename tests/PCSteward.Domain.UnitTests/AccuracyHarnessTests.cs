using System.Globalization;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCSteward.Domain;

namespace PCSteward.Domain.UnitTests;

/// <summary>
/// FR-CE-11: the accuracy harness. One scorer turns a detector's answer and a reference answer into an outcome, and counts them
/// the same way for every check; the end-of-support list is scored against a hand-checked corpus of real installed-app names.
/// </summary>
[TestClass]
public sealed class AccuracyHarnessTests
{
    [TestMethod]
    [TestCategory("FR-CE-11")]
    [DataRow("Python 3.10", "Python 3.10", false, AccuracyOutcome.Agrees)]
    [DataRow("python 3.10 ", "Python 3.10", false, AccuracyOutcome.Agrees)]
    [DataRow("Python 3.9", "Python 3.10", false, AccuracyOutcome.Disagrees)]
    [DataRow(null, "Python 3.10", false, AccuracyOutcome.Missed)]
    [DataRow(null, "Python 3.10", true, AccuracyOutcome.Unknown)]
    [DataRow("Python 3.10", null, false, AccuracyOutcome.Extra)]
    [DataRow(" ", null, false, AccuracyOutcome.NeitherFound)]
    [DataRow(null, null, true, AccuracyOutcome.NeitherFound)]
    public void AnswersAreScoredTheSameWayEverywhere(string? detected, string? reference, bool unsure, AccuracyOutcome expected) =>
        Assert.AreEqual(expected, AccuracyScoring.Compare(detected, reference, unsure));

    [TestMethod]
    [TestCategory("FR-CE-11")]
    [DataRow("1.2.0", "1.2", AccuracyOutcome.Agrees)]
    [DataRow("1.3", "1.2", AccuracyOutcome.Disagrees)]
    [DataRow(null, "1.2", AccuracyOutcome.Unknown)]
    [DataRow("1.2", null, AccuracyOutcome.Extra)]
    [DataRow(null, null, AccuracyOutcome.NeitherFound)]
    public void VersionsAgreeUnderPcStewardsOwnComparison(string? detected, string? reference, AccuracyOutcome expected) =>
        Assert.AreEqual(expected, AccuracyScoring.CompareVersions(detected, reference));

    [TestMethod]
    [TestCategory("FR-CE-11")]
    public void TheScoreCountsEachOutcomeAndLeavesEmptyMeasuresUnset()
    {
        AccuracyScore score = AccuracyScore.Of([AccuracyOutcome.Agrees, AccuracyOutcome.Agrees, AccuracyOutcome.Agrees, AccuracyOutcome.Disagrees, AccuracyOutcome.Unknown, AccuracyOutcome.Missed, AccuracyOutcome.Extra, AccuracyOutcome.NeitherFound]);
        Assert.AreEqual(new AccuracyScore(3, 1, 1, 1, 1, 1), score);
        Assert.AreEqual(8, score.Total);
        Assert.AreEqual(75, score.AgreementPercent);
        Assert.AreEqual(50, score.FoundPercent);
        Assert.AreEqual(60, score.CorrectPercent);
        Assert.IsFalse(score.Perfect);

        AccuracyScore empty = AccuracyScore.Of(Array.Empty<AccuracyOutcome>());
        Assert.IsNull(empty.AgreementPercent);
        Assert.IsNull(empty.FoundPercent);
        Assert.IsNull(empty.CorrectPercent);
        Assert.IsTrue(empty.Perfect);
    }

    [TestMethod]
    [TestCategory("FR-CE-11")]
    public void TheEndOfSupportListMatchesTheCorpus()
    {
        using JsonDocument corpus = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Accuracy", "end-of-support-corpus.json")));
        DateOnly scoredOn = DateOnly.Parse(corpus.RootElement.GetProperty("scoredOn").GetString()!, CultureInfo.InvariantCulture);
        List<AccuracyCase> cases = [];
        foreach (JsonElement item in corpus.RootElement.GetProperty("cases").EnumerateArray())
        {
            CeInstalledApp app = new(item.GetProperty("name").GetString()!, item.GetProperty("version").GetString());
            string? detected = CeEndOfLifeCatalog.Unsupported([app], scoredOn).SingleOrDefault()?.Entry.Product;
            string? expected = item.GetProperty("expected").GetString();
            cases.Add(new($"{app.Name} {app.Version}", AccuracyScoring.Compare(detected, expected), detected, expected));
        }
        AccuracyScore score = AccuracyScore.Of(cases);
        string inspect = string.Join(Environment.NewLine, cases.Where(item => item.Outcome is not (AccuracyOutcome.Agrees or AccuracyOutcome.NeitherFound))
            .Select(item => $"{item.Outcome}: {item.Subject} (list says {item.Detected ?? "nothing"}, corpus says {item.Reference ?? "nothing"})"));
        Assert.IsTrue(score.Perfect, inspect);
        Assert.IsGreaterThanOrEqualTo(45, score.Total);
        Assert.IsGreaterThanOrEqualTo(30, score.Agrees, "the corpus exercises most entries");
    }
}

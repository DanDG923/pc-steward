using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-CE-05 (ADR-037): the words around a one-click fix. The confirmation says exactly what changes and how to undo it, and the
/// result after the fresh check never claims a fix the check doesn't confirm.
/// </summary>
[TestClass]
public sealed class CeFixPresentationTests
{
    private static CeCheckResult Result(CeCheckId id, CeCheckOutcome outcome, CeReason reason) => new(id, CeCheckResult.ControlOf(id), outcome, reason, []);

    [TestMethod]
    public void EveryFixSaysWhatChangesAndHowToUndoIt()
    {
        foreach (CeFixId fix in CeFixCatalog.All)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(CeFixPresenter.Name(fix)));
            Assert.IsFalse(string.IsNullOrWhiteSpace(CeFixPresenter.Change(fix)));
            StringAssert.StartsWith(CeFixPresenter.Undo(fix), "To undo:");
        }
        StringAssert.Contains(CeFixPresenter.Change(CeFixId.UacOn), "restart");
        Assert.AreEqual("Change this setting?", CeFixPresenter.ConfirmTitle([CeFixId.AutoPlayOff]));
        Assert.AreEqual("Change 2 settings?", CeFixPresenter.ConfirmTitle([CeFixId.AutoPlayOff, CeFixId.UacOn]));
        Assert.AreEqual("Fix 3 settings", CeFixPresenter.FixAllLabel(3));
    }

    [TestMethod]
    public void AFailingFindingWithASafeFixCarriesItOnItsRow()
    {
        CeCheckRow autoPlay = CeReadinessPresenter.Row(Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Fail, CeReason.AutoPlayEnabled));
        Assert.AreEqual(CeFixId.AutoPlayOff, autoPlay.OneClickFix);
        Assert.IsNotNull(autoPlay.HowToFix, "the guided steps stay alongside the button");
        Assert.IsNull(CeReadinessPresenter.Row(Result(CeCheckId.FirewallOn, CeCheckOutcome.Fail, CeReason.ProfilesOff)).OneClickFix);
        Assert.IsNull(CeReadinessPresenter.Row(Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled)).OneClickFix);
    }

    [TestMethod]
    public void ARunThatNeverReachedTheHelperSaysNothingChanged()
    {
        CeFixResultPresentation declined = CeFixPresenter.Result(new(CeFixRunOutcome.ElevationDeclined, []), null);
        Assert.AreEqual("Nothing changed", declined.Title);
        CeFixResultPresentation notStarted = CeFixPresenter.Result(new(CeFixRunOutcome.NotStarted, []), null);
        Assert.AreEqual("Nothing changed", notStarted.Title);
        StringAssert.Contains(notStarted.Body, "installed, signed PC Steward");
        CeFixResultPresentation lost = CeFixPresenter.Result(new(CeFixRunOutcome.NoValidAnswer, []), null);
        Assert.AreEqual("Couldn't confirm the change", lost.Title);
        Assert.AreEqual(StatusTone.Attention, lost.Tone);
    }

    [TestMethod]
    public void TheResultFollowsTheFreshCheckNotTheHelpersWord()
    {
        CeFixRun run = new(CeFixRunOutcome.Completed, [new(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied), new(CeFixId.UacOn, CeFixApplyOutcome.AppliedRestartNeeded)]);
        CeCheckResult[] fixedAfter = [Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Pass, CeReason.AutoPlayDisabled), Result(CeCheckId.UacOn, CeCheckOutcome.Pass, CeReason.UacEnabled)];
        CeFixResultPresentation done = CeFixPresenter.Result(run, fixedAfter);
        Assert.AreEqual("Settings fixed", done.Title);
        Assert.AreEqual(StatusTone.Attention, done.Tone, "a restart is still needed");
        StringAssert.Contains(done.Body, "Restart the PC to finish");

        CeCheckResult[] setBack = [Result(CeCheckId.AutoPlayOff, CeCheckOutcome.Fail, CeReason.AutoPlayEnabled), Result(CeCheckId.UacOn, CeCheckOutcome.Pass, CeReason.UacEnabled)];
        CeFixResultPresentation partly = CeFixPresenter.Result(run, setBack);
        Assert.AreEqual("1 of 2 fixed", partly.Title);
        Assert.AreEqual(StatusTone.Critical, partly.Tone);
        Assert.AreEqual(CeFixVerdict.StillFailing, partly.Lines[0].Verdict);

        CeFixResultPresentation unread = CeFixPresenter.Result(new(CeFixRunOutcome.Completed, [new(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied)]), null);
        Assert.AreEqual("Not fixed", unread.Title);
        Assert.AreEqual(CeFixVerdict.NotConfirmed, unread.Lines.Single().Verdict);
    }
}

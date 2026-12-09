using PCSteward.Domain;
using PCSteward.Provider.WinGet;

namespace PCSteward.Application.IntegrationTests;

/// <summary>
/// FR-CE-04a: the 14-day clock starts from the release date WinGet gives for the version first seen. The date is read with a
/// fixed <c>winget show</c> query, counts only when WinGet names the same package and version, is asked once per version, and
/// anything that goes wrong leaves the clock counting from first seen.
/// </summary>
[TestClass]
public sealed class CeReleaseDateTests
{
    private static readonly string[] ExpectedQuery = ["show", "--id", "Mozilla.Firefox", "--exact", "--version", "133.0", "--source", "winget", "--disable-interactivity"];
    private static readonly string[] ExpectedAsked = ["A.Dated", "B.None", "C.Fails"];
    private const string Shown = "Found Mozilla Firefox (x64 en-GB) [Mozilla.Firefox.en-GB]\r\nVersion: 133.0\r\nPublisher: Mozilla\r\nRelease Date: 2024-11-26\r\nInstaller:\r\n  Installer Type: exe\r\n";

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    public void TheQueryIsFixedAndRefusesAnythingWinGetCouldNotHaveGiven()
    {
        CollectionAssert.AreEqual(ExpectedQuery,
            WingetReleaseDateSource.BuildArguments("Mozilla.Firefox", "133.0")!.ToArray());
        Assert.IsNull(WingetReleaseDateSource.BuildArguments("--force", "1.0"), "an ID that reads as an option");
        Assert.IsNull(WingetReleaseDateSource.BuildArguments("Contoso.App", "-1.0"), "a version that reads as an option");
        Assert.IsNull(WingetReleaseDateSource.BuildArguments("Contoso App", "1.0"));
        Assert.IsNull(WingetReleaseDateSource.BuildArguments("Contoso.App", "1.0 --silent"));
        Assert.IsNull(WingetReleaseDateSource.BuildArguments("Contoso.App", ""));
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    public void TheDateCountsOnlyWhenWinGetNamesTheSamePackageAndVersion()
    {
        Assert.AreEqual(CeReleaseDateRead.Dated(new(2024, 11, 26)), WingetReleaseDateSource.Parse(Shown, "Mozilla.Firefox.en-GB", "133.0"));
        Assert.AreEqual(CeReleaseDateRead.Dated(new(2024, 11, 26)), WingetReleaseDateSource.Parse("   - \r   \\ \r" + Shown, "mozilla.firefox.en-gb", "133.0"), "spinner and case");
        Assert.AreEqual(CeReleaseDateRead.Failed, WingetReleaseDateSource.Parse(Shown, "Mozilla.Firefox", "133.0"), "another package");
        Assert.AreEqual(CeReleaseDateRead.Failed, WingetReleaseDateSource.Parse(Shown, "Mozilla.Firefox.en-GB", "134.0"), "another version");
        Assert.AreEqual(CeReleaseDateRead.NoDate, WingetReleaseDateSource.Parse(Shown.Replace("Release Date: 2024-11-26\r\n", "", StringComparison.Ordinal), "Mozilla.Firefox.en-GB", "133.0"));
        Assert.AreEqual(CeReleaseDateRead.Failed, WingetReleaseDateSource.Parse(Shown.Replace("2024-11-26", "2024-13-40", StringComparison.Ordinal), "Mozilla.Firefox.en-GB", "133.0"), "an impossible date");
        Assert.AreEqual(CeReleaseDateRead.Dated(new(2024, 11, 20)), WingetReleaseDateSource.Parse(Shown + "  Release Date: 2024-11-20\r\n", "Mozilla.Firefox.en-GB", "133.0"), "the earliest of several");
        Assert.AreEqual(CeReleaseDateRead.Failed, WingetReleaseDateSource.Parse("No package found matching input criteria.", "Mozilla.Firefox.en-GB", "133.0"));
        Assert.AreEqual(CeReleaseDateRead.Failed, WingetReleaseDateSource.Parse(null, "Mozilla.Firefox.en-GB", "133.0"));
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    public async Task OnlyTheWinGetSourceIsAskedAndAFailedRunGivesNoDate()
    {
        FakeProcess process = new(new WingetProcessResult(0, Shown, "", false));
        WingetReleaseDateSource source = new(process);
        Assert.IsTrue(source.Reads("winget"));
        Assert.IsFalse(source.Reads("msstore"));
        Assert.IsFalse(source.Reads("chocolatey"));
        Assert.AreEqual(CeReleaseDateRead.Dated(new(2024, 11, 26)), await source.ReadAsync(new("winget", "Mozilla.Firefox.en-GB", "133.0"), TimeSpan.FromSeconds(5), CancellationToken.None));
        CollectionAssert.AreEqual(WingetReleaseDateSource.BuildArguments("Mozilla.Firefox.en-GB", "133.0")!.ToArray(), process.Arguments.Single());

        Assert.AreEqual(CeReleaseDateRead.Failed, await source.ReadAsync(new("msstore", "9NBLGGH4NNS1", "1.0"), TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.AreEqual(CeReleaseDateRead.Failed, await new WingetReleaseDateSource(new FakeProcess(new WingetProcessResult(1, Shown, "", false))).ReadAsync(new("winget", "Mozilla.Firefox.en-GB", "133.0"), TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.AreEqual(CeReleaseDateRead.Failed, await new WingetReleaseDateSource(new FakeProcess(new WingetProcessResult(-1, Shown, "", true))).ReadAsync(new("winget", "Mozilla.Firefox.en-GB", "133.0"), TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.HasCount(1, process.Arguments, "the Store request never started WinGet");
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    public async Task AnswersAreSavedOnceAndFailuresAreAskedAgainNextTime()
    {
        CeReleaseDateRequest[] requests =
        [
            new("winget", "A.Dated", "1.1"), new("winget", "B.None", "2.0"), new("winget", "C.Fails", "3.0"),
            new("msstore", "D.Store", "4.0"), new("winget", "A.Dated", "1.1")
        ];
        ScriptedSource source = new(new()
        {
            ["A.Dated"] = CeReleaseDateRead.Dated(new(2026, 11, 20)), ["B.None"] = CeReleaseDateRead.NoDate, ["C.Fails"] = CeReleaseDateRead.Failed
        });
        List<CeReleaseDateAnswer> saved = [];
        int count = await CeReleaseDateRefresh.FillAsync(_ => Task.FromResult<IReadOnlyList<CeReleaseDateRequest>>(requests), source,
            (answers, _) => { saved.AddRange(answers); return Task.CompletedTask; }, TimeProvider.System, CancellationToken.None);

        Assert.AreEqual(2, count);
        CollectionAssert.AreEqual(ExpectedAsked, source.Asked, "each version once; the Store isn't asked");
        Assert.AreEqual(new DateOnly(2026, 11, 20), saved.Single(answer => answer.Request.PackageId == "A.Dated").ReleasedOn);
        Assert.IsNull(saved.Single(answer => answer.Request.PackageId == "B.None").ReleasedOn, "'no date' is saved so it isn't asked again");
        Assert.IsFalse(saved.Any(answer => answer.Request.PackageId == "C.Fails"), "a failure isn't saved");
    }

    [TestMethod]
    [TestCategory("FR-CE-04a")]
    public async Task ReadsStopAtTheLimitAndNothingHereStopsTheClockBeingRead()
    {
        CeReleaseDateRequest[] many = [.. Enumerable.Range(0, 40).Select(index => new CeReleaseDateRequest("winget", $"App.N{index}", "1.0"))];
        ScriptedSource source = new([]);
        await CeReleaseDateRefresh.FillAsync(_ => Task.FromResult<IReadOnlyList<CeReleaseDateRequest>>(many), source, (_, _) => Task.CompletedTask, TimeProvider.System, CancellationToken.None);
        Assert.HasCount(CeReleaseDateRefresh.MaximumReadsPerCheck, source.Asked);

        CeOutstandingUpdate[] clock = [new("winget", "A", "A", "1", "2", DateTimeOffset.UnixEpoch)];
        IReadOnlyList<CeOutstandingUpdate> read = await CeReleaseDateRefresh.ReadClockAsync(_ => throw new InvalidOperationException("store locked"), source,
            (_, _) => Task.CompletedTask, _ => Task.FromResult<IReadOnlyList<CeOutstandingUpdate>>(clock), CancellationToken.None);
        Assert.AreSame(clock, read);
        read = await CeReleaseDateRefresh.ReadClockAsync(_ => Task.FromResult<IReadOnlyList<CeReleaseDateRequest>>([new("winget", "A.Dated", "1")]),
            new ScriptedSource(new() { ["A.Dated"] = CeReleaseDateRead.NoDate }), (_, _) => throw new InvalidOperationException("save refused"),
            _ => Task.FromResult<IReadOnlyList<CeOutstandingUpdate>>(clock), CancellationToken.None);
        Assert.AreSame(clock, read, "a save that fails still reads the clock");
    }

    private sealed class ScriptedSource(Dictionary<string, CeReleaseDateRead> answers) : ICeReleaseDateSource
    {
        public List<string> Asked { get; } = [];
        public bool Reads(string sourceId) => sourceId == "winget";
        public Task<CeReleaseDateRead> ReadAsync(CeReleaseDateRequest request, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Asked.Add(request.PackageId);
            return Task.FromResult(answers.GetValueOrDefault(request.PackageId, CeReleaseDateRead.NoDate));
        }
    }

    private sealed class FakeProcess(WingetProcessResult result) : IWingetProcess
    {
        public List<string[]> Arguments { get; } = [];
        public Task<WingetProcessResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Arguments.Add([.. arguments]);
            return Task.FromResult(result);
        }
    }
}

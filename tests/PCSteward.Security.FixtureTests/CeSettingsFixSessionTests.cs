using System.IO.Pipes;
using System.Text;
using PCSteward.Domain;
using PCSteward.Execution;

namespace PCSteward.Security.FixtureTests;

/// <summary>
/// FR-CE-05, TM-03/04/13; ADR-037: the elevated Cyber Essentials settings fix session over a fake machine, and its pure wire
/// format. The command line carries no fix; the request names only compiled fixes, once each, in catalog order; anything else,
/// or a request for another launch's nonce, gets no response and changes nothing. Real named pipes; no Windows API is called.
/// </summary>
[TestClass]
public sealed class CeSettingsFixSessionTests
{
    private const string Nonce = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private static readonly string Pipe = "pcsteward-reviewed-" + new string('a', 32);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private static readonly CeSettingsFixSessionBudgets Budgets = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    private static readonly CeFixId[] AutoPlayAndUac = [CeFixId.AutoPlayOff, CeFixId.UacOn];

    [TestMethod]
    public void TheSessionLineIsExactAndIsSelectedBeforeTheProbe()
    {
        string[] session = [.. CeSettingsFixProtocol.SessionArguments(4321, Pipe, Nonce)];
        CollectionAssert.AreEqual(new[] { "--kind", "pcsteward-ce-settings-fix", "--protocol", "2", "--desktop-pid", "4321", "--pipe", Pipe, "--nonce", Nonce }, session);
        Assert.IsTrue(CeSettingsFixProtocol.TryParseSession(session, out int pid, out string pipe, out string nonce));
        Assert.AreEqual((4321, Pipe, Nonce), (pid, pipe, nonce));
        Assert.IsTrue(ElevatedHelperEntryPoint.SelectsCeSettingsFix(session));
        Assert.IsFalse(ElevatedHelperEntryPoint.SelectsSelfUpdate(session));
        Assert.IsTrue(ElevatedHelperEntryPoint.SelectsProbe(session), "the probe takes every ten-argument --kind line, so dispatch checks this line first");

        foreach (string[] bad in new[]
        {
            session[..8], [.. session, "--extra"],
            Replace(session, 5, "04321"), Replace(session, 5, "0"), Replace(session, 7, "pcsteward-reviewed-" + new string('A', 32)),
            Replace(session, 9, Nonce.ToLowerInvariant()), Replace(session, 3, "1"), Replace(session, 1, "PCSteward-CE-Settings-Fix"),
        })
            Assert.IsFalse(CeSettingsFixProtocol.TryParseSession(bad, out _, out _, out _));
    }

    [TestMethod]
    public void TheRequestAndResponseAreCanonicalAndClosed()
    {
        byte[] request = CeSettingsFixProtocol.WriteRequest(new(Nonce, AutoPlayAndUac));
        Assert.AreEqual("{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"autoplay-off\",\"uac-on\"]}", Encoding.ASCII.GetString(request));
        Assert.IsTrue(CeSettingsFixProtocol.TryReadRequest(request, out CeSettingsFixRequest? parsed));
        CollectionAssert.AreEqual(AutoPlayAndUac, parsed!.Fixes.ToArray());

        foreach (string bad in new[]
        {
            "{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"uac-on\",\"autoplay-off\"]}",
            "{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"uac-on\",\"uac-on\"]}",
            "{\"nonce\":\"" + Nonce + "\",\"fixes\":[]}",
            "{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"firewall-on\"]}",
            "{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"autoplay-off\"],\"value\":255}",
            "{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"autoplay-off\"],\"Fixes\":[\"uac-on\"]}",
            "{\"fixes\":[\"autoplay-off\"],\"nonce\":\"" + Nonce + "\"}",
            "{\"nonce\":\"" + Nonce + "\", \"fixes\":[\"autoplay-off\"]}",
            "{\"nonce\":\"" + Nonce.ToLowerInvariant() + "\",\"fixes\":[\"autoplay-off\"]}",
            "{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"C:\\\\Windows\\\\System32\\\\cmd.exe\"]}",
        })
            Assert.IsFalse(CeSettingsFixProtocol.TryReadRequest(Encoding.ASCII.GetBytes(bad), out _), bad);

        CeSettingsFixResponse response = new(Nonce, [new(CeFixId.AutoPlayOff, CeFixApplyOutcome.Applied, [null], [255]), new(CeFixId.UacOn, CeFixApplyOutcome.AppliedRestartNeeded, [0, 5], [1, 5])]);
        byte[] frame = CeSettingsFixProtocol.WriteResponse(response);
        Assert.AreEqual("{\"nonce\":\"" + Nonce + "\",\"results\":[{\"fix\":\"autoplay-off\",\"outcome\":\"applied\",\"before\":[null],\"after\":[255]}," +
            "{\"fix\":\"uac-on\",\"outcome\":\"applied-restart-needed\",\"before\":[0,5],\"after\":[1,5]}]}",
            Encoding.ASCII.GetString(frame));
        Assert.IsTrue(CeSettingsFixProtocol.TryReadResponse(frame, out CeSettingsFixResponse? roundTrip));
        CollectionAssert.AreEqual(new long?[] { 0, 5 }, roundTrip!.Results[1].Before!.ToArray());

        string head = "{\"nonce\":\"" + Nonce + "\",\"results\":[{\"fix\":\"lockout-at-ten\",\"outcome\":\"applied\",";
        foreach (string bad in new[]
        {
            head + "\"before\":[0,0],\"after\":null}]}",
            head + "\"before\":[0,0,-1],\"after\":null}]}",
            head + "\"before\":[0,0,4294967296],\"after\":null}]}",
            head + "\"before\":[0,0,\"0\"],\"after\":null}]}",
            head + "\"before\":[0,0,1.5],\"after\":null}]}",
            head + "\"before\":[0,0,0]}]}",
            head + "\"before\":[0,0,0],\"after\":null,\"path\":\"HKLM\"}]}",
        })
            Assert.IsFalse(CeSettingsFixProtocol.TryReadResponse(Encoding.ASCII.GetBytes(bad), out _), bad);
        Assert.IsTrue(CeSettingsFixProtocol.TryReadResponse(Encoding.ASCII.GetBytes(head + "\"before\":[4294967295,600,0],\"after\":null}]}"), out _), "TIMEQ_FOREVER fits");
        Assert.ThrowsExactly<ArgumentException>(() => CeSettingsFixProtocol.WriteResponse(new(Nonce, [new(CeFixId.UacOn, CeFixApplyOutcome.Applied, [1])])));
        CeSettingsFixRequest asked = new(Nonce, AutoPlayAndUac);
        Assert.IsTrue(CeSettingsFixProtocol.TryAcceptResponse(frame, asked, out _));
        Assert.IsFalse(CeSettingsFixProtocol.TryAcceptResponse(frame, new(Nonce, [CeFixId.AutoPlayOff]), out _), "an answer for fixes not asked for");
        Assert.IsFalse(CeSettingsFixProtocol.TryAcceptResponse(frame, new(new string('A', 64), AutoPlayAndUac), out _), "another launch's nonce");
    }

    [TestMethod]
    public async Task TheSessionAppliesEachNamedFixOnceInOrderAndAnswersForEachEvenAfterOneFails()
    {
        FakeMachine machine = new(CeFixApplyOutcome.Failed, CeFixApplyOutcome.AlreadySet);
        (CeSettingsFixSessionResult result, CeSettingsFixResponse? response) =
            await RunAsync(machine, CeSettingsFixProtocol.WriteRequest(new(Nonce, AutoPlayAndUac)));
        Assert.AreEqual(CeSettingsFixSessionExit.ResponseWritten, result.Exit);
        CollectionAssert.AreEqual(AutoPlayAndUac, machine.Applied);
        Assert.IsNotNull(response);
        Assert.AreEqual(new CeFixApplyResult(CeFixId.AutoPlayOff, CeFixApplyOutcome.Failed), response.Results[0] with { Before = null }, "the first fails");
        Assert.AreEqual(CeFixApplyOutcome.AlreadySet, response.Results[1].Outcome, "and the second still runs (review question a)");
        CollectionAssert.AreEqual(new long?[] { 1, 5 }, response.Results[1].Before!.ToArray(), "with the value it read");
    }

    [TestMethod]
    public async Task AMachineFaultIsAFailedFixNotACrash()
    {
        FakeMachine machine = new((CeFixApplyOutcome?)null);
        (CeSettingsFixSessionResult result, CeSettingsFixResponse? response) =
            await RunAsync(machine, CeSettingsFixProtocol.WriteRequest(new(Nonce, [CeFixId.LockoutAtTen])));
        Assert.AreEqual(CeSettingsFixSessionExit.ResponseWritten, result.Exit);
        Assert.AreEqual(new CeFixApplyResult(CeFixId.LockoutAtTen, CeFixApplyOutcome.Failed), response!.Results.Single());
    }

    [TestMethod]
    public async Task AnUncorrelatedOrMalformedRequestChangesNothingAndGetsNoAnswer()
    {
        foreach (byte[] request in new[]
        {
            CeSettingsFixProtocol.WriteRequest(new(new string('B', 64), [CeFixId.AutoPlayOff])),
            Encoding.ASCII.GetBytes("{\"nonce\":\"" + Nonce + "\",\"fixes\":[\"autoplay-off\",\"autoplay-off\"]}"),
            Encoding.ASCII.GetBytes("not json"),
        })
        {
            FakeMachine machine = new(CeFixApplyOutcome.Applied);
            (CeSettingsFixSessionResult result, _) = await RunAsync(machine, request);
            Assert.AreEqual(CeSettingsFixSessionExit.NoResponse, result.Exit);
            Assert.AreEqual(0, machine.Applied.Count);
        }
    }

    private static async Task<(CeSettingsFixSessionResult Result, CeSettingsFixResponse? Response)> RunAsync(ICeSettingsMachine machine, byte[] request)
    {
        string name = "pcsteward-test-" + Guid.NewGuid().ToString("N");
        await using NamedPipeServerStream server = new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 64 * 1024, 64 * 1024);
        await using NamedPipeClientStream client = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task waiting = server.WaitForConnectionAsync();
        await client.ConnectAsync();
        await waiting;
        Task<CeSettingsFixSessionResult> session = Task.Run(() => CeSettingsFixSession.RunAsync(client, Nonce, machine, TimeProvider.System, Budgets, CancellationToken.None));
        await PipeMessageFraming.WriteAsync(server, request, CancellationToken.None).WaitAsync(Wait);
        CeSettingsFixSessionResult result = await session.WaitAsync(Wait);
        if (result.Exit != CeSettingsFixSessionExit.ResponseWritten) return (result, null);
        byte[] frame = await PipeMessageFraming.ReadAsync(server, CancellationToken.None).WaitAsync(Wait);
        Assert.IsTrue(CeSettingsFixProtocol.TryReadResponse(frame, out CeSettingsFixResponse? response));
        return (result, response);
    }

    private static string[] Replace(string[] source, int index, string value)
    {
        string[] copy = [.. source];
        copy[index] = value;
        return copy;
    }

    /// <summary>
    /// Records each fix applied and answers with the next scripted outcome and values of the fix's shape; null throws, as a Windows
    /// fault would. A fix that reports for another fix, or values of the wrong shape, is turned into Failed by the session.
    /// </summary>
    private sealed class FakeMachine(params CeFixApplyOutcome?[] outcomes) : ICeSettingsMachine
    {
        private int next;

        internal List<CeFixId> Applied { get; } = [];

        public CeFixApplyResult Apply(CeFixId fix)
        {
            Applied.Add(fix);
            CeFixApplyOutcome outcome = outcomes[Math.Min(next++, outcomes.Length - 1)] ?? throw new InvalidOperationException("fault");
            long?[] before = fix switch { CeFixId.AutoPlayOff => [0x91], CeFixId.GuestAccountOff => [0], CeFixId.LockoutAtTen => [1800, 1800, 0], _ => [1, 5] };
            return new(fix, outcome, before);
        }
    }

    [TestMethod]
    public async Task AResultOfTheWrongShapeIsReportedAsFailed()
    {
        WrongShapeMachine machine = new();
        (_, CeSettingsFixResponse? response) = await RunAsync(machine, CeSettingsFixProtocol.WriteRequest(new(Nonce, AutoPlayAndUac)));
        Assert.AreEqual(new CeFixApplyResult(CeFixId.AutoPlayOff, CeFixApplyOutcome.Failed), response!.Results[0], "a result for another fix");
        Assert.AreEqual(new CeFixApplyResult(CeFixId.UacOn, CeFixApplyOutcome.Failed), response.Results[1], "values of the wrong shape");
    }

    private sealed class WrongShapeMachine : ICeSettingsMachine
    {
        public CeFixApplyResult Apply(CeFixId fix) => fix == CeFixId.AutoPlayOff
            ? new(CeFixId.UacOn, CeFixApplyOutcome.Applied)
            : new(fix, CeFixApplyOutcome.Applied, [1, 2, 3]);
    }
}

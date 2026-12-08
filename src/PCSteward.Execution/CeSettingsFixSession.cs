using System.Security.Cryptography;
using System.Text;
using PCSteward.Domain;

namespace PCSteward.Execution;

/// <summary>
/// The machine side of the settings fix session (ADR-037). Each member reads the setting, decides with <see cref="CeFixRules"/>,
/// writes only when the rule says so, and reads the setting back. It must not throw: any failure is
/// <see cref="CeFixApplyOutcome.Failed"/>. The Windows implementation is <see cref="WindowsCeSettingsMachine"/>; fixture tests
/// substitute a fake.
/// </summary>
internal interface ICeSettingsMachine
{
    CeFixApplyOutcome Apply(CeFixId fix);
}

/// <summary>What the session did with the pipe.</summary>
internal enum CeSettingsFixSessionExit { ResponseWritten, NoResponse, ResponseWriteFailed }

/// <summary>The session's own result: the exit kind, the response sent (if any) and a fixed diagnostic token.</summary>
internal sealed record CeSettingsFixSessionResult(CeSettingsFixSessionExit Exit, CeSettingsFixResponse? Response, string Diagnostic);

/// <summary>Session budgets: the frame read and the response write.</summary>
internal sealed record CeSettingsFixSessionBudgets(TimeSpan FrameRead, TimeSpan ResponseWrite)
{
    internal static CeSettingsFixSessionBudgets Production { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
}

/// <summary>
/// FR-CE-05, TM-03/04/13; ADR-037: the elevated settings fix session over an already connected pipe whose peer the bootstrap
/// verified. It reads one request; anything that isn't exactly well formed and correlated with the launch nonce gets no
/// response and changes nothing. It then applies each named fix once, in catalog order, and writes one response with one
/// outcome per fix. The request names fixes only: the machine builds every key, value and call from compiled parts.
/// </summary>
internal static class CeSettingsFixSession
{
    internal static Task<CeSettingsFixSessionResult> RunAsync(Stream pipe, string nonce, ICeSettingsMachine machine, TimeProvider clock,
        CancellationToken cancellationToken) =>
        RunAsync(pipe, nonce, machine, clock, CeSettingsFixSessionBudgets.Production, cancellationToken);

    internal static async Task<CeSettingsFixSessionResult> RunAsync(Stream pipe, string nonce, ICeSettingsMachine machine, TimeProvider clock,
        CeSettingsFixSessionBudgets budgets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(budgets);

        CeSettingsFixRequest? request = await ReadRequestAsync(pipe, nonce, budgets.FrameRead, clock, cancellationToken).ConfigureAwait(false);
        if (request is null) return new(CeSettingsFixSessionExit.NoResponse, null, "request-not-correlated");

        List<(CeFixId, CeFixApplyOutcome)> results = [];
        foreach (CeFixId fix in request.Fixes)
        {
            CeFixApplyOutcome outcome;
            try { outcome = machine.Apply(fix); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { outcome = CeFixApplyOutcome.Failed; }
            results.Add((fix, Enum.IsDefined(outcome) ? outcome : CeFixApplyOutcome.Failed));
        }

        CeSettingsFixResponse response = new(request.Nonce, results);
        string diagnostic = string.Join("; ", results.Select(result => CeSettingsFixProtocol.Code(result.Item1) + ":" + CeSettingsFixProtocol.Code(result.Item2)));
        byte[] frame;
        try { frame = CeSettingsFixProtocol.WriteResponse(response); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new(CeSettingsFixSessionExit.NoResponse, null, "response-refused-by-codec; " + diagnostic);
        }
        try
        {
            using CancellationTokenSource window = new(budgets.ResponseWrite, clock);
            await PipeMessageFraming.WriteAsync(pipe, frame, window.Token).WaitAsync(window.Token).ConfigureAwait(false);
            return new(CeSettingsFixSessionExit.ResponseWritten, response, diagnostic);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new(CeSettingsFixSessionExit.ResponseWriteFailed, response, diagnostic);
        }
    }

    private static async Task<CeSettingsFixRequest?> ReadRequestAsync(Stream pipe, string nonce, TimeSpan budget, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!SelfUpdateHelperProtocol.IsUpperHex64(nonce)) return null;
            using CancellationTokenSource timeout = new(budget, clock);
            using CancellationTokenSource read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            byte[] frame = await PipeMessageFraming.ReadAsync(pipe, read.Token).ConfigureAwait(false);
            if (!CeSettingsFixProtocol.TryReadRequest(frame, out CeSettingsFixRequest? request) || request is null ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(request.Nonce), Encoding.ASCII.GetBytes(nonce)))
                return null;
            return request;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }
}

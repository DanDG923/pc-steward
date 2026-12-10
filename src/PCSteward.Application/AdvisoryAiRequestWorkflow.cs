using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>Why nothing was sent. Every refusal happens before the dispatch claim, so none of them costs anything.</summary>
public enum AdvisoryAiSendRefusal
{
    None,
    NotConnected,
    ModelNotReviewed,
    PricesNotConfirmed,
    ApprovalStale,
    ReservationRefused,
    LedgerUnavailable,
    NoKey,
    ClaimNotRecorded,

    /// <summary>The model's provider has no key store and transport in this app (ADR-028 addendum A1).</summary>
    ProviderUnavailable
}

/// <summary>T70-07: the usage counts a response reported, whether they could settle the charge, and its cache-write report.</summary>
public sealed record AdvisoryAiUsageReport(AdvisoryAiUsage? Usage, bool UsageReliable, long? CacheWriteTokens, bool CacheWriteUnreadable)
{
    /// <summary>Independent review F3: the reply's HTTP status number, so a failed request can be told apart (never its text or headers).</summary>
    public int? HttpStatus { get; init; }

    /// <summary>Independent review F3: the closed reason the body wasn't trusted as an answer, never provider text.</summary>
    public AdvisoryAiMalformedReason MalformedReason { get; init; }

    /// <summary>Independent review F1: the known service tier the body named, as PC Steward's own constant (Task 70E T70E-01).</summary>
    public string? ServiceTier { get; init; }

    /// <summary>Task 70E T70E-01: what the body said about its tier, in closed terms.</summary>
    public AdvisoryAiServiceTierReport ServiceTierReport { get; init; }

    /// <summary>Independent review F1/F2: what in the body departed from the approved, priced request.</summary>
    public AdvisoryAiResponseDeparture Departures { get; init; }

    /// <summary>First live test: where any unknown usage key sat, in closed terms (never the provider's key name).</summary>
    public AdvisoryAiUsageFieldLocation UnknownUsageFieldLocations { get; init; }
}

/// <summary>
/// The result of one approved request. When <see cref="Dispatched"/> is false nothing left the PC and nothing is owed. Otherwise the
/// settlement says what stays committed, and the answer (already redacted), its status and whether it was saved are independent of it.
/// </summary>
public sealed record AdvisoryAiSendOutcome(
    AdvisoryAiSendRefusal Refusal,
    AdvisoryAiReservationProblem ReservationProblem,
    bool Dispatched,
    MicroUsd Reservation,
    AdvisoryAiSettlement? Settlement,
    AdvisoryAiLedgerWrite? SettlementWrite,
    AdvisoryAiAnswerStatus? AnswerStatus,
    AdvisoryAiIncompleteReason IncompleteReason,
    string? AnswerText,
    bool AnswerTruncated,
    AdvisoryAiExplanationSave? Saved)
{
    /// <summary>
    /// Task 70 T70-07: the counts the provider reported, for the owner to see and note down (Task 71's evidence). Counts only: no body,
    /// header, key or identifier. Null when nothing was received.
    /// </summary>
    public AdvisoryAiUsageReport? UsageReport { get; init; }

    internal static AdvisoryAiSendOutcome Refused(AdvisoryAiSendRefusal refusal, AdvisoryAiReservationProblem problem = AdvisoryAiReservationProblem.None, MicroUsd reservation = default) =>
        new(refusal, problem, false, reservation, null, null, null, AdvisoryAiIncompleteReason.None, null, false, null);
}

/// <summary>
/// FR-AI-01..05, FR-BUD-01..03 (ADR-028 and ADR-029; Task 67/68): one approved request from approval to saved answer, in the only
/// order the ADRs allow: check the approval against fresh settings, prices and preview; reserve the worst case; read the key; record
/// the one dispatch claim; send once; read the response strictly; settle or keep the reservation; redact the answer; save it.
/// <para>
/// The caller runs this inside the exclusive data-operation lease (ADR-025 gate) after <see cref="IAdvisoryAiLedger.RecoverInterruptedAsync"/>,
/// so a reset can never interleave. Nothing before the claim reaches the transport, and a failed claim never sends. After the claim,
/// ledger writes ignore cancellation so the outcome is always recorded; there is no retry of any kind.
/// </para>
/// </summary>
public sealed class AdvisoryAiRequestWorkflow
{
    private readonly IAdvisoryAiSettingsStore settings;
    private readonly IAdvisoryAiLedger ledger;
    private readonly AdvisoryAiProviderAdapters adapters;
    private readonly IAdvisoryAiExplanationStore explanations;
    private readonly IReadOnlyList<AdvisoryAiModelProfile> reviewedModels;
    private readonly AdvisoryAiPaidRequestMode mode;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly AdvisoryAiClockWatch? clockWatch;

    /// <remarks>
    /// Production passes <see cref="AdvisoryAiModelProfiles.Reviewed"/> as the reviewed models and <see cref="AdvisoryAiBuildPolicy.PaidRequests"/>
    /// as the mode, and one <see cref="AdvisoryAiClockWatch"/> for the process; tests pass synthetic ones.
    /// </remarks>
    public AdvisoryAiRequestWorkflow(IAdvisoryAiSettingsStore settings, IAdvisoryAiLedger ledger, AdvisoryAiProviderAdapters adapters,
        IAdvisoryAiExplanationStore explanations, IReadOnlyList<AdvisoryAiModelProfile> reviewedModels,
        AdvisoryAiPaidRequestMode mode, Func<DateTimeOffset> utcNow, AdvisoryAiClockWatch? clockWatch = null)
    {
        this.clockWatch = clockWatch;
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        this.adapters = adapters ?? throw new ArgumentNullException(nameof(adapters));
        this.explanations = explanations ?? throw new ArgumentNullException(nameof(explanations));
        this.reviewedModels = reviewedModels ?? throw new ArgumentNullException(nameof(reviewedModels));
        this.mode = mode;
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    /// <summary>
    /// Sends the request <c>approval</c> approved, once, if <c>currentPreview</c> (rebuilt just now from the current draft, model and
    /// limits) still matches it. <c>redaction</c> carries the PC's account, domain and computer names, removed from the answer too.
    /// </summary>
    public async Task<AdvisoryAiSendOutcome> SendAsync(AdvisoryAiApproval approval, AdvisoryAiRequestPreview currentPreview,
        DiagnosticRedactionContext? redaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(currentPreview);
        AdvisoryAiRequestPreview preview = approval.Preview;
        AdvisoryAiModelProfile model = preview.Model;

        AdvisoryAiSettings current = await settings.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!current.Connected) return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.NotConnected);
        if (!reviewedModels.Contains(model)) return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.ModelNotReviewed);
        if (!adapters.TryGet(model.Provider, out IAdvisoryAiCredentialStore? credentials, out IAdvisoryAiTransport? transport))
            return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.ProviderUnavailable);
        AdvisoryAiTariff? tariff = await settings.GetLatestTariffAsync(model.ModelId, model.ServiceTier, cancellationToken).ConfigureAwait(false);
        if (tariff is null) return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.PricesNotConfirmed);
        if (preview.Limits != current.Limits || !approval.IsStillValid(currentPreview, current.BindingFor(tariff)))
            return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.ApprovalStale);

        MicroUsd reservation;
        try
        {
            reservation = AdvisoryAiCost.Reservation(preview.InputTokenUpperBound, preview.Limits.MaximumOutputTokens, tariff);
        }
        catch (OverflowException)
        {
            return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.ReservationRefused, AdvisoryAiReservationProblem.AmountTooLarge);
        }

        // T70-04: a wall clock that jumped forward while PC Steward was running stops paid requests for review before anything is
        // reserved; the reservation below then refuses because of the stored review block.
        // The jump stays pending in the watch until the block is stored, so a failed write refuses this and every later attempt.
        if (clockWatch?.JumpedForward() == true)
        {
            if (await ledger.FlagClockJumpAsync(CancellationToken.None).ConfigureAwait(false) != AdvisoryAiAccountingWrite.Done)
                return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.LedgerUnavailable, reservation: reservation);
            clockWatch.JumpRecorded();
        }

        AdvisoryAiReservationRequest request = new(approval.RequestId, model.ModelId, model.ProfileVersion, current.BindingFor(tariff),
            preview.InputTokenUpperBound, preview.Limits.MaximumOutputTokens, reservation, mode == AdvisoryAiPaidRequestMode.FirstLiveTest, utcNow());
        AdvisoryAiReserveResult reserved = await ledger.ReserveAsync(request, current.Limits, mode, tariff, model, cancellationToken).ConfigureAwait(false);
        if (reserved.StorageFailed) return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.LedgerUnavailable, reservation: reservation);
        if (!reserved.Reserved) return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.ReservationRefused, reserved.Problem, reservation);

        AdvisoryAiApiKey? key = null;
        try
        {
            key = cancellationToken.IsCancellationRequested ? null : await credentials.ReadForDispatchAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        if (key is null)
        {
            await ledger.ReleaseUnclaimedAsync(request.RequestId, utcNow(), CancellationToken.None).ConfigureAwait(false);
            return AdvisoryAiSendOutcome.Refused(AdvisoryAiSendRefusal.NoKey, reservation: reservation);
        }

        using (key)
        {
            AdvisoryAiLedgerWrite claim = cancellationToken.IsCancellationRequested
                ? AdvisoryAiLedgerWrite.WrongState
                : await ledger.ClaimDispatchAsync(request.RequestId, request.Binding, utcNow(), CancellationToken.None).ConfigureAwait(false);
            if (claim != AdvisoryAiLedgerWrite.Done)
            {
                // Fail closed: no claim, no send. The release only succeeds while the row is still Reserved; if the claim did commit
                // despite the error, the row stays claimed and recovery records it as uncertain.
                await ledger.ReleaseUnclaimedAsync(request.RequestId, utcNow(), CancellationToken.None).ConfigureAwait(false);
                // A settings, consent, key or price change (or a disconnect) after the reservation needs a fresh preview.
                return AdvisoryAiSendOutcome.Refused(claim == AdvisoryAiLedgerWrite.Outdated ? AdvisoryAiSendRefusal.ApprovalStale : AdvisoryAiSendRefusal.ClaimNotRecorded,
                    reservation: reservation);
            }

            AdvisoryAiTransportResult sent;
            try
            {
                sent = await transport.SendOnceAsync(approval, key, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                sent = AdvisoryAiTransportResult.Of(AdvisoryAiTransportOutcome.Cancelled);
            }
#pragma warning disable CA1031 // Any transport failure after the claim must still be recorded as uncertain, never lost.
            catch (Exception)
#pragma warning restore CA1031
            {
                sent = AdvisoryAiTransportResult.Of(AdvisoryAiTransportOutcome.Failed);
            }
            return await FinishAsync(approval, request, tariff, sent, redaction).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Task 71C review 71C-01: the claim is already recorded when the reply is read, so a reader failure must never skip settlement.
    /// Anything the reader throws becomes an untrusted reply: the whole reservation is kept and paid requests stop for review, instead of
    /// leaving the claim for start-up recovery, which records it as interrupted without a pause.
    /// </summary>
    private static AdvisoryAiResponse ReadReply(AdvisoryAiApproval approval, AdvisoryAiTransportResult sent)
    {
        try
        {
            return approval.Preview.Provider.WireFormat.Read(sent.Body.AsSpan(), approval);
        }
#pragma warning disable CA1031 // Any reader failure after the claim must be settled as an untrusted reply, never lost.
        catch (Exception)
#pragma warning restore CA1031
        {
            return AdvisoryAiResponseReader.Undecodable;
        }
    }

    private async Task<AdvisoryAiSendOutcome> FinishAsync(AdvisoryAiApproval approval, AdvisoryAiReservationRequest request, AdvisoryAiTariff tariff,
        AdvisoryAiTransportResult sent, DiagnosticRedactionContext? redaction)
    {
        AdvisoryAiDispatchOutcome outcome = Map(sent.Outcome);
        AdvisoryAiResponse? response = outcome == AdvisoryAiDispatchOutcome.ResponseReceived ? ReadReply(approval, sent) : null;
        AdvisoryAiSettlement settlement = AdvisoryAiSettlementRule.AfterStatus(AdvisoryAiSettlementRule.Decide(outcome, response, request.Reservation, tariff), outcome, sent.HttpStatus);
        AdvisoryAiLedgerWrite written = await ledger.SettleAsync(request.RequestId, settlement, response?.Usage, response?.ResponseId, utcNow(), CancellationToken.None)
            .ConfigureAwait(false);

        AdvisoryAiUsageReport? report = response is null
            ? sent.HttpStatus is int status ? new(null, false, null, false) { HttpStatus = status } : null
            : new(response.Usage, response.UsageReliable, response.CacheWriteTokens, response.CacheWriteUnreadable)
            {
                HttpStatus = sent.HttpStatus,
                MalformedReason = response.MalformedReason,
                ServiceTier = response.ServiceTier,
                ServiceTierReport = response.ServiceTierReport,
                Departures = response.Departures,
                UnknownUsageFieldLocations = response.UnknownUsageFieldLocations
            };
        if (response is null || response.Status == AdvisoryAiAnswerStatus.Malformed)
            return new(AdvisoryAiSendRefusal.None, AdvisoryAiReservationProblem.None, true, request.Reservation, settlement, written,
                response?.Status, AdvisoryAiIncompleteReason.None, null, false, null) { UsageReport = report };

        AdvisoryAiModelProfile model = approval.Preview.Model;
        // Redaction can lengthen an admitted answer (a one-letter account name becomes "[account]"). The bound therefore includes the
        // same sanitizer expansion that SavedItemBytes admits, so a complete answer is never cut just because it was redacted.
        int answerScalars = (int)Math.Min(int.MaxValue,
            (long)AdvisoryAiResourcePolicy.AnswerSanitizerExpansion * request.MaximumOutputTokens * model.MaximumTokenUtf8Bytes);
        // Task 71C review 71C-R2: an answer within the approved output has at most this many UTF-16 units (one per UTF-8 byte at most),
        // so the raw text is cut there before it is cleaned. Only a reply beyond what was approved is cut, and it is then marked cut.
        int rawCharacters = (int)Math.Min(int.MaxValue, (long)request.MaximumOutputTokens * model.MaximumTokenUtf8Bytes);
        DiagnosticSanitizedText answer = new(null, false);
        if (response.Text is not null)
        {
            (string raw, bool cut) = AdvisoryAiRedaction.BoundAnswer(response.Text, Math.Max(2, rawCharacters), redaction);
            answer = AdvisoryAiRedaction.SanitizeAnswer(raw, Math.Max(2, answerScalars), redaction);
            // Codex review of ce0eaf3, C6: a cut that leaves nothing to show still marks the answer cut, so the owner is told it was
            // too long to show rather than that there was none.
            answer = answer with { Truncated = cut || (answer.Value is not null && answer.Truncated) };
        }
        AdvisoryAiSavedExplanation saved = new(Guid.NewGuid(), request.RequestId, approval.Preview.Draft.Source, approval.Preview.Draft.OriginId, model.ModelId,
            response.Status, response.IncompleteReason, answer.Value, answer.Truncated, utcNow());
        AdvisoryAiExplanationSave save;
        try
        {
            save = await explanations.SaveExplanationAsync(saved, saved.CreatedAtUtc, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Saving is independent of the charge: a failure is reported, never allowed to hide the answer.
        catch (Exception)
#pragma warning restore CA1031
        {
            save = AdvisoryAiExplanationSave.StorageFailed;
        }
        return new(AdvisoryAiSendRefusal.None, AdvisoryAiReservationProblem.None, true, request.Reservation, settlement, written,
            response.Status, response.IncompleteReason, answer.Value, answer.Truncated, save) { UsageReport = report };
    }

    internal static AdvisoryAiDispatchOutcome Map(AdvisoryAiTransportOutcome outcome) => outcome switch
    {
        AdvisoryAiTransportOutcome.ResponseReceived => AdvisoryAiDispatchOutcome.ResponseReceived,
        AdvisoryAiTransportOutcome.NotSent => AdvisoryAiDispatchOutcome.NotSent,
        AdvisoryAiTransportOutcome.ConnectFailed => AdvisoryAiDispatchOutcome.ConnectFailed,
        AdvisoryAiTransportOutcome.TimedOut => AdvisoryAiDispatchOutcome.TimedOut,
        AdvisoryAiTransportOutcome.Cancelled => AdvisoryAiDispatchOutcome.Cancelled,
        AdvisoryAiTransportOutcome.Redirected => AdvisoryAiDispatchOutcome.Redirected,
        AdvisoryAiTransportOutcome.ResponseTooLarge => AdvisoryAiDispatchOutcome.ResponseTooLarge,
        _ => AdvisoryAiDispatchOutcome.Failed
    };
}

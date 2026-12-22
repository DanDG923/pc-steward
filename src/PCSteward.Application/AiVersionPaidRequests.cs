using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>
/// FR-AIV-06 (ADR-038 rule 18; ADR-028 addendum A3): sends one approved lookup request's exact bytes once to its model's provider,
/// with the key it is given. It never reads a key, reserves or settles: <see cref="AiVersionLedgeredModelClient"/> does that around it.
/// Composed only by the desktop app.
/// </summary>
public interface IAiVersionTransport
{
    /// <summary>The one provider this transport sends to. Any other provider's request is NotSent.</summary>
    AdvisoryAiProviderId Provider { get; }

    Task<AdvisoryAiTransportResult> SendOnceAsync(AiVersionLookupRequest request, AdvisoryAiApiKey key, CancellationToken cancellationToken);
}

/// <summary>
/// FR-AIV-06 and FR-BUD-01..03 (ADR-038 rule 18, ADR-029): each AI version request, in the only order the spending ledger allows.
/// The AI connection, a reviewed model, the confirmed prices the run preview was approved at and the owner's limits are checked; the
/// approved worst case is reserved under those
/// limits (so lookups and explanations share one monthly cap); the key is read; the one dispatch claim is recorded; the bytes are sent
/// once; the reply is read strictly; and the request is settled from the provider's usage, or its whole reservation kept when the
/// usage can't be trusted. Nothing is sent without a claim, and there is no retry.
/// <para>
/// The caller runs a whole run inside the exclusive data-operation lease, after <see cref="IAdvisoryAiLedger.RecoverInterruptedAsync"/>,
/// as for explanations. After the claim, ledger writes ignore cancellation so the outcome is always recorded.
/// </para>
/// </summary>
public sealed class AiVersionLedgeredModelClient : IAiVersionModelClient
{
    private readonly IAdvisoryAiSettingsStore settings;
    private readonly IAdvisoryAiLedger ledger;
    private readonly IAdvisoryAiCredentialStore credentials;
    private readonly IAiVersionTransport transport;
    private readonly IReadOnlyList<AdvisoryAiModelProfile> reviewedModels;
    private readonly AdvisoryAiPaidRequestMode mode;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly AdvisoryAiClockWatch? clockWatch;

    /// <remarks>
    /// Production passes <see cref="AdvisoryAiModelProfiles.Reviewed"/> and <see cref="AdvisoryAiBuildPolicy.PaidRequests"/>, which keep
    /// every lookup NotSent in every build but the Claude AI test build; tests pass synthetic ones.
    /// </remarks>
    public AiVersionLedgeredModelClient(IAdvisoryAiSettingsStore settings, IAdvisoryAiLedger ledger, IAdvisoryAiCredentialStore credentials, IAiVersionTransport transport,
        IReadOnlyList<AdvisoryAiModelProfile> reviewedModels, AdvisoryAiPaidRequestMode mode, Func<DateTimeOffset> utcNow, AdvisoryAiClockWatch? clockWatch = null)
    {
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        this.credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (credentials.Provider != transport.Provider) throw new ArgumentException("The key and the transport must be for the same provider.", nameof(credentials));
        this.reviewedModels = reviewedModels ?? throw new ArgumentNullException(nameof(reviewedModels));
        this.mode = mode;
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        this.clockWatch = clockWatch;
    }

    /// <summary>The most response bytes a lookup request may return: its model's bound for the request's limits, under the global ceiling.</summary>
    public static long AdmittedResponseBytes(AiVersionLookupRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The provider adds the search results itself, so no bound can be proven for them (ADR-038 rule 19a): the global ceiling applies.
        if (request.IsSearch) return AdvisoryAiResourcePolicy.MaximumResponseBytes;
        return Math.Min(AdvisoryAiResourcePolicy.MaximumResponseBytes, request.Model.ResponseBytes(request.Limits.MaximumInputTokens, request.Limits.MaximumOutputTokens));
    }

    public async Task<AiVersionModelReply> AskAsync(AiVersionLookupRequest request, AiVersionApprovedCost approved, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approved);
        AdvisoryAiModelProfile model = request.Model;
        AiVersionModelReply notSent = AiVersionModelReply.NotSent(AiVersionReason.ModelNotAsked), outdated = AiVersionModelReply.NotSent(AiVersionReason.ApprovalOutdated);
        if (mode == AdvisoryAiPaidRequestMode.Disabled || cancellationToken.IsCancellationRequested) return notSent;
        if (model.Provider != transport.Provider || model.Provider != AdvisoryAiProviderId.Anthropic || !reviewedModels.Contains(model)) return notSent;

        AdvisoryAiSettings current = await settings.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!current.Connected) return outdated;
        AdvisoryAiTariff? tariff = await settings.GetLatestTariffAsync(model.ModelId, model.ServiceTier, cancellationToken).ConfigureAwait(false);
        // The request is sent only at the prices the owner approved in the run preview: a tariff confirmed since then is a new
        // version, and the request waits for a fresh preview rather than being silently repriced.
        if (tariff is null || tariff != approved.Tariff) return outdated;

        MicroUsd reservation;
        try
        {
            reservation = request.WorstCase(tariff);
        }
        catch (OverflowException)
        {
            return AiVersionModelReply.NotSent(AiVersionReason.AboveSpendingLimit);
        }
        if (reservation != approved.WorstCase) return outdated;

        // T70-04, as for explanations: a clock that jumped forward stops paid requests for review before anything is reserved.
        if (clockWatch?.JumpedForward() == true)
        {
            if (await ledger.FlagClockJumpAsync(CancellationToken.None).ConfigureAwait(false) != AdvisoryAiAccountingWrite.Done) return AiVersionModelReply.NotSent(AiVersionReason.SpendingPaused);
            clockWatch.JumpRecorded();
        }

        AdvisoryAiReservationRequest reserve = new(Guid.NewGuid(), model.ModelId, model.ProfileVersion, current.BindingFor(tariff), request.InputTokenUpperBound,
            request.Limits.MaximumOutputTokens, reservation, mode == AdvisoryAiPaidRequestMode.FirstLiveTest, utcNow());
        AdvisoryAiReserveResult reserved = await ledger.ReserveAsync(reserve, current.Limits, mode, tariff, model, cancellationToken).ConfigureAwait(false);
        if (!reserved.Reserved) return AiVersionModelReply.NotSent(reserved.StorageFailed ? AiVersionReason.SpendingPaused : AiVersionReasons.For(reserved.Problem));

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
            await ledger.ReleaseUnclaimedAsync(reserve.RequestId, utcNow(), CancellationToken.None).ConfigureAwait(false);
            return cancellationToken.IsCancellationRequested ? notSent : AiVersionModelReply.NotSent(AiVersionReason.KeyNotRead);
        }

        using (key)
        {
            AdvisoryAiLedgerWrite claim = cancellationToken.IsCancellationRequested
                ? AdvisoryAiLedgerWrite.WrongState
                : await ledger.ClaimDispatchAsync(reserve.RequestId, reserve.Binding, utcNow(), CancellationToken.None).ConfigureAwait(false);
            if (claim != AdvisoryAiLedgerWrite.Done)
            {
                // Fail closed: no claim, no send. The release only succeeds while the row is still Reserved.
                await ledger.ReleaseUnclaimedAsync(reserve.RequestId, utcNow(), CancellationToken.None).ConfigureAwait(false);
                return claim == AdvisoryAiLedgerWrite.Outdated ? outdated : notSent;
            }

            AdvisoryAiTransportResult sent;
            try
            {
                sent = await transport.SendOnceAsync(request, key, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                sent = AdvisoryAiTransportResult.Of(AdvisoryAiTransportOutcome.Cancelled);
            }
#pragma warning disable CA1031 // Any transport failure after the claim must still be settled, never lost.
            catch (Exception)
#pragma warning restore CA1031
            {
                sent = AdvisoryAiTransportResult.Of(AdvisoryAiTransportOutcome.Failed);
            }
            return await SettleAsync(request, reserve, tariff, sent).ConfigureAwait(false);
        }
    }

    private async Task<AiVersionModelReply> SettleAsync(AiVersionLookupRequest request, AdvisoryAiReservationRequest reserve, AdvisoryAiTariff tariff, AdvisoryAiTransportResult sent)
    {
        AdvisoryAiDispatchOutcome outcome = AdvisoryAiRequestWorkflow.Map(sent.Outcome);
        AdvisoryAiResponse? response = outcome == AdvisoryAiDispatchOutcome.ResponseReceived ? Read(request, sent) : null;
        AdvisoryAiSettlement settlement = AdvisoryAiSettlementRule.AfterStatus(AdvisoryAiSettlementRule.Decide(outcome, response, reserve.Reservation, tariff), outcome, sent.HttpStatus);
        await ledger.SettleAsync(reserve.RequestId, settlement, response?.Usage, response?.ResponseId, utcNow(), CancellationToken.None).ConfigureAwait(false);

        MicroUsd charged = settlement.Committed;
        if (response is null)
            return AiVersionModelReply.Of(outcome == AdvisoryAiDispatchOutcome.NotSent ? AiVersionModelOutcome.NotSent : AiVersionModelOutcome.Failed) with { Charged = charged };
        long? outputTokens = response.UsageReliable ? response.Usage?.OutputTokens : null;
        if (sent.HttpStatus != 200) return AiVersionModelReply.Of(AiVersionModelOutcome.Failed) with { OutputTokens = outputTokens, Charged = charged };
        if (response.Status == AdvisoryAiAnswerStatus.Completed && response.Text is not null)
            return new(AiVersionModelOutcome.Answered, response.Text) { OutputTokens = outputTokens, Charged = charged, SearchResults = response.SearchResults };
        // ADR-038 "First use": a reply that stopped at the output limit is told apart from a malformed one, so the host test shows
        // how often high effort runs out.
        AiVersionModelOutcome unusable = response.Status == AdvisoryAiAnswerStatus.Incomplete && response.IncompleteReason == AdvisoryAiIncompleteReason.OutputLimit
            ? AiVersionModelOutcome.RanOutOfOutput
            : AiVersionModelOutcome.NoUsableAnswer;
        return AiVersionModelReply.Of(unusable) with { OutputTokens = outputTokens, Charged = charged };
    }

    /// <summary>
    /// The claim is already recorded when the reply is read, so a reader failure must never skip settlement: it becomes an
    /// undecodable reply, which keeps the whole reservation and stops paid requests for review.
    /// </summary>
    private static AdvisoryAiResponse Read(AiVersionLookupRequest request, AdvisoryAiTransportResult sent)
    {
        try
        {
            if (request.IsSearch)
                return AnthropicMessagesReader.ReadSearch(sent.Body.AsSpan(), request.Model.ModelId, AdmittedResponseBytes(request), request.Limits.MaximumOutputTokens, request.MaximumSearches);
            return AnthropicMessagesReader.Read(sent.Body.AsSpan(), request.Model.ModelId, AdmittedResponseBytes(request), request.InputTokenUpperBound, request.Limits.MaximumOutputTokens);
        }
#pragma warning disable CA1031 // Any reader failure after the claim must be settled as an untrusted reply, never lost.
        catch (Exception)
#pragma warning restore CA1031
        {
            return AdvisoryAiResponseReader.Undecodable;
        }
    }
}

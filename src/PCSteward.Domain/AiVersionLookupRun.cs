namespace PCSteward.Domain;

/// <summary>
/// FR-AIV-08 (ADR-038 rule 18; owner choices 2026-12-08: "Claude (Anthropic API)", then "make it selectable depending on what
/// model/AI is available through API"): which model a run uses. Only a reviewed model whose provider has a saved key is offered;
/// Claude Opus 5.5 is the default when it is one of them.
/// </summary>
public static class AiVersionLookupModels
{
    /// <summary>The model a run uses when the owner hasn't picked another.</summary>
    public const string DefaultModelId = "claude-opus-5-5";

    /// <summary>
    /// The candidate profile for <c>claude-opus-5-5</c> on Anthropic's route: 1M-token context, 128K output, standard tier, low
    /// effort (thinking can't be turned off on this model; low effort keeps it short). It is <b>not</b> reviewed: like the Task 69
    /// candidate for OpenAI, it is offered only once the owner accepts ADR-038 and its token bound (one token per UTF-8 byte plus an
    /// 8,192-token framing allowance, checked against the reported usage on the first run) and it is added to
    /// <see cref="AdvisoryAiModelProfiles.Reviewed"/>. 192 bytes per output token and a 1 MiB envelope are the same wide margins
    /// the owner accepted for the OpenAI candidate (ADR-028 addendum A2).
    /// </summary>
    public static AdvisoryAiModelProfile ClaudeOpus55Candidate { get; } = new(DefaultModelId, 1, 1_000_000, 128_000, 8_192, true, 192, 1_048_576, "standard")
    {
        Provider = AdvisoryAiProviderId.Anthropic,
        ReasoningEffort = "low",
    };

    /// <summary>The reviewed models the owner can pick from: those whose provider has a saved key, default first, then by name.</summary>
    public static IReadOnlyList<AdvisoryAiModelProfile> Available(IEnumerable<AdvisoryAiModelProfile> reviewed, IEnumerable<AdvisoryAiProviderId> providersWithKeys)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(providersWithKeys);
        HashSet<AdvisoryAiProviderId> keyed = [.. providersWithKeys];
        return [.. reviewed.Where(model => model.IsCoherent && keyed.Contains(model.Provider))
            .DistinctBy(model => model.ModelId, StringComparer.Ordinal)
            .OrderBy(model => string.Equals(model.ModelId, DefaultModelId, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(model => model.ModelId, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The model to use: the owner's pick when it is still available, otherwise the default when available, otherwise the first
    /// available. Null when no reviewed model has a key, and then the run can't start.
    /// </summary>
    public static AdvisoryAiModelProfile? Choose(IReadOnlyList<AdvisoryAiModelProfile> available, string? ownerPick)
    {
        ArgumentNullException.ThrowIfNull(available);
        return available.FirstOrDefault(model => string.Equals(model.ModelId, ownerPick, StringComparison.Ordinal)) ?? (available.Count == 0 ? null : available[0]);
    }
}

/// <summary>
/// FR-AIV-01 (ADR-038 rules 1–2): which apps a run may check. Only an app both trusted sources left with no candidate at all
/// ("No update source") is eligible; one with any WinGet or Chocolatey candidate, even under review, is never sent.
/// </summary>
public static class AiVersionLookupEligibility
{
    public static bool IsEligible(UpdateIntelligenceItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Status == UpdateIntelligenceStatus.Unmanaged && item.Mapping is null && (item.SourceCandidates is null || item.SourceCandidates.Count == 0);
    }
}

/// <summary>
/// FR-AIV-08: one run's spending settings. The default cap is $2.00 and 20 apps: Claude Opus 5.5's worst case is about 9 cents an app
/// (every allowed token billed), while a typical lookup uses a fraction of that.
/// </summary>
public sealed record AiVersionRunSettings(MicroUsd RunCap, AiVersionLookupLimits Limits, int MaximumApps)
{
    public static AiVersionRunSettings Defaults { get; } = new(new(2_000_000), AiVersionLookupLimits.Defaults, 20);
}

/// <summary>One request in a run plan and its ADR-029 worst case.</summary>
public sealed record AiVersionPlannedRequest(AiVersionLookupRequest Request, MicroUsd WorstCase);

/// <summary>
/// FR-AIV-08 (ADR-038 rules 17 and 19): what a run will send, in order, with each request's worst case and the run's. Requests that
/// would take the run over its cap, or past its app limit, are listed as left out and are never sent.
/// </summary>
public sealed record AiVersionRunPlan(IReadOnlyList<AiVersionPlannedRequest> Included, IReadOnlyList<AiVersionLookupRequest> LeftOutOverCap, MicroUsd WorstCase, MicroUsd Cap)
{
    public static AiVersionRunPlan Create(IEnumerable<AiVersionLookupRequest> requests, AdvisoryAiTariff tariff, AiVersionRunSettings settings)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(tariff);
        ArgumentNullException.ThrowIfNull(settings);
        List<AiVersionPlannedRequest> included = [];
        List<AiVersionLookupRequest> leftOut = [];
        MicroUsd total = MicroUsd.Zero;
        foreach (AiVersionLookupRequest request in requests)
        {
            MicroUsd worst = AdvisoryAiCost.Reservation(request.InputTokenUpperBound, request.Limits.MaximumOutputTokens, tariff);
            MicroUsd next = MicroUsd.Add(total, worst);
            if (included.Count >= settings.MaximumApps || next > settings.RunCap)
            {
                leftOut.Add(request);
                continue;
            }
            included.Add(new(request, worst));
            total = next;
        }
        return new(included, leftOut, total, settings.RunCap);
    }
}

/// <summary>
/// FR-AIV-09 (ADR-038 rule 20): the shadow accuracy check. The same tier runs on apps WinGet already knows, and each result is
/// scored against WinGet's version for that app.
/// </summary>
public enum AiVersionShadowOutcome
{
    /// <summary>The page check found the same version WinGet offers.</summary>
    Agrees,

    /// <summary>The page check found a different version. Every disagreement is a case to inspect before trusting the tier.</summary>
    Disagrees,

    /// <summary>The page check said Unknown. Safe, but it is a miss.</summary>
    Unknown,
}

public sealed record AiVersionShadowScore(int Agrees, int Disagrees, int Unknown)
{
    public int Total => Agrees + Disagrees + Unknown;

    /// <summary>Of the answers that named a version, the share that agreed with WinGet, in whole percent; null when none did.</summary>
    public int? AgreementPercent => Agrees + Disagrees == 0 ? null : (int)Math.Round(100.0 * Agrees / (Agrees + Disagrees), MidpointRounding.AwayFromZero);

    public static AiVersionShadowOutcome Score(string? pageVersion, string wingetVersion)
    {
        ArgumentNullException.ThrowIfNull(wingetVersion);
        if (string.IsNullOrWhiteSpace(pageVersion)) return AiVersionShadowOutcome.Unknown;
        VersionComparisonResult comparison = VersionComparison.Compare(new(wingetVersion, pageVersion));
        return comparison.Outcome == VersionComparisonOutcome.Equal ? AiVersionShadowOutcome.Agrees : AiVersionShadowOutcome.Disagrees;
    }

    public static AiVersionShadowScore Of(IEnumerable<AiVersionShadowOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        int agrees = 0, disagrees = 0, unknown = 0;
        foreach (AiVersionShadowOutcome outcome in outcomes)
        {
            switch (outcome)
            {
                case AiVersionShadowOutcome.Agrees: agrees++; break;
                case AiVersionShadowOutcome.Disagrees: disagrees++; break;
                default: unknown++; break;
            }
        }
        return new(agrees, disagrees, unknown);
    }
}

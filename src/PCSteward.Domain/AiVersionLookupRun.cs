namespace PCSteward.Domain;

/// <summary>
/// FR-AIV-08 (ADR-038 rule 18; owner choices 2026-12-08: "Claude (Anthropic API)", then "make it selectable depending on what
/// model/AI is available through API"): which model a run uses. Only a reviewed model whose provider has a saved key is offered;
/// Claude Opus 5.6 is the default when it is one of them.
/// </summary>
public static class AiVersionLookupModels
{
    /// <summary>The model a run uses when the owner hasn't picked another.</summary>
    public const string DefaultModelId = "claude-opus-5-6";

    /// <summary>
    /// The effort every Claude lookup asks for. The outside review (item 5) chose low; the owner chose high on 2026-12-10 ("the
    /// Claude/Anthropic side should default to Opus 5.5 high") and kept it for Claude Opus 5.6 on 2026-12-21. Thinking is always on for Claude Opus 5.6 and counts as output, so
    /// the output limit (<see cref="AiVersionLookupLimits.Defaults"/>) is sized for high effort; a reply that stops at the limit is Unknown.
    /// </summary>
    public const string ClaudeEffort = "high";

    /// <summary>
    /// The profile for <c>claude-opus-5-6</c> on Anthropic's route: 1M-token context, 128K output, standard tier, high effort
    /// (thinking can't be turned off on this model). Profile version 1 for this model: it replaced <c>claude-opus-5-5</c> by
    /// the owner's choice on 2026-12-21, at the same prices and limits. The owner accepted ADR-038
    /// and addendum A3, with its token bound (one token per UTF-8 byte plus an 8,192-token framing allowance, checked against the
    /// reported usage on the first run), on 2026-12-10. 192 bytes per output token and a 1 MiB envelope are the same wide margins
    /// the owner accepted for the OpenAI candidate (ADR-028 addendum A2).
    /// </summary>
    public static AdvisoryAiModelProfile ClaudeOpus56Candidate { get; } = new(DefaultModelId, 1, 1_000_000, 128_000, 8_192, true, 192, 1_048_576, "standard")
    {
        Provider = AdvisoryAiProviderId.Anthropic,
        ReasoningEffort = ClaudeEffort,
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
/// FR-AIV-08 and FR-AIV-12: one run's spending settings. A search's worst case (about 78 cents) is far above its expected cost (10 to 20
/// cents, an estimate the host test measures), so the cap is a running one: before each request the run stops if that request's worst
/// case could take what the run has really been charged over <paramref name="RunCap"/>. <paramref name="Limits"/> are a page
/// request's; a search request's are <see cref="AiVersionSearchTerms.Limits"/>.
/// </summary>
public sealed record AiVersionRunSettings(MicroUsd RunCap, AiVersionLookupLimits Limits, int MaximumApps)
{
    /// <summary>A check: up to $8.00 and 60 apps.</summary>
    public static AiVersionRunSettings Defaults { get; } = new(new(8_000_000), AiVersionLookupLimits.Defaults, 60);

    /// <summary>FR-AIV-09: a WinGet comparison: up to $2.50 and 10 apps.</summary>
    public static AiVersionRunSettings Comparison { get; } = new(new(2_500_000), AiVersionLookupLimits.Defaults, 10);
}

/// <summary>One request in a run plan and its ADR-029 worst case.</summary>
public sealed record AiVersionPlannedRequest(AiVersionLookupRequest Request, MicroUsd WorstCase);

/// <summary>
/// FR-AIV-08 (ADR-038 rules 17 and 19): what a run may send, in order, with each request's worst case and the most the whole run may
/// be charged (the sum of the worst cases, or the cap when that is less). Requests past the app limit, or that could cost more than the
/// cap alone, are left out. The run itself applies the cap to what it has really been charged (<see cref="StaysUnderCap"/>).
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
            MicroUsd worst = request.WorstCase(tariff);
            if (included.Count >= settings.MaximumApps || worst > settings.RunCap)
            {
                leftOut.Add(request);
                continue;
            }
            included.Add(new(request, worst));
            total = MicroUsd.Add(total, worst);
        }
        return new(included, leftOut, total <= settings.RunCap ? total : settings.RunCap, settings.RunCap);
    }

    /// <summary>True when a run already charged <paramref name="charged"/> may send a request that could cost <paramref name="worstCase"/>.</summary>
    public bool StaysUnderCap(MicroUsd charged, MicroUsd worstCase) => MicroUsd.Add(charged, worstCase) <= Cap;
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

/// <summary>
/// The AI page check's accuracy counts. Scoring and the agreement figure come from the shared accuracy harness
/// (<see cref="AccuracyScoring.CompareVersions"/>, <see cref="AccuracyScore"/>), so the Cyber Essentials page reports every
/// accuracy figure the same way.
/// </summary>
public sealed record AiVersionShadowScore(int Agrees, int Disagrees, int Unknown)
{
    public int Total => Agrees + Disagrees + Unknown;

    /// <summary>Of the answers that named a version, the share that agreed with the reference, in whole percent; null when none did.</summary>
    public int? AgreementPercent => ToAccuracyScore().AgreementPercent;

    /// <summary>The same counts as the shared harness's score.</summary>
    public AccuracyScore ToAccuracyScore() => new(Agrees, Disagrees, Unknown, 0, 0, 0);

    public static AiVersionShadowOutcome Score(string? pageVersion, string referenceVersion)
    {
        ArgumentNullException.ThrowIfNull(referenceVersion);
        return AccuracyScoring.CompareVersions(pageVersion, referenceVersion) switch
        {
            AccuracyOutcome.Agrees => AiVersionShadowOutcome.Agrees,
            AccuracyOutcome.Disagrees => AiVersionShadowOutcome.Disagrees,
            _ => AiVersionShadowOutcome.Unknown,
        };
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

/// <summary>
/// Outside review item 4 (ADR-038 rule 20): which sample an accuracy score was measured on. Apps WinGet knows tend to have tidy
/// vendor pages, so the shadow score alone overstates accuracy for the long tail.
/// </summary>
public enum AiVersionAccuracySample
{
    /// <summary>Apps WinGet already knows, scored against WinGet's version.</summary>
    WingetShadow = 1,

    /// <summary>Real "No update source" apps from the owner's PC, each latest version checked by hand on the vendor's site.</summary>
    HandChecked = 2,
}

/// <summary>One hand-checked app: the latest stable version a person found on the vendor's site, or null when they couldn't tell.</summary>
public sealed record AiVersionHandCheck(string StableProductKey, string? CheckedVersion, DateTimeOffset CheckedAtUtc);

/// <summary>
/// Outside review item 4: both accuracy scores, scored the same way and always recorded together. A hand-checked app whose person
/// couldn't tell the version is left out of the score (there is nothing to agree with) and counted in <see cref="HandCheckUnclear"/>.
/// </summary>
public sealed record AiVersionAccuracyReport(AiVersionShadowScore WingetShadow, AiVersionShadowScore HandChecked, int HandCheckUnclear)
{
    /// <summary>
    /// Scores the hand-checked sample: each finding's page version against the person's version for that app. An Unknown finding
    /// scores as Unknown even when it kept the version it rejected, so a rejected answer never counts as agreeing.
    /// </summary>
    public static (AiVersionShadowScore Score, int Unclear) ScoreHandChecked(IEnumerable<AiVersionHandCheck> checks, IEnumerable<AiVersionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentNullException.ThrowIfNull(findings);
        Dictionary<string, AiVersionFinding> byApp = findings.GroupBy(finding => finding.StableProductKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        List<AiVersionShadowOutcome> outcomes = [];
        int unclear = 0;
        foreach (AiVersionHandCheck check in checks)
        {
            if (string.IsNullOrWhiteSpace(check.CheckedVersion))
            {
                unclear++;
                continue;
            }
            string? pageVersion = byApp.TryGetValue(check.StableProductKey, out AiVersionFinding? finding) && finding.Verdict != AiVersionVerdict.Unknown
                ? finding.PageVersion
                : null;
            outcomes.Add(AiVersionShadowScore.Score(pageVersion, check.CheckedVersion));
        }
        return (AiVersionShadowScore.Of(outcomes), unclear);
    }
}

/// <summary>
/// FR-AIV-09 (ADR-038 rule 20): the WinGet comparison sample. An app is in it when WinGet's own source gave the latest version the
/// last check trusted for it: a mapping to WinGet with a version, on an app whose status is up to date or a verified update. That
/// version is the reference; it never reaches the model (only the app's name, publisher, page host and excerpts do).
/// </summary>
public static class AiVersionShadowSample
{
    /// <summary>The WinGet source's id, as the scan records it.</summary>
    public const string WingetSourceId = "winget";

    /// <summary>WinGet's latest version for <paramref name="item"/>, or null when the app isn't in the comparison sample.</summary>
    public static string? WingetVersion(UpdateIntelligenceItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Status is not (UpdateIntelligenceStatus.Current or UpdateIntelligenceStatus.VerifiedUpdate)) return null;
        if (item.Mapping is not { } mapping || !string.Equals(mapping.SourceId, WingetSourceId, StringComparison.OrdinalIgnoreCase)) return null;
        string? version = mapping.CandidateVersion?.Trim();
        return string.IsNullOrEmpty(version) || version.Length > 128 ? null : version;
    }
}

/// <summary>
/// FR-AIV-09: one app's result in the WinGet comparison run, scored against WinGet's version the same way as the hand-checked
/// sample. It is kept apart from findings: it is never shown as an app's result, never a Cyber Essentials note, never actionable.
/// </summary>
public sealed record AiVersionShadowResult(
    string StableProductKey,
    string WingetVersion,
    AiVersionShadowOutcome Outcome,
    AiVersionVerdict Verdict,
    AiVersionReason Reason,
    string? PageVersion,
    string? ModelId,
    long? OutputTokens,
    DateTimeOffset CheckedAtUtc)
{
    /// <summary>
    /// Scores <paramref name="finding"/> against <paramref name="wingetVersion"/>. An Unknown finding scores as Unknown even when it
    /// kept the version it rejected, as for the hand-checked sample. An app that was never asked about (over the run's cap, or refused
    /// by the budget, the test envelope or a stop) measured nothing, so it gives null and is left out of the score.
    /// </summary>
    public static AiVersionShadowResult? Score(AiVersionFinding finding, string wingetVersion)
    {
        ArgumentNullException.ThrowIfNull(finding);
        ArgumentException.ThrowIfNullOrWhiteSpace(wingetVersion);
        if (!IsMeasured(finding.Reason)) return null;
        string? pageVersion = finding.Verdict != AiVersionVerdict.Unknown ? finding.PageVersion : null;
        return new(finding.StableProductKey, wingetVersion, AiVersionShadowScore.Score(pageVersion, wingetVersion), finding.Verdict, finding.Reason,
            finding.PageVersion, finding.ModelId, finding.ModelOutputTokens, finding.CheckedAtUtc);
    }

    /// <summary>False for an app that ended as Unknown only because it was never asked about.</summary>
    public static bool IsMeasured(AiVersionReason reason) => !AiVersionReasons.WasNotAsked(reason);

    /// <summary>The score of each app's newest result.</summary>
    public static AiVersionShadowScore ScoreOf(IEnumerable<AiVersionShadowResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        return AiVersionShadowScore.Of(results.GroupBy(result => result.StableProductKey, StringComparer.Ordinal)
            .Select(group => group.OrderBy(result => result.CheckedAtUtc).Last().Outcome));
    }
}

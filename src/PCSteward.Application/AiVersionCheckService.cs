using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>
/// FR-AIV-01–03, FR-AIV-10: what the AI check shows before any run: the apps it may check (with their candidate pages), where those
/// pages come from, the pages the owner saved, each app's newest stored finding, and the inventory's app names for the page.
/// <see cref="AddressesRead"/> is false when the apps' own addresses couldn't be read, so the page says so instead of a low count.
/// </summary>
public sealed record AiVersionCheckState(
    IReadOnlyList<AiVersionLookupApp> Apps,
    AiVersionSourceCoverage Coverage,
    IReadOnlyDictionary<string, string> OwnerUrls,
    IReadOnlyList<AiVersionFinding> Findings,
    IReadOnlyDictionary<string, string> AppNames,
    bool AddressesRead)
{
    public static AiVersionCheckState Empty { get; } = new([], new(0, 0, 0, 0, 0), new Dictionary<string, string>(), [], new Dictionary<string, string>(), true);

    /// <summary>FR-AIV-09: the WinGet comparison's own apps and results, kept apart from the apps and findings above.</summary>
    public AiVersionComparisonState Comparison { get; init; } = AiVersionComparisonState.Empty;
}

/// <summary>FR-AIV-09: an app WinGet knows, and the latest version WinGet gave for it at the last check.</summary>
public sealed record AiVersionShadowCandidate(AiVersionCandidateApp App, string WingetVersion);

/// <summary>
/// FR-AIV-09 (ADR-038 rule 20): what the WinGet comparison can look at: how many apps WinGet knows, those of them whose installed
/// version can be compared (the ones that have waited longest for a result first), WinGet's version for each, and each app's newest result.
/// </summary>
public sealed record AiVersionComparisonState(
    int WingetApps,
    IReadOnlyList<AiVersionLookupApp> Apps,
    IReadOnlyDictionary<string, string> WingetVersions,
    IReadOnlyDictionary<string, string> AppNames,
    IReadOnlyList<AiVersionShadowResult> Results)
{
    public static AiVersionComparisonState Empty { get; } = new(0, [], new Dictionary<string, string>(), new Dictionary<string, string>(), []);
}

/// <summary>
/// FR-AIV-09: a prepared comparison: the exact requests, and the WinGet versions they will be scored against, fixed when the
/// preview was made. Its own type, so a comparison can't be run as a check (which would save findings) or the other way round.
/// </summary>
public sealed record AiVersionComparisonRun(AiVersionRunPreview Preview, IReadOnlyDictionary<string, string> WingetVersions);

/// <summary>Why a run can't be prepared now. Each has words in <see cref="AiVersionCheckService.BlockText"/>.</summary>
public enum AiVersionCheckBlock
{
    None,

    /// <summary>This build offers no reviewed model for the check (every build but the Claude AI test build, for now).</summary>
    NotInThisBuild,
    NoApps,

    /// <summary>FR-AIV-09: no app WinGet knows has a version that could be compared, so there is nothing to compare.</summary>
    NoWingetApps,
    NotConnected,

    /// <summary>No reviewed model's provider has a saved key.</summary>
    NoModelWithKey,
    PricesNotConfirmed,

    /// <summary>The spending rules would refuse every request now; <see cref="AiVersionCheckReadiness.Spending"/> says which.</summary>
    SpendingRefused,
    Unavailable,
}

/// <summary>What a run would use: the model and the confirmed prices it is priced at, or why there is none.</summary>
public sealed record AiVersionCheckReadiness(AdvisoryAiModelProfile? Model, AdvisoryAiTariff? Tariff, AiVersionCheckBlock Block)
{
    /// <summary>For <see cref="AiVersionCheckBlock.SpendingRefused"/>: the rule that refuses it.</summary>
    public AdvisoryAiReservationProblem Spending { get; init; }

    /// <summary>For a request over the owner's limit per request: the most one could cost and the limit, so the owner knows what to set.</summary>
    public (MicroUsd Needed, MicroUsd Limit)? RequestCap { get; init; }

    /// <summary>Plain words for why nothing can be sent, or empty.</summary>
    public string Why => Block != AiVersionCheckBlock.SpendingRefused ? AiVersionCheckService.BlockText(Block)
        : RequestCap is { } cap ? $"One app could cost up to {cap.Needed.ToDollarString()}, and your limit per request is {cap.Limit.ToDollarString()}. " +
            "Most cost far less, but to run this, raise the limit per request in Settings to at least that. Nothing was sent."
        : AdvisoryAiReservationRule.Explain(Spending) + " Nothing was sent.";

    public bool CanPrepare => Block == AiVersionCheckBlock.None && Model is not null && Tariff is not null;

    public static AiVersionCheckReadiness Blocked(AiVersionCheckBlock block) => new(null, null, block);

    public static AiVersionCheckReadiness Refused(AdvisoryAiReservationProblem problem) => Blocked(AiVersionCheckBlock.SpendingRefused) with { Spending = problem };
}

/// <summary>
/// The pieces a run needs, composed by the desktop app only when this build offers a reviewed model for the check: the workflow
/// (with its page fetcher and ledgered model client), the AI settings and spending ledger, the reviewed models and the one key store.
/// </summary>
public sealed record AiVersionCheckRunParts(
    AiVersionLookupWorkflow Workflow,
    IAdvisoryAiSettingsStore Settings,
    IAdvisoryAiLedger Ledger,
    IReadOnlyList<AdvisoryAiModelProfile> ReviewedModels,
    IAdvisoryAiCredentialStore Credentials,
    AdvisoryAiPaidRequestMode Mode);

/// <summary>
/// FR-AIV-01–10 (ADR-038): the AI check's one service for the desktop page. Loading reads the apps' own addresses, the saved pages
/// and the stored findings, and nothing else. A run is two owner steps: <see cref="PrepareAsync"/> builds the exact requests, opening
/// only pages the owner saved (nothing reaches a model), and <see cref="RunAsync(AiVersionRunPreview, CancellationToken)"/> sends exactly the preview the owner approved and saves the
/// findings. Without <see cref="AiVersionCheckRunParts"/> (every build but the Claude AI test build, for now) nothing is fetched or sent: the
/// owner can still save pages and read stored findings.
/// <para>
/// The caller holds the common data gate around each call that touches the database: a read lease for
/// <c>LoadAsync</c>, the readiness checks and the saved-page writes' callers as for other stores, and the exclusive
/// lease for <see cref="RunAsync(AiVersionRunPreview, CancellationToken)"/> and <see cref="RunComparisonAsync(AiVersionComparisonRun, CancellationToken)"/>, which recover interrupted ledger rows first. <see cref="PrepareAsync"/> reads nothing stored and
/// runs outside the gate, because it waits on the network.
/// </para>
/// </summary>
public sealed class AiVersionCheckService
{
    private readonly IAiVersionLookupStore store;
    private readonly Func<CancellationToken, Task<IReadOnlyCollection<AiVersionDeclaredUrls>?>> declaredUrls;
    private readonly AiVersionCheckRunParts? run;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly DiagnosticRedactionContext? redaction;

    /// <param name="store">The saved pages and findings.</param>
    /// <param name="declaredUrls">Reads the apps' own update and about addresses; null when they couldn't be read.</param>
    /// <param name="run">The run's pieces, or null in a build that offers no reviewed model for the check.</param>
    /// <param name="utcNow">The clock.</param>
    /// <param name="redaction">The PC's account, domain and computer names, removed from every request as from explanations.</param>
    public AiVersionCheckService(IAiVersionLookupStore store, Func<CancellationToken, Task<IReadOnlyCollection<AiVersionDeclaredUrls>?>> declaredUrls,
        AiVersionCheckRunParts? run, Func<DateTimeOffset> utcNow, DiagnosticRedactionContext? redaction = null)
    {
        this.redaction = redaction;
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.declaredUrls = declaredUrls ?? throw new ArgumentNullException(nameof(declaredUrls));
        this.run = run;
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    /// <summary>True only when this build can fetch pages and ask a model.</summary>
    public bool CanCheck => run is not null;

    /// <summary>
    /// FR-AIV-01: the apps a run may check, from the latest scan: only those both trusted sources left with no candidate at all
    /// ("No update source"), each once, with its inventory name, publisher and version. Parts of Windows or of another app
    /// (<see cref="InstalledAppsFilters.IsSystemComponent"/>, such as the Microsoft.UI.Xaml framework), Microsoft Store apps and Steam
    /// games are left out: Windows, the Store and Steam update those themselves, so a paid search would tell the owner nothing.
    /// </summary>
    public static IReadOnlyList<AiVersionCandidateApp> Candidates(IEnumerable<InventoryRow> rows, IEnumerable<UpdateIntelligenceItem> items)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(items);
        HashSet<string> eligible = new(items.Where(AiVersionLookupEligibility.IsEligible).Select(item => item.StableProductKey), StringComparer.Ordinal);
        return [.. rows
            .Where(row => !string.IsNullOrWhiteSpace(row.StableProductKey) && eligible.Contains(row.StableProductKey) && !InstalledAppsFilters.IsSystemComponent(row) &&
                !IsUpdatedElsewhere(row))
            .DistinctBy(row => row.StableProductKey, StringComparer.Ordinal)
            .Select(Candidate)];
    }

    /// <summary>
    /// True for a packaged (Microsoft Store) app and a Steam game, from what the scan recorded: the package provider, WinGet's
    /// <c>MSIX\</c> identity, or Steam's own uninstall key name ("Steam App 292030").
    /// </summary>
    internal static bool IsUpdatedElsewhere(InventoryRow row)
    {
        static bool IsPackaged(InstallationInstance instance) => string.Equals(instance.Provider, "msix", StringComparison.OrdinalIgnoreCase) ||
            instance.ProviderIdentity.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase);
        static bool IsSteamGame(InstallationInstance instance)
        {
            string key = instance.ProviderIdentity[(instance.ProviderIdentity.LastIndexOf('\\') + 1)..];
            return key.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) && key["Steam App ".Length..].All(char.IsAsciiDigit);
        }

        return row.Instances.Any(IsSteamGame) ||
            (row.Instances.Count == 0 ? string.Equals(row.Provider, "msix", StringComparison.OrdinalIgnoreCase) : row.Instances.All(IsPackaged));
    }

    /// <summary>
    /// FR-AIV-09: the apps the WinGet comparison may look at, from the latest scan: only those whose latest version came from WinGet
    /// (<see cref="AiVersionShadowSample"/>), each once. None of them is ever a <see cref="Candidates"/> app.
    /// </summary>
    public static IReadOnlyList<AiVersionShadowCandidate> ShadowCandidates(IEnumerable<InventoryRow> rows, IEnumerable<UpdateIntelligenceItem> items)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(items);
        Dictionary<string, string> known = new(StringComparer.Ordinal);
        foreach (UpdateIntelligenceItem item in items)
        {
            if (AiVersionShadowSample.WingetVersion(item) is { } version) known.TryAdd(item.StableProductKey, version);
        }
        return [.. rows
            .Where(row => !string.IsNullOrWhiteSpace(row.StableProductKey) && known.ContainsKey(row.StableProductKey))
            .DistinctBy(row => row.StableProductKey, StringComparer.Ordinal)
            .Select(row => new AiVersionShadowCandidate(Candidate(row), known[row.StableProductKey]))];
    }

    private static AiVersionCandidateApp Candidate(InventoryRow row) => new(row.StableProductKey, row.Name,
        string.IsNullOrWhiteSpace(row.Publisher) ? null : row.Publisher, string.IsNullOrWhiteSpace(row.Version) ? null : row.Version);

    /// <summary>Reads the apps' own addresses, the saved pages and the newest findings. Nothing is fetched.</summary>
    public Task<AiVersionCheckState> LoadAsync(IReadOnlyList<AiVersionCandidateApp> candidates, CancellationToken cancellationToken) =>
        LoadAsync(candidates, [], cancellationToken);

    /// <summary>As above, with the apps the WinGet comparison may look at (FR-AIV-09) and their newest results.</summary>
    public async Task<AiVersionCheckState> LoadAsync(IReadOnlyList<AiVersionCandidateApp> candidates, IReadOnlyList<AiVersionShadowCandidate> wingetApps, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(wingetApps);
        IReadOnlyCollection<AiVersionDeclaredUrls>? declared;
        try
        {
            declared = await declaredUrls(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            declared = null;
        }
        IReadOnlyDictionary<string, string> owner = await store.GetOwnerUrlsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AiVersionFinding> findings = await store.GetLatestFindingsAsync(cancellationToken).ConfigureAwait(false);
        // Apps never asked about come first, then the oldest results, so a run that stops at its cap is continued by the next one.
        Dictionary<string, DateTimeOffset> asked = new(StringComparer.Ordinal);
        foreach (AiVersionFinding finding in findings.Where(finding => finding.ModelId is not null && !AiVersionReasons.WasNotAsked(finding.Reason)))
            asked[finding.StableProductKey] = finding.CheckedAtUtc;
        IReadOnlyList<AiVersionLookupApp> apps = [.. AiVersionLookupApps.Build(candidates, declared ?? [], owner)
            .OrderBy(app => asked.GetValueOrDefault(app.StableProductKey, DateTimeOffset.MinValue))];
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        foreach (AiVersionCandidateApp app in candidates) names.TryAdd(app.StableProductKey, app.DisplayName);
        // Only findings for apps still on the list are shown: an app that has since gained an update source, or was removed, drops out.
        return new(apps, AiVersionLookupApps.Coverage(apps), owner, [.. findings.Where(finding => names.ContainsKey(finding.StableProductKey))], names, declared is not null)
        {
            Comparison = Comparison(wingetApps, declared ?? [], owner, await store.GetLatestShadowResultsAsync(cancellationToken).ConfigureAwait(false)),
        };
    }

    private static AiVersionComparisonState Comparison(IReadOnlyList<AiVersionShadowCandidate> wingetApps, IReadOnlyCollection<AiVersionDeclaredUrls> declared,
        IReadOnlyDictionary<string, string> owner, IReadOnlyList<AiVersionShadowResult> results)
    {
        Dictionary<string, string> versions = new(StringComparer.Ordinal), names = new(StringComparer.Ordinal);
        foreach (AiVersionShadowCandidate candidate in wingetApps)
        {
            versions.TryAdd(candidate.App.StableProductKey, candidate.WingetVersion);
            names.TryAdd(candidate.App.StableProductKey, candidate.App.DisplayName);
        }
        Dictionary<string, DateTimeOffset> measured = results.ToDictionary(result => result.StableProductKey, result => result.CheckedAtUtc, StringComparer.Ordinal);
        // An app whose version can't be compared would only ever be Unknown, which measures nothing, so it isn't in the sample. Apps with no result yet
        // come first, then the oldest results, so repeated runs work through the whole sample instead of the same few apps.
        IReadOnlyList<AiVersionLookupApp> apps = [.. AiVersionLookupApps.Build([.. wingetApps.Select(candidate => candidate.App)], declared, owner)
            .Where(app => AiVersionFindingRules.HasComparableVersion(app.InstalledVersion))
            .OrderBy(app => measured.TryGetValue(app.StableProductKey, out DateTimeOffset at) ? at : DateTimeOffset.MinValue)];
        return new(versions.Count, apps, versions, names, results);
    }

    public Task<AiVersionUrlProblem> SaveOwnerUrlAsync(string stableProductKey, string url, CancellationToken cancellationToken) =>
        store.SaveOwnerUrlAsync(stableProductKey, url, utcNow(), cancellationToken);

    public Task RemoveOwnerUrlAsync(string stableProductKey, CancellationToken cancellationToken) => store.RemoveOwnerUrlAsync(stableProductKey, cancellationToken);

    /// <summary>
    /// What a run would use now: the default (or only) reviewed model whose provider has a saved key, and its confirmed prices.
    /// Reads settings, the key's presence (never the key) and the tariff.
    /// </summary>
    public Task<AiVersionCheckReadiness> ReadinessAsync(AiVersionCheckState state, string? ownerPick, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        return ReadinessAsync(state.Apps.Count == 0 ? AiVersionCheckBlock.NoApps : AiVersionCheckBlock.None, ownerPick, cancellationToken);
    }

    /// <summary>FR-AIV-09: as <see cref="ReadinessAsync(AiVersionCheckState, string?, CancellationToken)"/>, for the WinGet comparison.</summary>
    public Task<AiVersionCheckReadiness> ComparisonReadinessAsync(AiVersionCheckState state, string? ownerPick, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        return ReadinessAsync(state.Comparison.Apps.Count == 0 ? AiVersionCheckBlock.NoWingetApps : AiVersionCheckBlock.None, ownerPick, cancellationToken);
    }

    private async Task<AiVersionCheckReadiness> ReadinessAsync(AiVersionCheckBlock apps, string? ownerPick, CancellationToken cancellationToken)
    {
        if (run is null) return AiVersionCheckReadiness.Blocked(AiVersionCheckBlock.NotInThisBuild);
        if (apps != AiVersionCheckBlock.None) return AiVersionCheckReadiness.Blocked(apps);
        AdvisoryAiSettings current = await run.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!current.Connected) return AiVersionCheckReadiness.Blocked(AiVersionCheckBlock.NotConnected);
        AdvisoryAiCredentialPresence presence = await run.Credentials.CheckPresenceAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AdvisoryAiModelProfile> available = AiVersionLookupModels.Available(run.ReviewedModels,
            presence == AdvisoryAiCredentialPresence.Present ? [run.Credentials.Provider] : []);
        if (AiVersionLookupModels.Choose(available, ownerPick) is not AdvisoryAiModelProfile model) return AiVersionCheckReadiness.Blocked(AiVersionCheckBlock.NoModelWithKey);
        AdvisoryAiTariff? tariff = await run.Settings.GetLatestTariffAsync(model.ModelId, model.ServiceTier, cancellationToken).ConfigureAwait(false);
        if (tariff is null || !tariff.IsCurrent(utcNow()) || tariff.Validate(model) != AdvisoryAiTariffProblem.None)
            return AiVersionCheckReadiness.Blocked(AiVersionCheckBlock.PricesNotConfirmed);
        // The state of the spending record (earlier use, a pause, a new month…) is checked before any page is fetched, at no cost.
        AdvisoryAiReservationProblem problem = await run.Ledger.CheckReservationAsync(MicroUsd.Zero, run.Mode, tariff, model, utcNow(), cancellationToken).ConfigureAwait(false);
        return problem == AdvisoryAiReservationProblem.None ? new(model, tariff, AiVersionCheckBlock.None) : AiVersionCheckReadiness.Refused(problem);
    }

    /// <summary>
    /// Whether the spending rules would refuse every request in <paramref name="preview"/> now, checked with its cheapest one, so the
    /// owner is never asked to approve a run that can't be sent. Reads the limits and the ledger; each request is still reserved on
    /// its own when it is sent. A preview with nothing to send is never refused.
    /// </summary>
    public async Task<AiVersionCheckReadiness> SendReadinessAsync(AiVersionRunPreview preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (run is null) return AiVersionCheckReadiness.Blocked(AiVersionCheckBlock.NotInThisBuild);
        AiVersionCheckReadiness ready = new(preview.Model, preview.Tariff, AiVersionCheckBlock.None);
        if (preview.Plan.Included.Count == 0) return ready;
        // Every request must fit the owner's limit per request: otherwise the approved run would skip some of its apps.
        MicroUsd dearest = new(preview.Plan.Included.Max(planned => planned.WorstCase.Value));
        AdvisoryAiLimits limits = (await run.Settings.GetSettingsAsync(cancellationToken).ConfigureAwait(false)).Limits;
        MicroUsd cheapest = new(preview.Plan.Included.Min(planned => planned.WorstCase.Value));
        AdvisoryAiReservationProblem problem = await run.Ledger.CheckReservationAsync(cheapest, run.Mode, preview.Tariff, preview.Model, utcNow(), cancellationToken).ConfigureAwait(false);
        if (problem is AdvisoryAiReservationProblem.None or AdvisoryAiReservationProblem.AboveRequestCap && dearest > limits.RequestCap)
            return AiVersionCheckReadiness.Refused(AdvisoryAiReservationProblem.AboveRequestCap) with { RequestCap = (dearest, limits.RequestCap) };
        return problem == AdvisoryAiReservationProblem.None ? ready : AiVersionCheckReadiness.Refused(problem);
    }

    /// <summary>
    /// Builds the exact requests, opening only the pages the owner saved, priced at <paramref name="ready"/>'s tariff. Nothing reaches a model.
    /// Returns the preview and its words; approving it is the owner's next step.
    /// </summary>
    public async Task<(AiVersionRunPreview? Preview, AiVersionPreviewView? View)> PrepareAsync(AiVersionCheckState state, AiVersionCheckReadiness ready,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(ready);
        if (run is null || !ready.CanPrepare) return (null, null);
        AiVersionRunPreview preview = await run.Workflow.PrepareAsync(state.Apps, ready.Model!, ready.Tariff!, AiVersionRunSettings.Defaults, redaction, cancellationToken).ConfigureAwait(false);
        return (preview, AiVersionCheckPresentation.Preview(preview, state.Coverage, state.AppNames));
    }

    /// <summary>
    /// Sends exactly the approved <paramref name="preview"/> and saves a finding for every app in it. Each request is sent only at the
    /// preview's prices (a tariff confirmed since then sends nothing). The caller holds the exclusive data-operation lease.
    /// </summary>
    public Task<IReadOnlyList<AiVersionFinding>> RunAsync(AiVersionRunPreview preview, CancellationToken cancellationToken) =>
        RunAsync(preview, null, CancellationToken.None, cancellationToken);

    /// <summary>As above; <paramref name="asking"/> hears which app of how many is being asked, and <paramref name="stop"/> ends the run between two apps.</summary>
    public async Task<IReadOnlyList<AiVersionFinding>> RunAsync(AiVersionRunPreview preview, Action<int, int>? asking, CancellationToken stop, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (run is null) return [];
        _ = await run.Ledger.RecoverInterruptedAsync(utcNow(), CancellationToken.None).ConfigureAwait(false);
        // Each app's finding is saved before the next app is asked, and even when the owner stopped part-way: it has been paid for and is
        // evidence. If one can't be saved the run ends there, so nothing more is spent on answers that would be lost.
        return await run.Workflow.RunAsync(preview, new(asking, findings => store.SaveFindingsAsync(findings, CancellationToken.None), stop), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// FR-AIV-09 (ADR-038 rule 20): prepares a WinGet comparison exactly as a check is prepared, for at most one run's worth of apps
    /// (<see cref="AiVersionRunSettings.Comparison"/>), so nothing is prepared that the run could not use. WinGet's versions stay
    /// here: no request carries one. Nothing reaches a model until the owner approves the preview.
    /// </summary>
    public async Task<(AiVersionComparisonRun? Run, AiVersionPreviewView? View)> PrepareComparisonAsync(AiVersionCheckState state, AiVersionCheckReadiness ready,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(ready);
        if (run is null || !ready.CanPrepare) return (null, null);
        AiVersionRunSettings settings = AiVersionRunSettings.Comparison;
        AiVersionLookupApp[] apps = [.. state.Comparison.Apps.Take(settings.MaximumApps)];
        AiVersionRunPreview preview = await run.Workflow.PrepareAsync(apps, ready.Model!, ready.Tariff!, settings, redaction, cancellationToken).ConfigureAwait(false);
        Dictionary<string, string> versions = apps.ToDictionary(app => app.StableProductKey, app => state.Comparison.WingetVersions[app.StableProductKey], StringComparer.Ordinal);
        return (new(preview, versions), AiVersionCheckPresentation.ComparisonPreview(preview, state.Comparison));
    }

    /// <summary>
    /// Sends exactly the approved comparison and saves each app's score against WinGet. It never saves a finding, so nothing here is
    /// shown as an app's result or as a Cyber Essentials note. The caller holds the exclusive data-operation lease.
    /// </summary>
    public Task<IReadOnlyList<AiVersionShadowResult>> RunComparisonAsync(AiVersionComparisonRun comparison, CancellationToken cancellationToken) =>
        RunComparisonAsync(comparison, null, CancellationToken.None, cancellationToken);

    /// <summary>As above, with the same progress and stop as a check.</summary>
    public async Task<IReadOnlyList<AiVersionShadowResult>> RunComparisonAsync(AiVersionComparisonRun comparison, Action<int, int>? asking, CancellationToken stop, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        if (run is null) return [];
        _ = await run.Ledger.RecoverInterruptedAsync(utcNow(), CancellationToken.None).ConfigureAwait(false);
        List<AiVersionShadowResult> results = [];
        // Saved app by app, as for a check: what was asked has been paid for.
        _ = await run.Workflow.RunAsync(comparison.Preview, new(asking, async findings =>
        {
            AiVersionShadowResult[] scored = [.. findings
                .Select(finding => AiVersionShadowResult.Score(finding, comparison.WingetVersions[finding.StableProductKey]))
                .OfType<AiVersionShadowResult>()];
            await store.SaveShadowResultsAsync(scored, CancellationToken.None).ConfigureAwait(false);
            results.AddRange(scored);
        }, stop), cancellationToken).ConfigureAwait(false);
        return results;
    }

    /// <summary>Plain words for a blocked run.</summary>
    public static string BlockText(AiVersionCheckBlock block) => block switch
    {
        AiVersionCheckBlock.None => string.Empty,
        AiVersionCheckBlock.NotInThisBuild => "This version of PC Steward doesn't ask AI about app versions yet.",
        AiVersionCheckBlock.NoApps => "There's nothing for the AI check to look at: every app has an update source, or is updated by Windows, the Microsoft Store or Steam.",
        AiVersionCheckBlock.NoWingetApps => "WinGet knows no app here whose installed version can be compared, so there's nothing to compare.",
        AiVersionCheckBlock.NotConnected => "AI isn't connected. Connect it in Settings first.",
        AiVersionCheckBlock.NoModelWithKey => "No AI key that this check can use is saved. Add your Anthropic key in Settings first.",
        AiVersionCheckBlock.PricesNotConfirmed => "Confirm the model's current prices in Settings first. Confirmed prices last 24 hours.",
        AiVersionCheckBlock.SpendingRefused => "Your AI spending rules don't allow a request just now. Nothing was sent.",
        AiVersionCheckBlock.Unavailable => "PC Steward couldn't read its AI settings just now. Nothing was fetched or sent. Try again.",
        _ => "The AI check can't run just now.",
    };

    /// <summary>Plain words for a saved page that was refused.</summary>
    public static string UrlProblemText(AiVersionUrlProblem problem) => problem switch
    {
        AiVersionUrlProblem.None => "Saved.",
        AiVersionUrlProblem.Missing => "Enter the page's address.",
        AiVersionUrlProblem.TooLong => "That address is too long.",
        AiVersionUrlProblem.NotAbsolute => "Enter the whole address, starting with https://.",
        AiVersionUrlProblem.NotHttps => "Only https:// pages can be used.",
        AiVersionUrlProblem.HasUserInfo => "The address can't contain a user name or password.",
        AiVersionUrlProblem.NotDefaultPort => "The address can't name a port.",
        AiVersionUrlProblem.IpLiteral or AiVersionUrlProblem.NotPublicName => "Use a page on the app maker's public website, not a number or a local name.",
        _ => "PC Steward can't use that address.",
    };
}

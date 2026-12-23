using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>FR-AIV-03 (ADR-038 rule 7): how one page fetch ended. Only <see cref="Fetched"/> carries a page.</summary>
public enum AiVersionFetchOutcome
{
    Fetched,

    /// <summary>A redirect, or an address the name resolved to, broke the source rules. Nothing was read.</summary>
    Refused,

    /// <summary>Connecting, TLS, timeout or a non-success HTTP status.</summary>
    Failed,

    /// <summary>The response was not text, HTML, XML, JSON, RSS or Atom.</summary>
    NotText,

    /// <summary>The body was over 2 MiB after decompression.</summary>
    TooLarge,
}

/// <summary>One fetch's result: the evidence and decoded text of a fetched page, or why there is none.</summary>
public sealed record AiVersionPageFetch(AiVersionFetchOutcome Outcome, AiVersionPageEvidence? Evidence, AiVersionPageKind Kind, string? Content)
{
    public static AiVersionPageFetch Of(AiVersionFetchOutcome outcome) => new(outcome, null, AiVersionPageKind.PlainText, null);
}

/// <summary>
/// FR-AIV-02/03 (ADR-038 rules 4–8): fetches one admitted source page with the source rules applied at every step: https only, at most
/// 3 redirects each checked by <see cref="AiVersionSourcePolicy.IsAllowedRedirect"/>, public addresses only, 15 seconds, 2 MiB, no
/// cookies or credentials, text content only. Composed only by the desktop app.
/// </summary>
public interface IAiVersionPageFetcher
{
    Task<AiVersionPageFetch> FetchAsync(AiVersionSource source, CancellationToken cancellationToken);
}

/// <summary>How asking the model ended.</summary>
public enum AiVersionModelOutcome
{
    /// <summary>A completed answer arrived; its text is read strictly next.</summary>
    Answered,

    /// <summary>The model stopped early, declined, or the response was malformed.</summary>
    NoUsableAnswer,

    /// <summary>Nothing was sent (no key, paid requests off, the approval no longer matches, the budget refused it).</summary>
    NotSent,

    /// <summary>Sent, but no response could be read (timeout, connection, HTTP error).</summary>
    Failed,

    /// <summary>ADR-038 "First use": the model used its whole output limit (thinking included) before it finished answering.</summary>
    RanOutOfOutput,
}

public sealed record AiVersionModelReply(AiVersionModelOutcome Outcome, string? AnswerText)
{
    /// <summary>Output tokens the provider reported (thinking included), when its usage could be trusted (outside review item 5).</summary>
    public long? OutputTokens { get; init; }

    /// <summary>What the spending ledger holds for this request: its real cost, or its whole reservation when that isn't known. Zero when nothing was sent.</summary>
    public MicroUsd Charged { get; init; } = MicroUsd.Zero;

    /// <summary>FR-AIV-12: for a search request, the pages its web searches returned.</summary>
    public IReadOnlyList<AiVersionSearchResult> SearchResults { get; init; } = [];

    /// <summary>For <see cref="AiVersionModelOutcome.NotSent"/>: why, so the owner is told instead of only "Not sent".</summary>
    public AiVersionReason NotSentReason { get; init; } = AiVersionReason.ModelNotAsked;

    public static AiVersionModelReply NotSent(AiVersionReason reason) => new(AiVersionModelOutcome.NotSent, null) { NotSentReason = reason };

    public static AiVersionModelReply Of(AiVersionModelOutcome outcome) => new(outcome, null);
}

/// <summary>
/// FR-AIV-06/08 (ADR-038 rules 13, 17–18): sends one approved lookup request, exactly its bytes, once, to its model's provider, under
/// an ADR-029 reservation. Composed only by the desktop app; the scheduled host and the elevated helper have no implementation.
/// </summary>
public interface IAiVersionModelClient
{
    /// <summary>
    /// Sends <paramref name="request"/> only at the price the owner approved: when the confirmed tariff has changed since the run
    /// preview, or the request's worst case is no longer <paramref name="approved"/>'s, it is NotSent and a fresh preview is needed.
    /// </summary>
    Task<AiVersionModelReply> AskAsync(AiVersionLookupRequest request, AiVersionApprovedCost approved, CancellationToken cancellationToken);
}

/// <summary>
/// FR-AIV-08 (ADR-038 rule 17; ADR-029): the price one request was approved at in the run preview: the exact confirmed tariff the
/// preview was priced with, and that request's worst case under it. Dispatch never reprices an approved request.
/// </summary>
public sealed record AiVersionApprovedCost(AdvisoryAiTariff Tariff, MicroUsd WorstCase);

/// <summary>
/// Outside review item 9 (ADR-038 rule 11): the AI-phrase filter is a filter, not a security boundary. A phrase list is easy to
/// evade, so every safety property is also tested with it switched off; production always has it on.
/// </summary>
internal sealed record AiVersionPageScreening(bool RefusePagesAimedAtAi)
{
    public static AiVersionPageScreening Default { get; } = new(true);
}

/// <summary>One app a run may check, as the inventory knows it. Paths and other local details are never part of it.</summary>
public sealed record AiVersionLookupApp(string StableProductKey, string DisplayName, string? Publisher, string? InstalledVersion, IReadOnlyList<AiVersionSourceCandidate> Sources);

/// <summary>
/// FR-AIV-08 (ADR-038 rule 17): what the owner reviews before anything is sent: each request's exact body and worst case, the run's
/// worst case and cap, the apps left out over the cap, and the apps already settled without asking a model (no source, a refused or
/// failed fetch, text aimed at AI, no version on the page). Approving it approves these bytes only, at <see cref="Tariff"/>'s prices: if
/// the owner confirms another tariff before the run, every request is NotSent and the run needs a fresh preview.
/// </summary>
public sealed record AiVersionRunPreview(
    AdvisoryAiModelProfile Model,
    AdvisoryAiTariff Tariff,
    AiVersionRunPlan Plan,
    IReadOnlyDictionary<string, AiVersionPageEvidence> Pages,
    IReadOnlyDictionary<string, string?> InstalledVersions,
    IReadOnlyList<AiVersionFinding> SettledWithoutModel)
{
    /// <summary>
    /// FR-AIV-12: apps whose search request would be word for word another's (one app installed twice), by the app that is asked about.
    /// They are never sent; each gets its own finding from the same answer.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> SameSearch { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>
    /// Outside review item 13: one short line per app that will be sent (name as sent, page host, how many excerpts, the request's
    /// size and worst case), so a run of 20 apps can be reviewed at a glance. Each line's exact bytes stay in <see cref="Plan"/>,
    /// shown when the owner expands it; approving still approves those bytes.
    /// </summary>
    public IReadOnlyList<AiVersionPreviewLine> Summary =>
    [
        .. Plan.Included.Select(planned => new AiVersionPreviewLine(
            planned.Request.StableProductKey,
            planned.Request.Input.AppName,
            planned.Request.Input.PageHost,
            planned.Request.IsSearch ? AiVersionSourceOrigin.WebSearch : Pages[planned.Request.StableProductKey].Source.Origin,
            !planned.Request.IsSearch && Pages[planned.Request.StableProductKey].Source.QueryRemoved,
            planned.Request.Excerpts.Count,
            planned.Request.Body.Length,
            planned.WorstCase)),
    ];
}

/// <summary>
/// One app's line in the run preview's summary (outside review item 13). For a search, <paramref name="PageHost"/> is the app's own
/// website as sent with the question, or empty.
/// </summary>
public sealed record AiVersionPreviewLine(string StableProductKey, string AppNameAsSent, string PageHost, AiVersionSourceOrigin Origin, bool QueryRemoved,
    int ExcerptCount, int BodyBytes, MicroUsd WorstCase);

/// <summary>
/// What the caller of a run may hear and do while it goes on: <paramref name="Asking"/> says which request is being sent (from one) and of
/// how many; <paramref name="Decided"/> gets each app's findings as soon as they are decided, so what was paid for is kept even if the app
/// closes part-way; and <paramref name="Stop"/> ends the run before its next request. A request already sent is always waited for, because
/// Anthropic charges for it whether or not anyone reads the answer.
/// </summary>
public sealed record AiVersionRunWatch(Action<int, int>? Asking, Func<IReadOnlyList<AiVersionFinding>, Task>? Decided, CancellationToken Stop);

/// <summary>
/// FR-AIV-01 to FR-AIV-08 and FR-AIV-12 (ADR-038): one run of the AI version check, in the only order the design allows.
/// <see cref="PrepareAsync"/> builds a web-search request for each eligible app and opens no page, except for an app the owner saved
/// a page for: there it fetches that page, removes hidden content, refuses pages with text aimed at AI or with no
/// version, builds each exact request and plans the run under its cap. Nothing reaches a model there. <see cref="RunAsync(AiVersionRunPreview, CancellationToken)"/> then
/// sends exactly the approved requests, reads each answer strictly and decides every finding in code. Every app ends with a finding;
/// Unknown is the default whenever anything is in doubt, and no finding is ever actionable.
/// </summary>
public sealed class AiVersionLookupWorkflow
{
    private readonly IAiVersionPageFetcher pages;
    private readonly IAiVersionModelClient model;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly AiVersionPageScreening screening;

    public AiVersionLookupWorkflow(IAiVersionPageFetcher pages, IAiVersionModelClient model, Func<DateTimeOffset> utcNow)
        : this(pages, model, utcNow, AiVersionPageScreening.Default)
    {
    }

    /// <summary>Tests only: lets a test switch the AI-phrase filter off to show the other rules hold without it (outside review item 9).</summary>
    internal AiVersionLookupWorkflow(IAiVersionPageFetcher pages, IAiVersionModelClient model, Func<DateTimeOffset> utcNow, AiVersionPageScreening screening)
    {
        this.pages = pages ?? throw new ArgumentNullException(nameof(pages));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        this.screening = screening ?? throw new ArgumentNullException(nameof(screening));
    }

    public async Task<AiVersionRunPreview> PrepareAsync(IReadOnlyList<AiVersionLookupApp> apps, AdvisoryAiModelProfile chosenModel, AdvisoryAiTariff tariff,
        AiVersionRunSettings settings, DiagnosticRedactionContext? redaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(apps);
        ArgumentNullException.ThrowIfNull(chosenModel);
        ArgumentNullException.ThrowIfNull(tariff);
        ArgumentNullException.ThrowIfNull(settings);

        List<AiVersionFinding> settled = [];
        List<AiVersionLookupRequest> requests = [];
        Dictionary<string, AiVersionPageEvidence> evidence = new(StringComparer.Ordinal);
        Dictionary<string, string?> installed = new(StringComparer.Ordinal);
        Dictionary<string, string> searches = new(StringComparer.Ordinal);
        Dictionary<string, List<string>> same = new(StringComparer.Ordinal);
        foreach (AiVersionLookupApp app in apps.DistinctBy(app => app.StableProductKey, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            installed[app.StableProductKey] = app.InstalledVersion;
            AiVersionFinding Unknown(AiVersionReason reason, AiVersionPageEvidence? page = null) => page is null
                ? AiVersionFinding.UnknownFor(app.StableProductKey, reason, app.InstalledVersion, utcNow())
                : AiVersionFinding.UnknownFor(app.StableProductKey, reason, app.InstalledVersion, utcNow()) with
                {
                    SourceOrigin = page.Source.Origin, RequestedUrl = page.Source.Url, FinalUrl = page.FinalUrl, FetchedAtUtc = page.FetchedAtUtc,
                    HttpStatus = page.HttpStatus, PageSha256 = page.Sha256Hex
                };

            if (!app.Sources.Any(candidate => candidate.Origin == AiVersionSourceOrigin.OwnerSaved))
            {
                // Without an installed version to compare with, no answer could help, so none is paid for.
                if (!AiVersionFindingRules.HasComparableVersion(app.InstalledVersion))
                {
                    settled.Add(Unknown(string.IsNullOrWhiteSpace(app.InstalledVersion) ? AiVersionReason.InstalledVersionMissing : AiVersionReason.VersionNotComparable));
                    continue;
                }
                // FR-AIV-12: the app's own address only tells Claude who the maker is. PC Steward doesn't open it.
                if (AiVersionSearchInput.Create(app.DisplayName, app.Publisher, AiVersionSourcePolicy.Choose(app.Sources)?.Url, redaction) is not AiVersionLookupInput question ||
                    AiVersionSearchInput.TryBuild(app.StableProductKey, question, chosenModel, AiVersionSearchTerms.Limits, out AiVersionLookupRequest? search) != AiVersionRequestProblem.None ||
                    search is null)
                {
                    settled.Add(Unknown(AiVersionReason.RequestNotBuilt));
                    continue;
                }
                if (searches.TryGetValue(search.BodyText, out string? asked))
                {
                    if (!same.TryGetValue(asked, out List<string>? others)) same[asked] = others = [];
                    others.Add(app.StableProductKey);
                    continue;
                }
                searches[search.BodyText] = app.StableProductKey;
                requests.Add(search);
                continue;
            }
            if (AiVersionSourcePolicy.Choose(app.Sources.Where(candidate => candidate.Origin == AiVersionSourceOrigin.OwnerSaved)) is not AiVersionSource source)
            {
                settled.Add(Unknown(AiVersionReason.SourceRefused));
                continue;
            }

            AiVersionPageFetch fetch = await pages.FetchAsync(source, cancellationToken).ConfigureAwait(false);
            if (fetch.Outcome != AiVersionFetchOutcome.Fetched || fetch.Evidence is null || fetch.Content is null)
            {
                settled.Add(Unknown(fetch.Outcome switch
                {
                    AiVersionFetchOutcome.Refused => AiVersionReason.SourceRefused,
                    AiVersionFetchOutcome.NotText => AiVersionReason.ContentNotText,
                    AiVersionFetchOutcome.TooLarge => AiVersionReason.PageTooLarge,
                    _ => AiVersionReason.FetchFailed,
                }));
                continue;
            }

            AiVersionPageEvidence page = fetch.Evidence;
            // Outside review item 11 (ADR-038 rule 21): a release feed is read by code, and no model is asked.
            AiVersionFeedRead feed = AiVersionFeedReader.Read(fetch.Content, fetch.Kind, page.FinalUrl, app.DisplayName, app.Publisher);
            if (feed.Kind != AiVersionFeedKind.NotAFeed)
            {
                settled.Add(AiVersionFindingRules.DecideFromFeed(app.StableProductKey, app.InstalledVersion, page, feed, utcNow()));
                continue;
            }
            if (screening.RefusePagesAimedAtAi && AiVersionPageText.ContainsTextAimedAtAi(fetch.Content))
            {
                settled.Add(Unknown(AiVersionReason.PageHasTextAimedAtAi, page));
                continue;
            }
            string visible = AiVersionPageText.VisibleText(fetch.Content, fetch.Kind);
            IReadOnlyList<string> excerpts = AiVersionPageText.Excerpts(visible, app.DisplayName, redaction);
            if (excerpts.Count == 0)
            {
                settled.Add(Unknown(AiVersionReason.NoVersionOnPage, page));
                continue;
            }
            if (AiVersionLookupInput.Create(app.DisplayName, app.Publisher, page.FinalUrl, excerpts, redaction) is not AiVersionLookupInput input ||
                AiVersionLookupRequest.TryBuildFitting(app.StableProductKey, input, chosenModel, settings.Limits, settings.RunCap, out AiVersionLookupRequest? request) != AiVersionRequestProblem.None ||
                request is null)
            {
                settled.Add(Unknown(AiVersionReason.RequestNotBuilt, page));
                continue;
            }
            evidence[app.StableProductKey] = page;
            requests.Add(request);
        }

        AiVersionRunPlan plan = AiVersionRunPlan.Create(requests, tariff, settings);
        foreach (AiVersionLookupRequest leftOut in plan.LeftOutOverCap)
        {
            if (leftOut.IsSearch)
            {
                foreach (string key in (string[])[leftOut.StableProductKey, .. same.GetValueOrDefault(leftOut.StableProductKey, [])])
                    settled.Add(AiVersionFinding.UnknownFor(key, AiVersionReason.OverRunCap, installed[key], utcNow()));
                continue;
            }
            AiVersionPageEvidence page = evidence[leftOut.StableProductKey];
            settled.Add(AiVersionFinding.UnknownFor(leftOut.StableProductKey, AiVersionReason.OverRunCap, installed[leftOut.StableProductKey], utcNow()) with
            {
                SourceOrigin = page.Source.Origin, RequestedUrl = page.Source.Url, FinalUrl = page.FinalUrl, FetchedAtUtc = page.FetchedAtUtc,
                HttpStatus = page.HttpStatus, PageSha256 = page.Sha256Hex
            });
        }
        HashSet<string> sent = new(plan.Included.Select(planned => planned.Request.StableProductKey), StringComparer.Ordinal);
        return new(chosenModel, tariff, plan, evidence, installed, settled)
        {
            SameSearch = same.Where(pair => sent.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Sends exactly the requests in the approved <paramref name="preview"/>, one at a time, and returns a finding for every app in
    /// it. Before each one it checks that the request's worst case still fits the run's cap beside what the run has been charged so
    /// far; once one doesn't, the rest end as <see cref="AiVersionReason.OverRunCap"/>. Cancelling stops before the next request; apps not asked end as Unknown (<see cref="AiVersionReason.ModelNotAsked"/>).
    /// </summary>
    public Task<IReadOnlyList<AiVersionFinding>> RunAsync(AiVersionRunPreview preview, CancellationToken cancellationToken) =>
        RunAsync(preview, null, cancellationToken);

    /// <summary>As above. <paramref name="watch"/> hears each app's findings as soon as they are decided, and can stop the run between two apps.</summary>
    public async Task<IReadOnlyList<AiVersionFinding>> RunAsync(AiVersionRunPreview preview, AiVersionRunWatch? watch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        List<AiVersionFinding> findings = [.. preview.SettledWithoutModel];
        int told = 0, asking = 0;
        async Task TellAsync()
        {
            if (watch?.Decided is { } decided && findings.Count > told) await decided([.. findings.Skip(told)]).ConfigureAwait(false);
            told = findings.Count;
        }

        await TellAsync().ConfigureAwait(false);
        MicroUsd charged = MicroUsd.Zero;
        foreach (AiVersionPlannedRequest planned in preview.Plan.Included)
        {
            await TellAsync().ConfigureAwait(false);
            asking++;
            AiVersionLookupRequest request = planned.Request;
            AiVersionPageEvidence? page = preview.Pages.GetValueOrDefault(request.StableProductKey);
            string? installedVersion = preview.InstalledVersions[request.StableProductKey];
            AiVersionFinding NotAnswered(AiVersionReason reason)
            {
                AiVersionFinding unknown = AiVersionFinding.UnknownFor(request.StableProductKey, reason, installedVersion, utcNow()) with { ModelId = request.Model.ModelId };
                return page is null
                    ? unknown with { SourceOrigin = AiVersionSourceOrigin.WebSearch }
                    : unknown with
                    {
                        SourceOrigin = page.Source.Origin, RequestedUrl = page.Source.Url, FinalUrl = page.FinalUrl, FetchedAtUtc = page.FetchedAtUtc,
                        HttpStatus = page.HttpStatus, PageSha256 = page.Sha256Hex
                    };
            }
            // One answer can be about more than one installed copy; each copy is compared with its own version.
            void Add(AiVersionFinding finding)
            {
                findings.Add(finding);
                foreach (string other in preview.SameSearch.GetValueOrDefault(request.StableProductKey, []))
                    findings.Add(finding with { StableProductKey = other, InstalledVersion = preview.InstalledVersions[other] });
            }

            if (cancellationToken.IsCancellationRequested || watch is { Stop.IsCancellationRequested: true })
            {
                Add(NotAnswered(AiVersionReason.ModelNotAsked));
                continue;
            }
            if (!preview.Plan.StaysUnderCap(charged, planned.WorstCase))
            {
                Add(NotAnswered(AiVersionReason.OverRunCap));
                continue;
            }
            AiVersionModelReply reply;
            watch?.Asking?.Invoke(asking, preview.Plan.Included.Count);
            try
            {
                reply = await model.AskAsync(request, new(preview.Tariff, planned.WorstCase), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Add(NotAnswered(AiVersionReason.ModelNotAsked));
                continue;
            }
            charged = MicroUsd.Add(charged, reply.Charged);
            if (page is null && reply.Outcome == AiVersionModelOutcome.Answered)
            {
                AiVersionAnswer answer = AiVersionAnswerReader.ReadSearch(reply.AnswerText);
                foreach (string key in (string[])[request.StableProductKey, .. preview.SameSearch.GetValueOrDefault(request.StableProductKey, [])])
                {
                    findings.Add(AiVersionSearchFindings.Decide(request, preview.InstalledVersions[key], answer, reply.SearchResults, utcNow()) with
                    {
                        StableProductKey = key, ModelOutputTokens = reply.OutputTokens
                    });
                }
                continue;
            }
            AiVersionFinding finding = reply.Outcome switch
            {
                AiVersionModelOutcome.Answered when page is not null => AiVersionFindingRules.Decide(request, installedVersion, page, AiVersionAnswerReader.Read(reply.AnswerText), utcNow()),
                AiVersionModelOutcome.NoUsableAnswer => NotAnswered(AiVersionReason.AnswerMalformed),
                AiVersionModelOutcome.RanOutOfOutput => NotAnswered(AiVersionReason.OutputLimitReached),
                AiVersionModelOutcome.NotSent => NotAnswered(reply.NotSentReason),
                _ => NotAnswered(AiVersionReason.ModelCallFailed),
            };
            Add(finding with { ModelOutputTokens = reply.OutputTokens });
        }
        await TellAsync().ConfigureAwait(false);
        return findings;
    }
}

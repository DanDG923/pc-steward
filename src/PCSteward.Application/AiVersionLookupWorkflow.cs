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
}

public sealed record AiVersionModelReply(AiVersionModelOutcome Outcome, string? AnswerText)
{
    public static AiVersionModelReply Of(AiVersionModelOutcome outcome) => new(outcome, null);
}

/// <summary>
/// FR-AIV-06/08 (ADR-038 rules 13, 17–18): sends one approved lookup request, exactly its bytes, once, to its model's provider, under
/// an ADR-029 reservation. Composed only by the desktop app; the scheduled host and the elevated helper have no implementation.
/// </summary>
public interface IAiVersionModelClient
{
    Task<AiVersionModelReply> AskAsync(AiVersionLookupRequest request, CancellationToken cancellationToken);
}

/// <summary>One app a run may check, as the inventory knows it. Paths and other local details are never part of it.</summary>
public sealed record AiVersionLookupApp(string StableProductKey, string DisplayName, string? Publisher, string? InstalledVersion, IReadOnlyList<AiVersionSourceCandidate> Sources);

/// <summary>
/// FR-AIV-08 (ADR-038 rule 17): what the owner reviews before anything is sent: each request's exact body and worst case, the run's
/// worst case and cap, the apps left out over the cap, and the apps already settled without asking a model (no source, a refused or
/// failed fetch, text aimed at AI, no version on the page). Approving it approves these bytes only.
/// </summary>
public sealed record AiVersionRunPreview(
    AdvisoryAiModelProfile Model,
    AiVersionRunPlan Plan,
    IReadOnlyDictionary<string, AiVersionPageEvidence> Pages,
    IReadOnlyDictionary<string, string?> InstalledVersions,
    IReadOnlyList<AiVersionFinding> SettledWithoutModel);

/// <summary>
/// FR-AIV-01 to FR-AIV-08 (ADR-038): one run of the AI page check, in the only order the design allows. <see cref="PrepareAsync"/>
/// chooses each eligible app's source, fetches the page, removes hidden content, refuses pages with text aimed at AI or with no
/// version, builds each exact request and plans the run under its cap. Nothing reaches a model there. <see cref="RunAsync"/> then
/// sends exactly the approved requests, reads each answer strictly and decides every finding in code. Every app ends with a finding;
/// Unknown is the default whenever anything is in doubt, and no finding is ever actionable.
/// </summary>
public sealed class AiVersionLookupWorkflow
{
    private readonly IAiVersionPageFetcher pages;
    private readonly IAiVersionModelClient model;
    private readonly Func<DateTimeOffset> utcNow;

    public AiVersionLookupWorkflow(IAiVersionPageFetcher pages, IAiVersionModelClient model, Func<DateTimeOffset> utcNow)
    {
        this.pages = pages ?? throw new ArgumentNullException(nameof(pages));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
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

            if (app.Sources.Count == 0)
            {
                settled.Add(Unknown(AiVersionReason.NoSource));
                continue;
            }
            if (AiVersionSourcePolicy.Choose(app.Sources) is not AiVersionSource source)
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
            if (AiVersionPageText.ContainsTextAimedAtAi(fetch.Content))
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
            AiVersionPageEvidence page = evidence[leftOut.StableProductKey];
            settled.Add(AiVersionFinding.UnknownFor(leftOut.StableProductKey, AiVersionReason.OverRunCap, installed[leftOut.StableProductKey], utcNow()) with
            {
                SourceOrigin = page.Source.Origin, RequestedUrl = page.Source.Url, FinalUrl = page.FinalUrl, FetchedAtUtc = page.FetchedAtUtc,
                HttpStatus = page.HttpStatus, PageSha256 = page.Sha256Hex
            });
        }
        return new(chosenModel, plan, evidence, installed, settled);
    }

    /// <summary>
    /// Sends exactly the requests in the approved <paramref name="preview"/>, one at a time, and returns a finding for every app in
    /// it. Cancelling stops before the next request; apps not asked end as Unknown (<see cref="AiVersionReason.ModelNotAsked"/>).
    /// </summary>
    public async Task<IReadOnlyList<AiVersionFinding>> RunAsync(AiVersionRunPreview preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        List<AiVersionFinding> findings = [.. preview.SettledWithoutModel];
        foreach (AiVersionPlannedRequest planned in preview.Plan.Included)
        {
            AiVersionLookupRequest request = planned.Request;
            AiVersionPageEvidence page = preview.Pages[request.StableProductKey];
            string? installedVersion = preview.InstalledVersions[request.StableProductKey];
            AiVersionFinding NotAnswered(AiVersionReason reason) => AiVersionFinding.UnknownFor(request.StableProductKey, reason, installedVersion, utcNow()) with
            {
                SourceOrigin = page.Source.Origin, RequestedUrl = page.Source.Url, FinalUrl = page.FinalUrl, FetchedAtUtc = page.FetchedAtUtc,
                HttpStatus = page.HttpStatus, PageSha256 = page.Sha256Hex, ModelId = request.Model.ModelId
            };

            if (cancellationToken.IsCancellationRequested)
            {
                findings.Add(NotAnswered(AiVersionReason.ModelNotAsked));
                continue;
            }
            AiVersionModelReply reply;
            try
            {
                reply = await model.AskAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                findings.Add(NotAnswered(AiVersionReason.ModelNotAsked));
                continue;
            }
            findings.Add(reply.Outcome switch
            {
                AiVersionModelOutcome.Answered => AiVersionFindingRules.Decide(request, installedVersion, page, AiVersionAnswerReader.Read(reply.AnswerText), utcNow()),
                AiVersionModelOutcome.NoUsableAnswer => NotAnswered(AiVersionReason.AnswerMalformed),
                AiVersionModelOutcome.NotSent => NotAnswered(AiVersionReason.ModelNotAsked),
                _ => NotAnswered(AiVersionReason.ModelCallFailed),
            });
        }
        return findings;
    }
}

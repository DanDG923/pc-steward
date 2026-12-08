using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.AdvisoryAi.Windows;

/// <summary>
/// FR-AIV-06/08 (ADR-038 rules 13 and 18; ADR-028 addendum A3): sends one approved lookup request to Anthropic's one route, exactly its
/// approved bytes, once. Plain <see cref="HttpClient"/> is used rather than an SDK so that the bytes the owner approved are the bytes
/// sent (ADR-038 asks the owner to accept this in place of ADR-028's "official SDK" route for this provider).
/// <list type="bullet">
/// <item>Nothing is sent while paid requests are disabled, which they are in every build until ADR-038 is accepted and a model reviewed.</item>
/// <item>Only a reviewed Anthropic model's request is sent; the key is read only then and only from the exact Anthropic credential.</item>
/// <item>Headers are the closed profile: <c>Authorization: Bearer</c>, <c>anthropic-version</c>, content type, accept and a fixed user agent.</item>
/// <item>No redirect is followed, no retry is made, the system proxy and TLS validation apply, 10 seconds to connect, 45 overall.</item>
/// <item>The response is read up to the admitted size and then strictly by <see cref="AnthropicMessagesReader"/>.</item>
/// </list>
/// Not yet here (next step, with the run screen): the ADR-029 ledger reservation and settlement around each request.
/// </summary>
public sealed class AnthropicVersionLookupClient : IAiVersionModelClient
{
    private readonly IAdvisoryAiCredentialStore credentials;
    private readonly AdvisoryAiPaidRequestMode mode;
    private readonly IReadOnlyList<AdvisoryAiModelProfile> reviewed;
    private readonly Func<HttpMessageHandler> createHandler;
    private readonly TimeSpan deadline;

    public AnthropicVersionLookupClient(IAdvisoryAiCredentialStore credentials, AdvisoryAiPaidRequestMode mode, IReadOnlyList<AdvisoryAiModelProfile> reviewed)
        : this(credentials, mode, reviewed, CreateNetworkHandler, AdvisoryAiResourcePolicy.OverallDeadline)
    {
    }

    internal AnthropicVersionLookupClient(IAdvisoryAiCredentialStore credentials, AdvisoryAiPaidRequestMode mode, IReadOnlyList<AdvisoryAiModelProfile> reviewed,
        Func<HttpMessageHandler> createHandler, TimeSpan deadline)
    {
        this.credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        if (credentials.Provider != AdvisoryAiProviderId.Anthropic) throw new ArgumentException("The store must hold the Anthropic key.", nameof(credentials));
        this.mode = mode;
        this.reviewed = reviewed ?? throw new ArgumentNullException(nameof(reviewed));
        this.createHandler = createHandler ?? throw new ArgumentNullException(nameof(createHandler));
        this.deadline = deadline;
    }

    public async Task<AiVersionModelReply> AskAsync(AiVersionLookupRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AdvisoryAiModelProfile model = request.Model;
        if (mode == AdvisoryAiPaidRequestMode.Disabled || model.Provider != AdvisoryAiProviderId.Anthropic || !reviewed.Contains(model) ||
            cancellationToken.IsCancellationRequested) return AiVersionModelReply.Of(AiVersionModelOutcome.NotSent);

        using AdvisoryAiApiKey? key = await credentials.ReadForDispatchAsync(cancellationToken).ConfigureAwait(false);
        if (key is null) return AiVersionModelReply.Of(AiVersionModelOutcome.NotSent);

        long admitted = Math.Min(AdvisoryAiResourcePolicy.MaximumResponseBytes, model.ResponseBytes(request.Limits.MaximumInputTokens, request.Limits.MaximumOutputTokens));
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        using HttpClient http = new(createHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = admitted + 1 };
        AdvisoryAiProvider provider = AdvisoryAiProviders.Anthropic;
        byte[] body = request.Body.ToArray();
        using HttpRequestMessage message = new(HttpMethod.Post, provider.Endpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new string(key.Reveal()));
        foreach (KeyValuePair<string, string> header in provider.FixedHeaders) message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(AdvisoryAiHeaderProfile.Accept));
        message.Headers.UserAgent.ParseAdd(AdvisoryAiHeaderProfile.UserAgent);
        message.Content = new ByteArrayContent(body);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue(AdvisoryAiHeaderProfile.ContentType);

        try
        {
            using HttpResponseMessage response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode != 200) return AiVersionModelReply.Of(AiVersionModelOutcome.Failed);
            if (response.Content.Headers.ContentLength > admitted) return AiVersionModelReply.Of(AiVersionModelOutcome.NoUsableAnswer);
            ImmutableArray<byte>? received = await ReadBoundedAsync(response.Content, admitted, timeout.Token).ConfigureAwait(false);
            if (received is null) return AiVersionModelReply.Of(AiVersionModelOutcome.NoUsableAnswer);
            AdvisoryAiResponse read = AnthropicMessagesReader.Read(received.Value.AsSpan(), model.ModelId, admitted, request.InputTokenUpperBound, request.Limits.MaximumOutputTokens);
            long? outputTokens = read.UsageReliable ? read.Usage?.OutputTokens : null;
            return read.Status == AdvisoryAiAnswerStatus.Completed && read.Text is not null
                ? new(AiVersionModelOutcome.Answered, read.Text) { OutputTokens = outputTokens }
                : AiVersionModelReply.Of(AiVersionModelOutcome.NoUsableAnswer) with { OutputTokens = outputTokens };
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return AiVersionModelReply.Of(AiVersionModelOutcome.Failed);
        }
    }

    private static async Task<ImmutableArray<byte>?> ReadBoundedAsync(HttpContent content, long admitted, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using MemoryStream body = new();
            byte[] buffer = new byte[16 * 1024];
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) return ImmutableArray.Create(body.GetBuffer(), 0, (int)body.Length);
                if (body.Length + read > admitted) return null;
                body.Write(buffer, 0, read);
            }
        }
    }

    internal static SocketsHttpHandler CreateNetworkHandler() => new()
    {
        AllowAutoRedirect = false,
        ConnectTimeout = AdvisoryAiResourcePolicy.ConnectDeadline,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        MaxConnectionsPerServer = 1,
        PooledConnectionLifetime = TimeSpan.Zero,
        ActivityHeadersPropagator = null,
    };
}

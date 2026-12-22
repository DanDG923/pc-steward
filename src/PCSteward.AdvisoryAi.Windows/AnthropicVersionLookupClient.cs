using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.AdvisoryAi.Windows;

/// <summary>
/// FR-AIV-06/08 (ADR-038 rules 13 and 18; ADR-028 addendum A3): sends one approved lookup request to Anthropic's one route, exactly its
/// approved bytes, once, with the key <see cref="AiVersionLedgeredModelClient"/> read after reserving and before claiming. Plain
/// <see cref="HttpClient"/> is used rather than an SDK so that the bytes the owner approved are the bytes sent (ADR-028 addendum A3, which the
/// owner accepted on 2026-12-10 in place of ADR-028's "official SDK" route for this provider).
/// <list type="bullet">
/// <item>Nothing is sent while paid requests are disabled, which they are in every build but the AI test builds.</item>
/// <item>Only a reviewed Anthropic model's request is sent.</item>
/// <item>Headers are the closed profile: <c>Authorization: Bearer</c>, <c>anthropic-version</c>, content type, accept and a fixed user agent.</item>
/// <item>No redirect is followed, no retry is made, the system proxy and TLS validation apply, 10 seconds to connect, 45 overall (5 minutes for a web-search request, FR-AIV-12).</item>
/// <item>The response is read up to the admitted size and returned as bytes; the ledgered client reads it strictly and settles.</item>
/// </list>
/// </summary>
public sealed class AnthropicVersionLookupClient : IAiVersionTransport
{
    private readonly AdvisoryAiPaidRequestMode mode;
    private readonly IReadOnlyList<AdvisoryAiModelProfile> reviewed;
    private readonly Func<HttpMessageHandler> createHandler;
    private readonly TimeSpan deadline;
    private readonly TimeSpan searchDeadline;

    public AnthropicVersionLookupClient(AdvisoryAiPaidRequestMode mode, IReadOnlyList<AdvisoryAiModelProfile> reviewed)
        : this(mode, reviewed, CreateNetworkHandler, AdvisoryAiResourcePolicy.OverallDeadline, AiVersionSearchTerms.Deadline)
    {
    }

    internal AnthropicVersionLookupClient(AdvisoryAiPaidRequestMode mode, IReadOnlyList<AdvisoryAiModelProfile> reviewed, Func<HttpMessageHandler> createHandler, TimeSpan deadline,
        TimeSpan? searchDeadline = null)
    {
        this.mode = mode;
        this.reviewed = reviewed ?? throw new ArgumentNullException(nameof(reviewed));
        this.createHandler = createHandler ?? throw new ArgumentNullException(nameof(createHandler));
        this.deadline = deadline;
        this.searchDeadline = searchDeadline ?? deadline;
    }

    public AdvisoryAiProviderId Provider => AdvisoryAiProviderId.Anthropic;

    public async Task<AdvisoryAiTransportResult> SendOnceAsync(AiVersionLookupRequest request, AdvisoryAiApiKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(key);
        AdvisoryAiModelProfile model = request.Model;
        if (mode == AdvisoryAiPaidRequestMode.Disabled || model.Provider != AdvisoryAiProviderId.Anthropic || !reviewed.Contains(model) ||
            cancellationToken.IsCancellationRequested) return AdvisoryAiTransportResult.Of(AdvisoryAiTransportOutcome.NotSent);

        long admitted = AiVersionLedgeredModelClient.AdmittedResponseBytes(request);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(request.IsSearch ? searchDeadline : deadline);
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
            int status = (int)response.StatusCode;
            if (status is >= 300 and <= 399) return new(AdvisoryAiTransportOutcome.Redirected, status, []);
            if (response.Content.Headers.ContentLength > admitted) return new(AdvisoryAiTransportOutcome.ResponseTooLarge, status, []);
            ImmutableArray<byte>? received = await ReadBoundedAsync(response.Content, admitted, timeout.Token).ConfigureAwait(false);
            return received is null
                ? new(AdvisoryAiTransportOutcome.ResponseTooLarge, status, [])
                : new(AdvisoryAiTransportOutcome.ResponseReceived, status, received.Value);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            if (cancellationToken.IsCancellationRequested) return AdvisoryAiTransportResult.Of(AdvisoryAiTransportOutcome.Cancelled);
            if (exception is OperationCanceledException) return AdvisoryAiTransportResult.Of(AdvisoryAiTransportOutcome.TimedOut);
            // A failure to connect means nothing was sent; anything later may have reached the provider.
            return AdvisoryAiTransportResult.Of(exception is HttpRequestException { InnerException: System.Net.Sockets.SocketException }
                ? AdvisoryAiTransportOutcome.ConnectFailed
                : AdvisoryAiTransportOutcome.Failed);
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

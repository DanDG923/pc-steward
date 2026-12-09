using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.AdvisoryAi.Windows;

/// <summary>
/// FR-AIV-02/03 (ADR-038 rules 4–8): fetches one vendor page for a version check. Every rule is applied here, at the network:
/// <list type="bullet">
/// <item>Only an admitted <see cref="AiVersionSource"/> is fetched, with GET and a fixed, non-identifying set of headers.</item>
/// <item>No redirect is followed automatically; each one is checked by <see cref="AiVersionSourcePolicy.IsAllowedRedirect"/>, at most 3.</item>
/// <item>The connection is made by this class to an address it resolved and checked with <see cref="AiVersionSourcePolicy.IsPublicAddress"/>,
/// so a name that resolves to the local network is refused. No proxy is used, because a proxy would make that check meaningless.</item>
/// <item>No cookies, credentials, client certificate or referrer; 15 seconds for the whole fetch; at most 2 MiB after decompression.</item>
/// <item>Only text, HTML, XHTML, XML, RSS, Atom and JSON responses are read.</item>
/// </list>
/// The result records the URL asked for, the final URL, the UTC fetch time, the HTTP status and the SHA-256 of the body. No text it
/// returns carries exception text or headers.
/// </summary>
public sealed class VersionPageFetcher : IAiVersionPageFetcher
{
    public const int MaximumBodyBytes = 2 * 1024 * 1024;
    public const string UserAgent = "PCSteward-VersionCheck/1";

    private static readonly TimeSpan OverallDeadline = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConnectDeadline = TimeSpan.FromSeconds(10);

    private readonly Func<HttpMessageHandler> createHandler;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly TimeSpan deadline;

    /// <summary>The production fetcher: system TLS validation, no proxy, connections only to public addresses.</summary>
    public VersionPageFetcher()
        : this(CreateNetworkHandler, () => DateTimeOffset.UtcNow, OverallDeadline)
    {
    }

    /// <summary>For tests: <paramref name="createHandler"/> stands in for the network.</summary>
    internal VersionPageFetcher(Func<HttpMessageHandler> createHandler, Func<DateTimeOffset> utcNow, TimeSpan deadline)
    {
        this.createHandler = createHandler ?? throw new ArgumentNullException(nameof(createHandler));
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        this.deadline = deadline;
    }

    public async Task<AiVersionPageFetch> FetchAsync(AiVersionSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (AiVersionSourcePolicy.Check(source.Url.AbsoluteUri, out Uri? current) != AiVersionUrlProblem.None || current is null)
            return AiVersionPageFetch.Of(AiVersionFetchOutcome.Refused);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        using HttpClient http = new(createHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaximumBodyBytes };
        try
        {
            for (int redirects = 0; ; redirects++)
            {
                using HttpRequestMessage request = new(HttpMethod.Get, current);
                request.Headers.UserAgent.ParseAdd(UserAgent);
                request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml, application/xml;q=0.9, text/plain;q=0.8, application/json;q=0.8, */*;q=0.1");
                request.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br");
                request.Headers.AcceptLanguage.ParseAdd("en");
                using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status is >= 300 and < 400)
                {
                    if (redirects >= AiVersionSourcePolicy.MaximumRedirects || response.Headers.Location is not Uri location) return AiVersionPageFetch.Of(AiVersionFetchOutcome.Refused);
                    Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (!AiVersionSourcePolicy.IsAllowedRedirect(current, next) || AiVersionSourcePolicy.Check(next.AbsoluteUri, out Uri? checkedNext) != AiVersionUrlProblem.None)
                        return AiVersionPageFetch.Of(AiVersionFetchOutcome.Refused);
                    current = checkedNext!;
                    continue;
                }
                if (status is < 200 or >= 300) return AiVersionPageFetch.Of(AiVersionFetchOutcome.Failed);
                if (KindOf(response.Content.Headers.ContentType?.MediaType) is not AiVersionPageKind kind) return AiVersionPageFetch.Of(AiVersionFetchOutcome.NotText);
                if (response.Content.Headers.ContentLength > MaximumBodyBytes) return AiVersionPageFetch.Of(AiVersionFetchOutcome.TooLarge);

                ImmutableArray<byte>? body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
                if (body is null) return AiVersionPageFetch.Of(AiVersionFetchOutcome.TooLarge);
                byte[] bytes = body.Value.ToArray();
                string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                string text = Decode(bytes, response.Content.Headers.ContentType?.CharSet);
                AiVersionPageEvidence evidence = new(source, current, utcNow().ToUniversalTime(), status, sha);
                return new(AiVersionFetchOutcome.Fetched, evidence, kind, text);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return AiVersionPageFetch.Of(exception is PublicAddressRefused || exception.InnerException is PublicAddressRefused ? AiVersionFetchOutcome.Refused : AiVersionFetchOutcome.Failed);
        }
    }

    /// <summary>ADR-038 rule 7: the content types read, and how.</summary>
    internal static AiVersionPageKind? KindOf(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "text/html" or "application/xhtml+xml" => AiVersionPageKind.Html,
        "application/xml" or "text/xml" or "application/rss+xml" or "application/atom+xml" => AiVersionPageKind.Xml,
        "text/plain" or "text/markdown" => AiVersionPageKind.PlainText,
        "application/json" or "application/feed+json" => AiVersionPageKind.Json,
        _ => null,
    };

    private static string Decode(byte[] bytes, string? charset)
    {
        Encoding encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"', '\'', ' '));
            }
            catch (ArgumentException)
            {
                encoding = Encoding.UTF8;
            }
        }
        return encoding.GetString(bytes);
    }

    private static async Task<ImmutableArray<byte>?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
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
                if (body.Length + read > MaximumBodyBytes) return null;
                body.Write(buffer, 0, read);
            }
        }
    }

    /// <summary>ADR-038 rules 5 and 7: the network handler. It connects only to public addresses it resolved itself.</summary>
    internal static SocketsHttpHandler CreateNetworkHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        ConnectTimeout = ConnectDeadline,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.Zero,
        ActivityHeadersPropagator = null,
        ConnectCallback = ConnectToPublicAddressAsync,
    };

    internal static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        // Every address must be public: a name that also resolves to the local network is refused outright.
        if (addresses.Length == 0 || !addresses.All(AiVersionSourcePolicy.IsPublicAddress)) throw new PublicAddressRefused();
        Socket socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            if (socket.RemoteEndPoint is not IPEndPoint remote || !AiVersionSourcePolicy.IsPublicAddress(remote.Address)) throw new PublicAddressRefused();
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>A name resolved to an address that is not public. Carries no message.</summary>
    internal sealed class PublicAddressRefused : HttpRequestException
    {
    }
}

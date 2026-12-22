using System.Net;

namespace PCSteward.Domain;

/// <summary>
/// FR-AIV-02 (ADR-038 rule 3): where the one page checked for an app comes from, in the order they are tried. A model never supplies
/// a URL. Values are stored, so they are only appended.
/// </summary>
public enum AiVersionSourceOrigin
{
    /// <summary>A URL the owner saved for this app.</summary>
    OwnerSaved = 1,

    /// <summary>The app's own <c>URLUpdateInfo</c> uninstall value, written by its installer.</summary>
    AppUpdateInfoUrl = 2,

    /// <summary>The app's own <c>URLInfoAbout</c> uninstall value, written by its installer.</summary>
    AppInfoAboutUrl = 3,

    /// <summary>
    /// FR-AIV-12 (ADR-038 revision 5): a page Claude's own web search returned. It is evidence only: PC Steward never opens it, and it
    /// is never a candidate for <see cref="AiVersionSourcePolicy.Choose"/>.
    /// </summary>
    WebSearch = 4,
}

/// <summary>One candidate source URL for an app and where it came from. The URL is unchecked until <see cref="AiVersionSourcePolicy"/> admits it.</summary>
public sealed record AiVersionSourceCandidate(string? Url, AiVersionSourceOrigin Origin);

/// <summary>One admitted source: a URL that passed <see cref="AiVersionSourcePolicy.Check"/>, with the fragment dropped.</summary>
public sealed record AiVersionSource(Uri Url, AiVersionSourceOrigin Origin)
{
    /// <summary>True when the installer's URL had a query, which was dropped (outside review item 12). The preview says so.</summary>
    public bool QueryRemoved { get; init; }
}

/// <summary>Why a URL may not be fetched (ADR-038 rule 4). The first failing rule is reported.</summary>
public enum AiVersionUrlProblem
{
    None,
    Missing,
    TooLong,
    NotAbsolute,
    NotHttps,
    HasUserInfo,
    NotDefaultPort,
    IpLiteral,
    NotPublicName,
}

/// <summary>
/// FR-AIV-02 (ADR-038 rules 3–6): which URLs PC Steward may fetch for a version check, which redirects it may follow and which
/// addresses it may connect to. Pure and deterministic; the fetcher applies <see cref="IsPublicAddress"/> at connect time.
/// </summary>
public static class AiVersionSourcePolicy
{
    public const int MaximumUrlLength = 2048;
    public const int MaximumRedirects = 3;

    private static readonly string[] LocalSuffixes = [".localhost", ".local", ".internal", ".lan", ".home.arpa", ".arpa", ".intranet", ".corp", ".home"];

    /// <summary>ADR-038 rule 4: checks one URL. On success <paramref name="url"/> is the URL without its fragment.</summary>
    public static AiVersionUrlProblem Check(string? text, out Uri? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(text)) return AiVersionUrlProblem.Missing;
        string trimmed = text.Trim();
        if (trimmed.Length > MaximumUrlLength) return AiVersionUrlProblem.TooLong;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed) || parsed.IsFile || parsed.IsUnc) return AiVersionUrlProblem.NotAbsolute;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)) return AiVersionUrlProblem.NotHttps;
        if (parsed.UserInfo.Length != 0) return AiVersionUrlProblem.HasUserInfo;
        if (parsed.Port != 443) return AiVersionUrlProblem.NotDefaultPort;
        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || IPAddress.TryParse(parsed.IdnHost, out _)) return AiVersionUrlProblem.IpLiteral;
        if (parsed.HostNameType != UriHostNameType.Dns || !IsPublicName(parsed.IdnHost)) return AiVersionUrlProblem.NotPublicName;
        UriBuilder builder = new(parsed) { Fragment = string.Empty };
        url = builder.Uri;
        return AiVersionUrlProblem.None;
    }

    /// <summary>
    /// ADR-038 rule 3: the first candidate that passes <see cref="Check"/>, tried in origin order (owner-saved, update URL, info URL).
    /// </summary>
    public static AiVersionSource? Choose(IEnumerable<AiVersionSourceCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        foreach (AiVersionSourceCandidate candidate in candidates.OrderBy(candidate => (int)candidate.Origin))
        {
            if (Check(candidate.Url, out Uri? url) != AiVersionUrlProblem.None || url is null) continue;
            // Outside review item 12: an installer's URL can carry install, licence or tracking values in its query, which the
            // vendor would receive. It is dropped from the app's own URLs; an owner-saved URL is used as the owner typed it.
            if (candidate.Origin == AiVersionSourceOrigin.OwnerSaved || url.Query.Length == 0) return new(url, candidate.Origin);
            return new(new UriBuilder(url) { Query = string.Empty }.Uri, candidate.Origin) { QueryRemoved = true };
        }
        return null;
    }

    /// <summary>
    /// ADR-038 rule 6: a redirect is followed only to a URL that passes <see cref="Check"/> on the same host, the same host with or
    /// without <c>www.</c>, or a subdomain of the original host. Moving up to a parent domain is refused, because a parent can be a
    /// public suffix shared by unrelated owners.
    /// </summary>
    public static bool IsAllowedRedirect(Uri from, Uri to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (!to.IsAbsoluteUri || Check(to.AbsoluteUri, out Uri? checkedTo) != AiVersionUrlProblem.None || checkedTo is null) return false;
        string origin = Bare(from.IdnHost);
        string target = checkedTo.IdnHost.ToLowerInvariant();
        string bareTarget = Bare(target);
        return string.Equals(bareTarget, origin, StringComparison.Ordinal) || target.EndsWith("." + origin, StringComparison.Ordinal);
    }

    /// <summary>
    /// ADR-038 rule 5: true only for a public unicast address. Loopback, unspecified, private (10/8, 172.16/12, 192.168/16),
    /// carrier-grade NAT (100.64/10), link-local, multicast, benchmarking, documentation and reserved ranges, IPv6 unique-local,
    /// site-local, link-local, multicast, documentation, NAT64 and IPv4-mapped forms of any of these are refused.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6) return IsPublicAddress(address.MapToIPv4());
        // The family is read from the address length so the domain names no socket type (SelfUpdateBoundaryTests network rule).
        byte[] b = address.GetAddressBytes();
        if (b.Length == 4)
        {
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                (b[0] == 169 && b[1] == 254) ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 0 && b[2] == 0) ||
                (b[0] == 192 && b[1] == 0 && b[2] == 2) ||
                (b[0] == 192 && b[1] == 88 && b[2] == 99) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
                (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
                (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }
        if (b.Length == 16)
        {
            if (IPAddress.IPv6Loopback.Equals(address) || IPAddress.IPv6Any.Equals(address)) return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal || address.IsIPv6Teredo) return false;
            // Only global unicast (2000::/3) is public.
            if ((b[0] & 0xE0) != 0x20) return false;
            // 2001:db8::/32 documentation; 2002::/16 6to4 can embed a private IPv4 address.
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false;
            if (b[0] == 0x20 && b[1] == 0x02) return false;
            return true;
        }
        return false;
    }

    private static bool IsPublicName(string host)
    {
        string name = host.TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0 || !name.Contains('.', StringComparison.Ordinal)) return false;
        if (name == "localhost") return false;
        foreach (string suffix in LocalSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal)) return false;
        }
        return name.Split('.').All(label => label.Length is >= 1 and <= 63);
    }

    private static string Bare(string host)
    {
        string lower = host.TrimEnd('.').ToLowerInvariant();
        return lower.StartsWith("www.", StringComparison.Ordinal) ? lower[4..] : lower;
    }
}

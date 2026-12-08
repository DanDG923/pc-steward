using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace PCSteward.Domain;

/// <summary>What kind of release feed a fetched page turned out to be.</summary>
public enum AiVersionFeedKind
{
    /// <summary>Not a feed this reader knows: the page goes on to the model, as any page does.</summary>
    NotAFeed = 0,

    /// <summary>An appcast (RSS with <c>sparkle:</c> version attributes), the update feed WinSparkle and Sparkle apps declare.</summary>
    Appcast = 1,

    /// <summary>A GitHub repository's releases, as its Atom feed or the releases API's JSON.</summary>
    GitHubReleases = 2,

    /// <summary>Any other RSS or Atom feed.</summary>
    NewsFeed = 3,

    /// <summary>A JSON file whose top level names the latest version.</summary>
    VersionFile = 4,
}

/// <summary>A feed read by code. <see cref="Version"/> is null when the feed lists no stable version of this app.</summary>
public sealed record AiVersionFeedRead(AiVersionFeedKind Kind, string? Version, string? Quote)
{
    public static AiVersionFeedRead NotAFeed { get; } = new(AiVersionFeedKind.NotAFeed, null, null);
}

/// <summary>
/// Outside review item 11 (ADR-038 rule 21): when the fetched page is a release feed, code reads the latest stable version and no
/// model is asked. Appcasts and GitHub releases describe one product, so their highest stable version is taken. A general news
/// feed can list other products, so only item titles that name this app just before the version count (the same rule as a model's
/// quote). A JSON file counts only when its top level has a <c>version</c>-style string. Drafts, pre-releases and items whose title
/// says beta, preview, release candidate and the like are skipped. XML is read with no DTD and no external resources.
/// </summary>
public static partial class AiVersionFeedReader
{
    private const int MaximumItems = 500;
    private const int MaximumQuoteScalars = 300;
    private const string SparkleNamespace = "http://www.andymatuschak.org/xml-namespaces/sparkle";
    private const string AtomNamespace = "http://www.w3.org/2005/Atom";
    private static readonly string[] VersionKeys = ["version", "latest_version", "latestVersion", "current_version", "currentVersion"];

    public static AiVersionFeedRead Read(string? content, AiVersionPageKind kind, Uri finalUrl, string? appName, string? publisher)
    {
        ArgumentNullException.ThrowIfNull(finalUrl);
        if (string.IsNullOrWhiteSpace(content)) return AiVersionFeedRead.NotAFeed;
        string trimmed = content.TrimStart('﻿', ' ', '\t', '\r', '\n');
        try
        {
            if (kind == AiVersionPageKind.Json || (kind == AiVersionPageKind.PlainText && trimmed.Length != 0 && trimmed[0] is '{' or '['))
                return ReadJson(trimmed, finalUrl);
            if (kind is AiVersionPageKind.Xml or AiVersionPageKind.Html && trimmed.StartsWith('<'))
                return ReadXml(trimmed, finalUrl, AiVersionAppName.DistinctiveWords(appName, publisher));
        }
        catch (Exception exception) when (exception is JsonException or XmlException or InvalidOperationException or RegexMatchTimeoutException)
        {
            return AiVersionFeedRead.NotAFeed;
        }
        return AiVersionFeedRead.NotAFeed;
    }

    private static AiVersionFeedRead ReadJson(string content, Uri finalUrl)
    {
        using JsonDocument document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
        JsonElement root = document.RootElement;
        bool gitHub = finalUrl.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) &&
            finalUrl.AbsolutePath.StartsWith("/repos/", StringComparison.Ordinal) && finalUrl.AbsolutePath.Contains("/releases", StringComparison.Ordinal);
        if (gitHub)
        {
            IEnumerable<JsonElement> releases = root.ValueKind switch
            {
                JsonValueKind.Array => root.EnumerateArray().Take(MaximumItems),
                JsonValueKind.Object => [root],
                _ => [],
            };
            List<(string Version, string Quote)> found = [];
            foreach (JsonElement release in releases)
            {
                if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("tag_name", out JsonElement tag) || tag.ValueKind != JsonValueKind.String) continue;
                if (IsTrue(release, "draft") || IsTrue(release, "prerelease")) continue;
                string tagName = tag.GetString()!;
                if (SingleStableVersion(tagName) is string version) found.Add((version, "tag_name: " + tagName));
            }
            return Highest(AiVersionFeedKind.GitHubReleases, found);
        }

        if (root.ValueKind != JsonValueKind.Object) return AiVersionFeedRead.NotAFeed;
        foreach (string key in VersionKeys)
        {
            if (!root.TryGetProperty(key, out JsonElement value) || value.ValueKind != JsonValueKind.String) continue;
            string text = value.GetString()!;
            string? version = SingleStableVersion(text);
            return new(AiVersionFeedKind.VersionFile, version, version is null ? null : Bound(key + ": " + text));
        }
        return AiVersionFeedRead.NotAFeed;
    }

    private static AiVersionFeedRead ReadXml(string content, Uri finalUrl, IReadOnlyList<string> nameWords)
    {
        XmlReaderSettings settings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = AiVersionPageText.MaximumPageChars,
            MaxCharactersFromEntities = 1024,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        using StringReader text = new(content);
        using XmlReader reader = XmlReader.Create(text, settings);
        if (reader.MoveToContent() != XmlNodeType.Element) return AiVersionFeedRead.NotAFeed;
        bool rss = reader.LocalName == "rss";
        bool atom = reader.LocalName == "feed" && reader.NamespaceURI == AtomNamespace;
        if (!rss && !atom) return AiVersionFeedRead.NotAFeed;

        bool gitHub = atom && finalUrl.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            finalUrl.AbsolutePath.EndsWith("/releases.atom", StringComparison.OrdinalIgnoreCase);
        string itemName = rss ? "item" : "entry";
        List<(string Version, string Quote)> appcast = [];
        List<(string Version, string Quote)> titled = [];
        int items = 0;
        bool sawSparkle = false;
        while (reader.Read() && items < MaximumItems)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != itemName) continue;
            items++;
            using XmlReader item = reader.ReadSubtree();
            string? title = null;
            string? sparkle = null;
            bool sparklePrerelease = false;
            item.Read();
            while (!item.EOF)
            {
                if (item.NodeType != XmlNodeType.Element)
                {
                    item.Read();
                    continue;
                }
                if (item.LocalName == "title" && item.NamespaceURI != SparkleNamespace && title is null)
                {
                    title = item.ReadElementContentAsString();
                    continue;
                }
                if (item.NamespaceURI == SparkleNamespace)
                {
                    sawSparkle = true;
                    if (item.LocalName is "shortVersionString" or "version" && sparkle is null)
                    {
                        sparkle = item.ReadElementContentAsString();
                        continue;
                    }
                    if (item.LocalName == "channel") sparklePrerelease = true;
                }
                else if (item.LocalName == "enclosure" && item.HasAttributes)
                {
                    string? shortVersion = item.GetAttribute("shortVersionString", SparkleNamespace);
                    string? buildVersion = item.GetAttribute("version", SparkleNamespace);
                    if (shortVersion is not null || buildVersion is not null) sawSparkle = true;
                    sparkle ??= shortVersion ?? buildVersion;
                }
                item.Read();
            }
            if (sparkle is not null && !sparklePrerelease && !MarksPrerelease(title) && SingleStableVersion(sparkle) is string sparkleVersion)
                appcast.Add((sparkleVersion, Bound((title is null ? string.Empty : title.Trim() + " · ") + "version " + sparkle.Trim())));
            if (title is null || MarksPrerelease(title)) continue;
            string cleanTitle = AiVersionPageText.NormalizeForComparison(title);
            if (SingleStableVersion(cleanTitle) is not string titleVersion) continue;
            if (gitHub || AiVersionAppName.VersionFollowsName(cleanTitle, titleVersion, nameWords)) titled.Add((titleVersion, Bound(cleanTitle)));
        }

        if (sawSparkle) return Highest(AiVersionFeedKind.Appcast, appcast);
        return Highest(gitHub ? AiVersionFeedKind.GitHubReleases : AiVersionFeedKind.NewsFeed, titled);
    }

    private static AiVersionFeedRead Highest(AiVersionFeedKind kind, List<(string Version, string Quote)> found)
    {
        (string Version, string Quote)? best = null;
        foreach ((string Version, string Quote) candidate in found)
        {
            if (best is null || VersionComparison.Compare(new(best.Value.Version, candidate.Version)).Outcome == VersionComparisonOutcome.Newer) best = candidate;
        }
        return best is { } chosen ? new(kind, chosen.Version, chosen.Quote) : new(kind, null, null);
    }

    /// <summary>The one version-like number in <paramref name="text"/>, when there is exactly one and nothing marks it a pre-release.</summary>
    private static string? SingleStableVersion(string text)
    {
        if (MarksPrerelease(text)) return null;
        MatchCollection numbers = AiVersionPageText.VersionLikeNumbers(text);
        if (numbers.Count != 1) return null;
        Match number = numbers[0];
        int end = number.Index + number.Length;
        if (end < text.Length && text[end] is '-' or '+') return null;
        string version = number.Value;
        return version.StartsWith('v') ? version[1..] : version;
    }

    private static bool MarksPrerelease(string? text) => text is not null && Prerelease().IsMatch(text);

    private static bool IsTrue(JsonElement element, string name) => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static string Bound(string text) => text.Length <= MaximumQuoteScalars ? text : text[..MaximumQuoteScalars];

    [GeneratedRegex(@"\b(alpha|beta|preview|pre-?release|rc\d*|release\s+candidate|nightly|canary|insider|dev|snapshot|unstable|test)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Prerelease();
}

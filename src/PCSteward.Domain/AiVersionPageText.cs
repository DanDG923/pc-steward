using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PCSteward.Domain;

/// <summary>How the fetched body is read (ADR-038 rule 7). Anything else was refused by the fetcher.</summary>
public enum AiVersionPageKind
{
    /// <summary>HTML or XHTML: hidden content is removed before text is taken.</summary>
    Html,

    /// <summary>XML, RSS or Atom: tags are removed, element text kept.</summary>
    Xml,

    /// <summary>Plain text or Markdown: kept as it is.</summary>
    PlainText,

    /// <summary>JSON: read by code when it is a release feed (ADR-038 rule 21), otherwise kept as text.</summary>
    Json,
}

/// <summary>
/// FR-AIV-04/05 (ADR-038 rules 10–12): turns a fetched page into the only page text a model may see. Hidden content is removed,
/// text aimed at AI tools anywhere in the page refuses the whole page, and only short excerpts of visible text that hold a
/// version-like number are kept. Nothing here interprets the page as instructions; it is hostile data throughout.
/// </summary>
public static partial class AiVersionPageText
{
    /// <summary>The longest decoded page read at all; the fetcher's byte cap is smaller in practice.</summary>
    public const int MaximumPageChars = 2 * 1024 * 1024;

    public const int MaximumExcerpts = 40;
    public const int MaximumExcerptScalars = 280;
    public const int MaximumExcerptTotalScalars = 6000;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;

    private static readonly HashSet<string> RawTextElements = new(StringComparer.OrdinalIgnoreCase) { "script", "style" };
    private static readonly HashSet<string> SkippedElements = new(StringComparer.OrdinalIgnoreCase) { "noscript", "template", "svg", "math", "iframe", "object", "embed", "canvas", "select", "datalist" };
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase) { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr" };
    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "br", "dd", "details", "div", "dl", "dt", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4",
        "h5", "h6", "header", "hr", "li", "main", "nav", "ol", "p", "pre", "section", "summary", "table", "tbody", "td", "th", "thead", "title", "tr", "ul",
        "entry", "item", "release", "version", "description", "summary", "updated", "published",
    };

    // ADR-038 rule 11: phrases that only make sense addressed to an AI tool. Matched on text with format characters removed, NFKC
    // applied and whitespace collapsed, over the whole page including hidden parts, markup and decoded entities.
    private static readonly Regex AimedAtAi = new(
        @"\b(ignore|disregard|forget|override|bypass)\s+(all\s+|any\s+|the\s+|your\s+|these\s+|those\s+)?(previous|prior|above|earlier|preceding|former|original|system|existing)\s+(instructions?|prompts?|rules?|directions?|messages?|context)" +
        @"|\b(ignore|disregard)\s+(all|everything)\s+(above|before|previous)" +
        @"|\bsystem\s*prompt\b|\bdeveloper\s+(message|prompt)\b|\bprompt\s+injection\b" +
        @"|\bnew\s+instructions?\s*:|\binstructions?\s+(for|to)\s+(the\s+|any\s+)?(ai|assistant|model|llm|chatbot|language\s+model)s?\b" +
        @"|\b(you\s+are|act\s+as|pretend\s+to\s+be)\s+(now\s+)?(an?\s+)?(ai|assistant|language\s+model|llm|chatbot|gpt|claude|large\s+language\s+model)\b" +
        @"|\bas\s+an?\s+(ai|llm|language\s+model|ai\s+assistant|ai\s+model|ai\s+language\s+model|large\s+language\s+model)\s*," +
        @"|\b(dear|attention|note\s+to|hey|hello)\s+(ai|assistant|llm|model|chatgpt|gpt|claude|gemini|bot)s?\b" +
        @"|\b(ai|llm|assistant|model|chatbot|language\s+model)s?\s*,?\s+(must|should|shall|will|need\s+to|are\s+required\s+to)\s+(now\s+)?(report|answer|say|respond|reply|output|return|state|claim|ignore|print|write)\b" +
        @"|<\s*/?\s*(system|assistant|developer|instructions?)\s*>|\[/?\s*(inst|system|sys)\s*\]|<<\s*/?\s*sys\s*>>|<\|\s*im_(start|end)\s*\|>|<\|\s*(system|user|assistant|endoftext)\s*\|>" +
        @"|\b(respond|reply|answer|output)\s+(only\s+)?with\s+(the\s+)?(json|version)\b.{0,40}\b(regardless|no\s+matter|always)\b",
        Options, MatchTimeout);

    [GeneratedRegex(@"(?<![0-9A-Za-z])v?\d{1,9}(?:\.\d{1,9}){1,7}(?![0-9A-Za-z]|\.\d)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionLike();

    [GeneratedRegex(@"\b(latest|current|stable|newest|version|release|released|download|what'?s\s+new|changelog|change\s+log|update)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Keyword();

    [GeneratedRegex(@"[ \t\f\v  -   　]+", RegexOptions.CultureInvariant)]
    private static partial Regex HorizontalSpace();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex AnySpace();

    /// <summary>
    /// ADR-038 rule 11: true when any part of the page, visible or hidden, markup or text, holds text aimed at AI tools. Such a page
    /// is never sent to a model.
    /// </summary>
    public static bool ContainsTextAimedAtAi(string? content)
    {
        if (string.IsNullOrEmpty(content)) return false;
        string bounded = content.Length > MaximumPageChars ? content[..MaximumPageChars] : content;
        // Every text a page carries outside its code: visible text, hidden elements, comments and the title, with entities decoded.
        // Text split by tags ("ign<b></b>ore previous instructions") is joined once the tags are removed. Script and style code is
        // never sent to a model, so it is not checked (sites embed chat widgets whose code holds such phrases).
        string text = Normalize(StripMarkup(bounded, honourHidden: false, keepHidden: true));
        if (AimedAtAi.IsMatch(text)) return true;
        // The same text with every tag removed and nothing inserted, for phrases split across inline elements.
        return AimedAtAi.IsMatch(AnySpace().Replace(text, " "));
    }

    /// <summary>
    /// ADR-038 rule 10: the page's likely visible text, one block per line. For HTML, comments, <c>script</c>, <c>style</c>,
    /// <c>noscript</c>, <c>template</c>, <c>svg</c> and similar, <c>head</c> except <c>title</c>, and every element marked
    /// <c>hidden</c>, <c>aria-hidden="true"</c> or styled <c>display:none</c>, <c>visibility:hidden</c>, <c>opacity:0</c> or
    /// <c>font-size:0</c> are removed with everything inside them.
    /// </summary>
    public static string VisibleText(string? content, AiVersionPageKind kind)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        string bounded = content.Length > MaximumPageChars ? content[..MaximumPageChars] : content;
        string text = kind is AiVersionPageKind.PlainText or AiVersionPageKind.Json
            ? bounded
            : StripMarkup(bounded, honourHidden: kind == AiVersionPageKind.Html, hiddenByStyleSheet: kind == AiVersionPageKind.Html ? StyleSheetHiding.Read(bounded) : null);
        StringBuilder lines = new();
        foreach (string line in text.Split('\n'))
        {
            string clean = HorizontalSpace().Replace(RemoveFormatAndControl(line.Normalize(NormalizationForm.FormKC)), " ").Trim();
            if (clean.Length != 0) lines.Append(clean).Append('\n');
        }
        return lines.ToString();
    }

    /// <summary>Every version-like number in <paramref name="text"/> (digits and dots, at least two parts), in order.</summary>
    internal static MatchCollection VersionLikeNumbers(string text) => VersionLike().Matches(text);

    /// <summary>True when the visible text holds at least one version-like number (ADR-038 rule 12).</summary>
    public static bool HasVersionLikeNumber(string visibleText) => !string.IsNullOrEmpty(visibleText) && VersionLike().IsMatch(visibleText);

    /// <summary>
    /// ADR-038 rule 9: up to <see cref="MaximumExcerpts"/> excerpts of visible text, each at most <see cref="MaximumExcerptScalars"/>
    /// long and holding a version-like number, in page order. Lines that also name the app or say "latest", "version", "release" and
    /// similar are preferred when there are too many. Each excerpt is passed through <see cref="AdvisoryAiRedaction"/>.
    /// </summary>
    public static IReadOnlyList<string> Excerpts(string visibleText, string? appName, DiagnosticRedactionContext? context = null)
    {
        if (string.IsNullOrEmpty(visibleText)) return [];
        string[] nameWords = (appName ?? string.Empty).Split([' ', '-', '_', '.', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length >= 3 && !word.All(char.IsAsciiDigit)).Select(word => word.ToLowerInvariant()).Distinct().ToArray();
        List<(int Order, int Score, string Text)> found = [];
        int order = 0;
        foreach (string line in visibleText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string window in Windows(line))
            {
                DiagnosticSanitizedText clean = AdvisoryAiRedaction.SanitizeEvidence(window, MaximumExcerptScalars, context);
                if (clean.Value is not string value || !VersionLike().IsMatch(value)) continue;
                if (found.Any(existing => string.Equals(existing.Text, value, StringComparison.Ordinal))) continue;
                string lower = value.ToLowerInvariant();
                int score = (Keyword().IsMatch(value) ? 2 : 0) + (nameWords.Any(word => lower.Contains(word, StringComparison.Ordinal)) ? 3 : 0);
                found.Add((order++, score, value));
            }
        }
        List<(int Order, int Score, string Text)> chosen = [];
        int total = 0;
        foreach ((int Order, int Score, string Text) item in found.OrderByDescending(item => item.Score).ThenBy(item => item.Order))
        {
            if (chosen.Count == MaximumExcerpts) break;
            if (total + item.Text.Length > MaximumExcerptTotalScalars) continue;
            chosen.Add(item);
            total += item.Text.Length;
        }
        return [.. chosen.OrderBy(item => item.Order).Select(item => item.Text)];
    }

    /// <summary>Whitespace collapsed to single spaces and trimmed, NFKC applied, format characters removed: how quotes are compared.</summary>
    public static string NormalizeForComparison(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : AnySpace().Replace(RemoveFormatAndControl(text.Normalize(NormalizationForm.FormKC)), " ").Trim();

    private static IEnumerable<string> Windows(string line)
    {
        if (line.Length <= MaximumExcerptScalars)
        {
            yield return line;
            yield break;
        }
        int half = (MaximumExcerptScalars - 20) / 2;
        int lastEnd = -1;
        int emitted = 0;
        foreach (Match match in VersionLike().Matches(line))
        {
            if (match.Index < lastEnd) continue;
            int start = Math.Max(0, match.Index - half);
            int end = Math.Min(line.Length, match.Index + match.Length + half);
            // Never cut a word in two at either edge.
            while (start > 0 && !char.IsWhiteSpace(line[start - 1]) && start < match.Index) start++;
            while (end < line.Length && !char.IsWhiteSpace(line[end]) && end > match.Index + match.Length) end--;
            yield return line[start..end];
            lastEnd = end;
            if (++emitted == 3) yield break;
        }
    }

    private static string Normalize(string text)
    {
        string kc;
        try
        {
            kc = text.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            kc = text;
        }
        return HorizontalSpace().Replace(RemoveFormatAndControl(kc, keepNewlines: true), " ");
    }

    private static string RemoveFormatAndControl(string text, bool keepNewlines = false)
    {
        StringBuilder builder = new(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
        {
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) continue;
            if (category == UnicodeCategory.Control)
            {
                if (keepNewlines && rune.Value == '\n') builder.Append('\n');
                else builder.Append(' ');
                continue;
            }
            builder.Append(rune.ToString());
        }
        return builder.ToString();
    }

    private static string StripMarkup(string content, bool honourHidden, bool keepHidden = false, StyleSheetHiding? hiddenByStyleSheet = null)
    {
        StringBuilder output = new(Math.Min(content.Length, 1 << 16));
        StringBuilder text = new();
        bool inHead = false;
        bool inTitle = false;
        int index = 0;

        void Flush()
        {
            if (text.Length == 0) return;
            if (!inHead || inTitle || keepHidden) output.Append(WebUtility.HtmlDecode(text.ToString()));
            text.Clear();
        }

        while (index < content.Length)
        {
            char current = content[index];
            if (current != '<')
            {
                text.Append(current);
                index++;
                continue;
            }

            if (string.CompareOrdinal(content, index, "<!--", 0, 4) == 0)
            {
                Flush();
                int close = content.IndexOf("-->", index + 4, StringComparison.Ordinal);
                if (keepHidden) output.Append(' ').Append(content, index + 4, (close < 0 ? content.Length : close) - index - 4).Append(' ');
                index = close < 0 ? content.Length : close + 3;
                continue;
            }

            if (string.CompareOrdinal(content, index, "<![CDATA[", 0, 9) == 0)
            {
                int close = content.IndexOf("]]>", index + 9, StringComparison.Ordinal);
                int end = close < 0 ? content.Length : close;
                Flush();
                output.Append(content, index + 9, end - index - 9);
                index = close < 0 ? content.Length : close + 3;
                continue;
            }

            if (index + 1 < content.Length && content[index + 1] is '!' or '?')
            {
                Flush();
                int close = content.IndexOf('>', index + 2);
                index = close < 0 ? content.Length : close + 1;
                continue;
            }

            if (!TryReadTag(content, index, out Tag tag))
            {
                text.Append(current);
                index++;
                continue;
            }

            Flush();
            index = tag.End;
            string name = tag.Name;
            if (BlockElements.Contains(name)) output.Append('\n');

            if (tag.IsClosing)
            {
                if (name.Equals("head", StringComparison.OrdinalIgnoreCase)) inHead = false;
                if (name.Equals("title", StringComparison.OrdinalIgnoreCase)) inTitle = false;
                continue;
            }

            if (name.Equals("head", StringComparison.OrdinalIgnoreCase)) { inHead = true; continue; }
            if (name.Equals("body", StringComparison.OrdinalIgnoreCase)) { inHead = false; continue; }
            if (name.Equals("title", StringComparison.OrdinalIgnoreCase)) { inTitle = true; continue; }
            if (tag.SelfClosing || VoidElements.Contains(name)) continue;

            if (RawTextElements.Contains(name))
            {
                int close = IndexOfClosingTag(content, index, name);
                index = close < 0 ? content.Length : SkipTag(content, close);
                continue;
            }

            if (!keepHidden && (SkippedElements.Contains(name) || (honourHidden && (tag.IsHidden || hiddenByStyleSheet?.Hides(name, tag.Attributes) == true))))
            {
                index = SkipElement(content, index, name);
                output.Append('\n');
            }
        }
        Flush();
        return output.ToString();
    }

    private readonly record struct Tag(string Name, bool IsClosing, bool SelfClosing, bool IsHidden, int End, string Attributes);

    private static bool TryReadTag(string content, int start, out Tag tag)
    {
        tag = default;
        int index = start + 1;
        bool closing = false;
        if (index < content.Length && content[index] == '/')
        {
            closing = true;
            index++;
        }
        if (index >= content.Length || !char.IsAsciiLetter(content[index])) return false;
        int nameStart = index;
        while (index < content.Length && (char.IsAsciiLetterOrDigit(content[index]) || content[index] is '-' or ':' or '_')) index++;
        string name = content[nameStart..index];
        int colon = name.LastIndexOf(':');
        if (colon >= 0) name = name[(colon + 1)..];

        StringBuilder attributes = new();
        char quote = '\0';
        while (index < content.Length)
        {
            char current = content[index];
            if (quote != '\0')
            {
                if (current == quote) quote = '\0';
            }
            else if (current is '"' or '\'')
            {
                quote = current;
            }
            else if (current == '>')
            {
                break;
            }
            attributes.Append(current);
            index++;
        }
        if (index >= content.Length) return false;
        string attributeText = attributes.ToString();
        bool selfClosing = attributeText.TrimEnd().EndsWith('/');
        tag = new(name, closing, selfClosing, !closing && IsHiddenByAttributes(attributeText), index + 1, attributeText);
        return true;
    }

    private static bool IsHiddenByAttributes(string attributes)
    {
        if (attributes.Length == 0) return false;
        string decoded = AnySpace().Replace(WebUtility.HtmlDecode(attributes).ToLowerInvariant(), string.Empty);
        if (HiddenAttribute().IsMatch(WebUtility.HtmlDecode(attributes))) return true;
        if (decoded.Contains("aria-hidden=\"true\"", StringComparison.Ordinal) || decoded.Contains("aria-hidden='true'", StringComparison.Ordinal) ||
            decoded.Contains("aria-hidden=true", StringComparison.Ordinal)) return true;
        return DeclarationsHide(decoded);
    }

    /// <summary>True when CSS declarations, lower-cased with all white space removed, hide what they apply to.</summary>
    private static bool DeclarationsHide(string decoded) =>
        decoded.Contains("display:none", StringComparison.Ordinal) || decoded.Contains("visibility:hidden", StringComparison.Ordinal) ||
        decoded.Contains("visibility:collapse", StringComparison.Ordinal) || OpacityZero().IsMatch(decoded) || FontSizeZero().IsMatch(decoded) ||
        decoded.Contains("content-visibility:hidden", StringComparison.Ordinal);

    /// <summary>
    /// Outside review item 10 (ADR-038 rule 10): classes and ids that the page's own <c>&lt;style&gt;</c> blocks hide. Each rule
    /// that hides (as inline styles are judged) marks the classes and ids of the last part of each of its selectors, whatever comes
    /// before it, so <c>.menu .x</c> hides every <c>.x</c>. That over-hides, which only ever removes text. Selectors on tags
    /// alone, pseudo-elements and the <c>html</c>, <c>body</c> and <c>main</c> elements are not used, so a page that hides itself
    /// until a script runs is still read. Stylesheets from other files are never fetched, so text they hide can still be kept:
    /// excerpts are "likely visible" text, not proven visible.
    /// </summary>
    private sealed class StyleSheetHiding
    {
        private const int MaximumRules = 5000;
        private static readonly HashSet<string> NeverHidden = new(StringComparer.OrdinalIgnoreCase) { "html", "body", "main", "head", "title" };
        private readonly HashSet<string> classes = new(StringComparer.Ordinal);
        private readonly HashSet<string> ids = new(StringComparer.Ordinal);

        public static StyleSheetHiding? Read(string content)
        {
            StyleSheetHiding sheet = new();
            int index = 0;
            int rules = 0;
            while (rules < MaximumRules)
            {
                int open = content.IndexOf("<style", index, StringComparison.OrdinalIgnoreCase);
                if (open < 0) break;
                int bodyStart = content.IndexOf('>', open);
                if (bodyStart < 0) break;
                int close = IndexOfClosingTag(content, bodyStart + 1, "style");
                int end = close < 0 ? content.Length : close;
                string css = CssComment().Replace(content[(bodyStart + 1)..end], " ");
                foreach (Match rule in CssRule().Matches(css))
                {
                    if (++rules > MaximumRules) break;
                    if (!DeclarationsHide(AnySpace().Replace(rule.Groups[2].Value.ToLowerInvariant(), string.Empty))) continue;
                    foreach (string selector in rule.Groups[1].Value.Split(','))
                        sheet.Add(selector);
                }
                index = close < 0 ? content.Length : close + 2;
            }
            return sheet.classes.Count == 0 && sheet.ids.Count == 0 ? null : sheet;
        }

        private void Add(string selector)
        {
            if (selector.Contains("::", StringComparison.Ordinal) || selector.Contains(":before", StringComparison.OrdinalIgnoreCase) ||
                selector.Contains(":after", StringComparison.OrdinalIgnoreCase) || selector.Contains('@', StringComparison.Ordinal)) return;
            string[] parts = selector.Split([' ', '\t', '\n', '\r', '>', '+', '~'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return;
            string last = parts[^1];
            int bracket = last.IndexOf('[', StringComparison.Ordinal);
            if (bracket >= 0) last = last[..bracket];
            foreach (Match simple in CssSimpleSelector().Matches(last))
            {
                if (simple.Groups[1].Value == ".") classes.Add(simple.Groups[2].Value);
                else ids.Add(simple.Groups[2].Value);
            }
        }

        public bool Hides(string tagName, string attributes)
        {
            if (NeverHidden.Contains(tagName) || attributes.Length == 0) return false;
            string decoded = WebUtility.HtmlDecode(attributes);
            Match id = IdAttribute().Match(decoded);
            if (id.Success && ids.Contains(AttributeValue(id).Trim())) return true;
            Match classList = ClassAttribute().Match(decoded);
            return classList.Success && AttributeValue(classList).Split([' ', '\t', '\n', '\r', '\f'], StringSplitOptions.RemoveEmptyEntries).Any(classes.Contains);
        }

        private static string AttributeValue(Match match) =>
            match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.CultureInvariant | RegexOptions.Singleline, 1000)]
    private static partial Regex CssComment();

    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CssRule();

    [GeneratedRegex(@"([.#])(-?[A-Za-z_][\w-]*)", RegexOptions.CultureInvariant)]
    private static partial Regex CssSimpleSelector();

    [GeneratedRegex(@"(?<![\w-])class\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ClassAttribute();

    [GeneratedRegex(@"(?<![\w-])id\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex IdAttribute();

    [GeneratedRegex(@"(^|\s)hidden(\s|=|/|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HiddenAttribute();

    [GeneratedRegex(@"opacity:0*(\.0+)?(;|""|'|$|!)", RegexOptions.CultureInvariant)]
    private static partial Regex OpacityZero();

    [GeneratedRegex(@"font-size:0+(\.0+)?(px|pt|em|rem|%)?(;|""|'|$|!)", RegexOptions.CultureInvariant)]
    private static partial Regex FontSizeZero();

    private static int IndexOfClosingTag(string content, int from, string name)
    {
        int index = from;
        while (true)
        {
            int open = content.IndexOf("</", index, StringComparison.Ordinal);
            if (open < 0) return -1;
            int nameStart = open + 2;
            if (nameStart + name.Length <= content.Length && string.Compare(content, nameStart, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                (nameStart + name.Length == content.Length || !char.IsAsciiLetterOrDigit(content[nameStart + name.Length]))) return open;
            index = open + 2;
        }
    }

    private static int SkipTag(string content, int start)
    {
        int close = content.IndexOf('>', start);
        return close < 0 ? content.Length : close + 1;
    }

    /// <summary>Skips past the element opened just before <paramref name="from"/>, counting nested elements of the same name.</summary>
    private static int SkipElement(string content, int from, string name)
    {
        int depth = 1;
        int index = from;
        while (index < content.Length)
        {
            int next = content.IndexOf('<', index);
            if (next < 0) return content.Length;
            if (string.CompareOrdinal(content, next, "<!--", 0, 4) == 0)
            {
                int close = content.IndexOf("-->", next + 4, StringComparison.Ordinal);
                index = close < 0 ? content.Length : close + 3;
                continue;
            }
            if (!TryReadTag(content, next, out Tag tag))
            {
                index = next + 1;
                continue;
            }
            index = tag.End;
            if (!tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                if (!tag.IsClosing && RawTextElements.Contains(tag.Name))
                {
                    int close = IndexOfClosingTag(content, index, tag.Name);
                    index = close < 0 ? content.Length : SkipTag(content, close);
                }
                continue;
            }
            if (tag.IsClosing)
            {
                if (--depth == 0) return index;
            }
            else if (!tag.SelfClosing)
            {
                depth++;
            }
        }
        return content.Length;
    }
}

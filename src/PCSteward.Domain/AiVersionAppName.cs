using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PCSteward.Domain;

/// <summary>
/// Outside review item 3 (ADR-038 rule 14a): checks that a version on a page belongs to this app, not to another product on the
/// same page. A vendor's "about" page often lists several products, so a quote being on the page proves only that the number is
/// there. Code, not the model, requires the app's distinctive name words to come before the version in the same excerpt, with no
/// other version number between them. "Example Writer 5.0 · Example Calc 7.0" then gives Example Writer 5.0 and never 7.0.
/// When the check can't be made, the result is Unknown.
/// </summary>
public static class AiVersionAppName
{
    /// <summary>At most this many name words are required, so a long display name still matches its page.</summary>
    public const int MaximumWords = 3;

    // Words that say nothing about which product a line is about.
    private static readonly HashSet<string> Ordinary = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "of", "by", "app", "apps", "application", "software", "program", "setup", "installer", "install",
        "update", "updater", "edition", "version", "bit", "x64", "x86", "amd64", "arm64", "win", "win32", "win64", "windows", "desktop",
        "client", "en", "us", "gb", "inc", "ltd", "llc", "gmbh", "corp", "corporation", "company", "co",
    };

    /// <summary>
    /// The words that must name the app: the display name's words, without ordinary words and numbers, and without the publisher's
    /// words (so "Example Writer" by "Example Ltd" needs "writer", which "Example Calc" lacks). With no publisher, the first word of
    /// a name of two or more words is treated as the company. If nothing is left, every meaningful name word is used. Empty when the
    /// name has no usable word at all.
    /// </summary>
    public static IReadOnlyList<string> DistinctiveWords(string? appName, string? publisher)
    {
        List<string> name = [.. Words(appName).Where(word => !Ordinary.Contains(word)).Distinct(StringComparer.Ordinal)];
        HashSet<string> company = [.. Words(publisher)];
        List<string> distinctive = [.. name.Where(word => !company.Contains(word))];
        if (string.IsNullOrWhiteSpace(publisher) && distinctive.Count >= 2) distinctive.RemoveAt(0);
        if (distinctive.Count == 0) distinctive = name;
        return [.. distinctive.Take(MaximumWords)];
    }

    /// <summary>
    /// True when every one of <paramref name="words"/> appears, as a whole word, in <paramref name="text"/> after the last other
    /// version-like number that ends before <paramref name="versionIndex"/> and before the version itself.
    /// </summary>
    public static bool NameComesJustBefore(string text, int versionIndex, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(words);
        if (words.Count == 0 || versionIndex <= 0 || versionIndex > text.Length) return false;
        int segmentStart = 0;
        foreach (Match number in AiVersionPageText.VersionLikeNumbers(text))
        {
            if (number.Index + number.Length > versionIndex) break;
            segmentStart = number.Index + number.Length;
        }
        string segment = Fold(text[segmentStart..versionIndex]);
        return words.All(word => ContainsWord(segment, word));
    }

    /// <summary>
    /// True when <paramref name="version"/> appears in <paramref name="text"/> (as a whole token, optionally after a <c>v</c>) at
    /// a place where the app's name comes just before it.
    /// </summary>
    public static bool VersionFollowsName(string text, string version, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(version);
        if (version.Length == 0) return false;
        string pattern = @"(?<![0-9A-Za-z.\-])[vV]?" + Regex.Escape(version) + @"(?![0-9A-Za-z]|[.\-][0-9A-Za-z])";
        foreach (Match match in Regex.Matches(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            if (NameComesJustBefore(text, match.Index, words)) return true;
        }
        return false;
    }

    /// <summary>
    /// ADR-038 rule 15a: true when every one of <paramref name="words"/> appears somewhere in <paramref name="texts"/> (a found page's
    /// title, quote and address). An address often joins words ("msiafterburner"), so a word inside a longer one counts there.
    /// </summary>
    public static bool NamesApp(IReadOnlyList<string> texts, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(texts);
        ArgumentNullException.ThrowIfNull(words);
        string all = Fold(string.Join('\n', texts));
        return words.Count != 0 && words.All(word => word.Length >= 4 ? all.Contains(word, StringComparison.Ordinal) : ContainsWord(all, word));
    }

    private static IEnumerable<string> Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        StringBuilder word = new();
        foreach (char character in Fold(text))
        {
            if (char.IsLetterOrDigit(character))
            {
                word.Append(character);
                continue;
            }
            if (Usable(word)) yield return word.ToString();
            word.Clear();
        }
        if (Usable(word)) yield return word.ToString();
    }

    private static bool Usable(StringBuilder word) => word.Length >= 2 && !word.ToString().All(char.IsDigit);

    private static string Fold(string text)
    {
        string normal;
        try
        {
            normal = text.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            normal = text;
        }
        return normal.ToLower(CultureInfo.InvariantCulture);
    }

    private static bool ContainsWord(string folded, string word)
    {
        int index = 0;
        while ((index = folded.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            int end = index + word.Length;
            bool startsWord = index == 0 || !char.IsLetterOrDigit(folded[index - 1]);
            bool endsWord = end == folded.Length || !char.IsLetterOrDigit(folded[end]);
            if (startsWord && endsWord) return true;
            index = end;
        }
        return false;
    }
}

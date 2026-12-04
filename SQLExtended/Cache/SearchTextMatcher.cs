using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace SQLExtended.Cache;

/// <summary>
/// The one definition of "the search term occurs in this text" for SQL Search — object and column names, the
/// SQLite definition pass, Agent job steps and the preview highlighter all go through it, so a result is never
/// listed by one rule and highlighted (or not) by another.
///
/// <para><b>Match whole word</b> uses T-SQL identifier characters as word characters — letters, digits,
/// <c>_</c>, <c>@</c>, <c>#</c> and <c>$</c> — not Visual Studio's letters-digits-underscore. So <c>person</c>
/// finds <c>dbo.person</c>, <c>[person]</c> and <c>WHERE person = 1</c>, but not <c>person_id</c>,
/// <c>@person</c> or <c>#person</c>, each of which is a different name. As in Visual Studio, a boundary is
/// only required on a side where the term itself starts or ends with a word character: <c>[person]</c> or
/// <c>.person</c> needs nothing further, since the bracket or dot is already the edge.</para>
///
/// <para><b>Wildcards</b> are opt-in: <c>*</c> (or SQL's <c>%</c>) stands for any run of characters and
/// <c>?</c> (or <c>_</c>) for exactly one; everything else is literal. The pattern is compiled to a
/// <see cref="Regex"/> and cached, because the definition pass calls this once per row. Whole word still
/// applies, on the edges the pattern spells literally: <c>person*</c> needs a word boundary before it, not
/// after it, and <c>?erson</c> needs neither.</para>
///
/// <para>Comparison is <see cref="StringComparison.OrdinalIgnoreCase"/>, as it always was here; the wildcard
/// Regex uses <see cref="RegexOptions.IgnoreCase"/> with <see cref="RegexOptions.CultureInvariant"/>.</para>
/// </summary>
internal static class SearchTextMatcher
{
    /// <summary>Compiled wildcard patterns kept for reuse; the cache is dropped wholesale when it overflows.</summary>
    private const int WildcardCacheLimit = 64;

    private static readonly object WildcardCacheLock = new object();
    private static readonly Dictionary<string, Regex> WildcardCache = new Dictionary<string, Regex>(StringComparer.Ordinal);

    /// <summary>A pathological pattern against a long definition must not hold a search open.</summary>
    private static readonly TimeSpan WildcardTimeout = TimeSpan.FromSeconds(1);

    public static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == '#' || c == '$';

    public static bool Contains(string text, string term, bool wholeWord) => IndexOf(text, term, 0, wholeWord) >= 0;

    /// <summary>True when <paramref name="term"/> matches <paramref name="text"/> under the selected options.</summary>
    public static bool Matches(string text, string term, bool wholeWord, bool wildcard) => IndexOf(text, term, 0, wholeWord, wildcard) >= 0;

    /// <summary>Index of the first match at or after <paramref name="startIndex"/>, or -1.</summary>
    public static int IndexOf(string text, string term, int startIndex, bool wholeWord) => IndexOf(text, term, startIndex, wholeWord, false);

    /// <summary>Index of the first match at or after <paramref name="startIndex"/>, or -1. Wildcard-capable.</summary>
    public static int IndexOf(string text, string term, int startIndex, bool wholeWord, bool wildcard)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(term)) return -1;

        return wildcard ? IndexOfWildcard(text, term, startIndex, wholeWord) : IndexOfLiteral(text, term, startIndex, wholeWord);
    }

    /// <summary>
    /// First match at or after <paramref name="startIndex"/> with its length, so a caller can highlight or select it.
    /// Under a wildcard the pattern's length is not the match's — <c>person*</c> matches more than it spells.
    /// </summary>
    public static bool TryFind(string text, string term, int startIndex, bool wholeWord, bool wildcard, out int index, out int length)
    {
        index = -1;
        length = 0;
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(term)) return false;

        index = wildcard
            ? IndexOfWildcard(text, term, startIndex, wholeWord, out length)
            : IndexOfLiteral(text, term, startIndex, wholeWord);
        if (index < 0)
        {
            length = 0;
            return false;
        }

        if (!wildcard) length = term.Length;
        return true;
    }

    private static int IndexOfLiteral(string text, string term, int startIndex, bool wholeWord)
    {
        bool checkStart = wholeWord && IsWordChar(term[0]);
        bool checkEnd = wholeWord && IsWordChar(term[term.Length - 1]);

        int index = startIndex;
        while (index <= text.Length - term.Length && (index = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = index + term.Length;
            bool startOk = !checkStart || index == 0 || !IsWordChar(text[index - 1]);
            bool endOk = !checkEnd || end == text.Length || !IsWordChar(text[end]);
            if (startOk && endOk) return index;
            index++;
        }

        return -1;
    }

    private static int IndexOfWildcard(string text, string term, int startIndex, bool wholeWord) =>
        IndexOfWildcard(text, term, startIndex, wholeWord, out _);

    private static int IndexOfWildcard(string text, string term, int startIndex, bool wholeWord, out int length)
    {
        length = 0;
        if (startIndex < 0) startIndex = 0;
        if (startIndex > text.Length) return -1;

        Regex regex = GetWildcardRegex(term);
        if (regex == null) return -1;

        // Only the pattern's own literal edges ask for a boundary; an edge that is a wildcard already accepts
        // whatever is there, so requiring a word boundary would reject a match like `?erson` before "xyzerson".
        bool checkStart = wholeWord && !IsWildcard(term[0]) && IsWordChar(term[0]);
        bool checkEnd = wholeWord && !IsWildcard(term[term.Length - 1]) && IsWordChar(term[term.Length - 1]);

        try
        {
            Match match = startIndex > 0 ? regex.Match(text, startIndex) : regex.Match(text);
            while (match.Success)
            {
                int index = match.Index;
                int end = index + match.Length;
                bool startOk = !checkStart || index == 0 || !IsWordChar(text[index - 1]);
                bool endOk = !checkEnd || end == text.Length || !IsWordChar(text[end]);
                if (startOk && endOk)
                {
                    length = match.Length;
                    return index;
                }

                match = match.NextMatch();
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Treated as no match rather than propagated: one slow row must not fail the whole search.
        }

        return -1;
    }

    private static bool IsWildcard(char c) => c == '*' || c == '%' || c == '?' || c == '_';

    /// <summary>
    /// The compiled form of a wildcard term, cached. Returns null if the pattern cannot be compiled, though
    /// every character is escaped here, so in practice only the Regex constructor's own limits can cause that.
    /// </summary>
    private static Regex GetWildcardRegex(string term)
    {
        lock (WildcardCacheLock)
        {
            if (WildcardCache.TryGetValue(term, out var cached)) return cached;
        }

        Regex regex;
        try
        {
            regex = new Regex(BuildWildcardRegexPattern(term), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, WildcardTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }

        lock (WildcardCacheLock)
        {
            if (WildcardCache.Count >= WildcardCacheLimit) WildcardCache.Clear();
            WildcardCache[term] = regex;
        }

        return regex;
    }

    private static string BuildWildcardRegexPattern(string term)
    {
        var sb = new StringBuilder(term.Length + 8);
        foreach (char c in term)
        {
            if (c == '*' || c == '%') sb.Append(".*");
            else if (c == '?' || c == '_') sb.Append('.');
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }

    /// <summary>
    /// <c>%term%</c> for SQLite's LIKE, with <c>%</c>, <c>_</c> and the escape character itself escaped by
    /// <see cref="SqliteLikeEscape"/>; the query must say <c>ESCAPE '\'</c>. Unescaped, a term containing
    /// <c>_</c> — which is most column names — matched any character there, and <c>%</c> matched anything.
    /// SQLite has no <c>[…]</c> class, so unlike the msdb pattern <c>[</c> is left alone.
    /// </summary>
    public static string BuildSqliteLikePattern(string term)
    {
        var sb = new StringBuilder(term.Length + 8);
        sb.Append('%');
        foreach (char c in term)
        {
            if (c == '%' || c == '_' || c == SqliteLikeEscape) sb.Append(SqliteLikeEscape);
            sb.Append(c);
        }
        sb.Append('%');
        return sb.ToString();
    }

    /// <summary>
    /// <c>%term%</c> for LIKE when the user typed a wildcard pattern: <c>*</c> becomes <c>%</c>, <c>?</c>
    /// becomes <c>_</c>, and everything else is literal except the escape character itself. A user-typed
    /// <c>%</c> or <c>_</c> is deliberately left as a wildcard — that is the SQL habit the tooltip promises.
    /// </summary>
    public static string BuildWildcardLikePattern(string term)
    {
        var sb = new StringBuilder(term.Length + 8);
        sb.Append('%');
        foreach (char c in term)
        {
            if (c == '*' || c == '%') sb.Append('%');
            else if (c == '?' || c == '_') sb.Append('_');
            else
            {
                if (c == SqliteLikeEscape) sb.Append(SqliteLikeEscape);
                sb.Append(c);
            }
        }
        sb.Append('%');
        return sb.ToString();
    }

    public const char SqliteLikeEscape = '\\';
}
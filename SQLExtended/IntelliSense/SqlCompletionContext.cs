using System.Text.RegularExpressions;

namespace SQLExtended.IntelliSense;

/// <summary>
/// Determines the completion context by scanning text backward from the cursor position.
/// Identifies whether we're in a position where table/view names are expected.
/// </summary>
internal static class SqlCompletionContext
{
    /// <summary>
    /// Keywords after which an object name (table/view) is expected.
    /// Matches multi-word keywords like "LEFT JOIN", "INSERT INTO", etc.
    /// </summary>
    private static readonly Regex ObjectContextPattern = new Regex(
        @"(?i)\b(?:FROM|(?:INNER|LEFT|RIGHT|CROSS|FULL(?:\s+OUTER)?)\s+JOIN|JOIN|INTO|UPDATE|DELETE\s+FROM|TRUNCATE\s+TABLE|ALTER\s+TABLE|DROP\s+TABLE|INSERT\s+INTO|TABLE)\s+$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// Checks whether the text leading up to the cursor expects a table/view name.
    /// Looks at the last ~500 characters before the cursor to handle multi-line queries.
    /// </summary>
    public static bool IsObjectNameExpected(string textBeforeCursor)
    {
        if (string.IsNullOrEmpty(textBeforeCursor))
            return false;

        // Only check the last 500 chars for performance
        if (textBeforeCursor.Length > 500)
            textBeforeCursor = textBeforeCursor.Substring(textBeforeCursor.Length - 500);

        return ObjectContextPattern.IsMatch(textBeforeCursor);
    }

    /// <summary>
    /// Extracts the schema prefix if the user typed "dbo." — returns "dbo" (without the dot).
    /// Returns null if no schema prefix is present.
    /// </summary>
    public static string GetSchemaPrefix(string textBeforeCursor)
    {
        if (string.IsNullOrEmpty(textBeforeCursor))
            return null;

        // Match a schema name followed by a dot at the end: "dbo." or "[dbo]."
        var match = Regex.Match(textBeforeCursor, @"(?:\[?(\w+)\]?)\.\s*$");
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// Resolves the schema segment of a multi-part name: an omitted part means <c>dbo</c>.
    /// <c>SELECT * FROM MyDb..Orders</c> is <c>MyDb.dbo.Orders</c> as far as the server is concerned, so completion
    /// must offer dbo's tables. Filtering the list on the empty string instead finds no schema at all, and the
    /// result is an empty list — indistinguishable on screen from OtherDb having no tables.
    /// </summary>
    public static string ResolveSchemaPart(string schemaPart)
        => string.IsNullOrWhiteSpace(schemaPart) ? "dbo" : schemaPart;

    /// <summary>
    /// Returns the qualifier segments that appear before the final dot at the cursor,
    /// i.e. the already-typed prefix of a (possibly multi-part) object reference. The
    /// trailing partial being typed after the last dot is NOT included.
    ///   "FROM "                  → []                  (no reference yet)
    ///   "FROM Cust"              → []                  ("Cust" is the partial, no dot)
    ///   "FROM dbo."              → ["dbo"]
    ///   "FROM dbo.Cust"          → ["dbo"]
    ///   "FROM MyDb.dbo."         → ["MyDb", "dbo"]
    ///   "FROM MyDb.dbo.Cust"     → ["MyDb", "dbo"]
    ///   "FROM [MyDb].[dbo].[Cus" → ["MyDb", "dbo"]   (the unclosed "[" belongs to the partial)
    /// Brackets are stripped from each segment.
    /// </summary>
    public static System.Collections.Generic.List<string> GetQualifierParts(string textBeforeCursor)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (string.IsNullOrEmpty(textBeforeCursor))
            return parts;

        // Scan back over the qualified identifier token at the cursor. Bracketed segments
        // ([My Db]) may contain spaces, so consume everything between matching brackets.
        int end = textBeforeCursor.Length;
        int i = end - 1;
        bool inBracket = false;
        while (i >= 0)
        {
            char c = textBeforeCursor[i];
            if (inBracket)
            {
                if (c == '[') inBracket = false;
                i--;
                continue;
            }
            if (c == ']') { inBracket = true; i--; continue; }
            // An unclosed '[' is the partial being typed ("[Ord"), not a boundary. Without this the scan stops
            // there, "[MyDb].[dbo].[Ord" reports no qualifiers at all, and the list is the bare FROM list
            // instead of that database's tables — the bracketed form of the same context, answered differently.
            if (c == '[') { i--; continue; }
            if (char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '#' || c == '@') { i--; continue; }
            break;
        }

        string token = textBeforeCursor.Substring(i + 1, end - (i + 1));
        if (token.Length == 0)
            return parts;

        // Split on top-level dots (dots inside brackets are part of the name); the final
        // element is the partial being typed after the last dot and is dropped.
        var segments = SplitQualifiedSegments(token);
        for (int s = 0; s < segments.Count - 1; s++)
            parts.Add(segments[s]);

        return parts;
    }

    /// <summary>Splits a qualified identifier on top-level dots, stripping brackets from each segment.</summary>
    private static System.Collections.Generic.List<string> SplitQualifiedSegments(string token)
    {
        var segments = new System.Collections.Generic.List<string>();
        var sb = new System.Text.StringBuilder();
        bool inBracket = false;

        foreach (char c in token)
        {
            if (c == '[') { inBracket = true; continue; }
            if (c == ']') { inBracket = false; continue; }
            if (c == '.' && !inBracket) { segments.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(c);
        }
        segments.Add(sb.ToString().Trim());
        return segments;
    }

    /// <summary>
    /// Returns true if the character could be part of a SQL identifier (for filtering).
    /// </summary>
    public static bool IsIdentifierChar(char c)
    {
        return char.IsLetterOrDigit(c) || c == '_' || c == '#' || c == '@';
    }

    /// <summary>
    /// Checks if two strings match using camelCase/PascalCase hump matching.
    /// Typing "OD" matches "OrderDetails", "od" matches "order_details".
    /// </summary>
    public static bool IsCamelCaseMatch(string typedText, string candidateName)
    {
        if (string.IsNullOrEmpty(typedText) || string.IsNullOrEmpty(candidateName))
            return false;

        // First try simple substring match (case-insensitive)
        if (candidateName.IndexOf(typedText, System.StringComparison.OrdinalIgnoreCase) >= 0)
            return true;

        // CamelCase hump matching: each typed char matches the start of a "hump"
        int candidateIdx = 0;
        for (int i = 0; i < typedText.Length; i++)
        {
            char target = char.ToUpperInvariant(typedText[i]);
            bool found = false;

            while (candidateIdx < candidateName.Length)
            {
                char c = candidateName[candidateIdx];
                candidateIdx++;

                // Match at uppercase boundary or after underscore
                if (char.ToUpperInvariant(c) == target &&
                    (candidateIdx == 1 || char.IsUpper(c) || candidateName[candidateIdx - 2] == '_'))
                {
                    found = true;
                    break;
                }
            }

            if (!found) return false;
        }

        return true;
    }

    /// <summary>Shortest typed text that may match by skipping characters ("pro" is already a prefix).</summary>
    private const int SubsequenceMinTypedLength = 3;

    /// <summary>Score a match must reach per typed character, or it is treated as no match at all.</summary>
    private const int SubsequenceMinQualityPerCharacter = 4;

    // Weights of the quality score. A match at the candidate's first character, at a word boundary, or
    // immediately after the previous one is what a person means by "this is the name I was typing"; a gap is
    // what they mean by "it is only in there somewhere". Ordering by the score is what makes the difference
    // visible, since every subsequence match shares one rank.
    private const int SubsequenceAnchoredBonus = 24;
    private const int SubsequenceWordStartBonus = 12;
    private const int SubsequenceConsecutiveBonus = 8;
    private const int SubsequenceMaxGapPenalty = 10;

    /// <summary>
    /// True when <paramref name="typedText"/> occurs inside <paramref name="candidateName"/> as a
    /// <b>subsequence</b> — its characters in order, but with characters left out: <c>prolist</c> matches
    /// <c>ProductList</c>, which is neither a prefix nor a substring. Typing every character of a long name
    /// is the case this exists for.
    /// </summary>
    public static bool IsSubsequenceMatch(string typedText, string candidateName)
        => MatchSubsequence(typedText, candidateName) > 0;

    /// <summary>
    /// Scores <paramref name="typedText"/> as a subsequence of <paramref name="candidateName"/>: 0 when it is
    /// not one (or is a poor enough one to be noise), otherwise higher for a match that starts the name, lands
    /// on word boundaries and keeps its characters together.
    /// </summary>
    /// <remarks>
    /// <para>The score replaced a hard cap on the matched span. The cap was <c>typed × 2 + 2</c>, which rejects
    /// exactly the names this rule exists for: <c>bprm</c> against <c>BS_ProductReleaseMapping</c> consumes 18
    /// characters against a budget of 10, and a long identifier is where a person abbreviates instead of
    /// typing every character. The span is now priced into the score instead of disqualifying the match.</para>
    /// <para>Two guards remain, because they reject a match rather than rank it: at least three characters
    /// typed (two letters are a subsequence of most of the list), and the first typed character must be the
    /// candidate's first — unanchored, <c>ist</c> finds <c>ProductList</c> and every short word finds a page of
    /// names. Below <see cref="SubsequenceMinQualityPerCharacter"/> the match is dropped: roughly, a character
    /// must have bought a word start or an adjacency, not merely an appearance.</para>
    /// <para>Deliberately case-insensitive character by character rather than hump-aware: the hump rule is
    /// <see cref="IsCamelCaseMatch"/> and ranks above this one, because "pl" meaning ProductList is a stronger
    /// signal than the same letters happening to appear in order.</para>
    /// </remarks>
    public static int MatchSubsequence(string typedText, string candidateName)
    {
        if (string.IsNullOrEmpty(typedText) || string.IsNullOrEmpty(candidateName))
            return 0;
        if (typedText.Length < SubsequenceMinTypedLength || candidateName.Length < typedText.Length)
            return 0;
        if (char.ToUpperInvariant(typedText[0]) != char.ToUpperInvariant(candidateName[0]))
            return 0;

        int score = 0;
        int candidateIdx = 0;
        int previousMatch = -1;

        for (int i = 0; i < typedText.Length; i++)
        {
            char target = char.ToUpperInvariant(typedText[i]);
            bool found = false;

            while (candidateIdx < candidateName.Length)
            {
                int index = candidateIdx;
                char c = candidateName[candidateIdx];
                candidateIdx++;

                if (char.ToUpperInvariant(c) != target)
                    continue;

                found = true;
                if (previousMatch < 0)
                {
                    score += SubsequenceAnchoredBonus;
                }
                else
                {
                    if (index == previousMatch + 1)
                        score += SubsequenceConsecutiveBonus;
                    if (IsWordStart(candidateName, index))
                        score += SubsequenceWordStartBonus;

                    int gap = index - previousMatch - 1;
                    score -= gap > SubsequenceMaxGapPenalty ? SubsequenceMaxGapPenalty : gap;
                }

                previousMatch = index;
                break;
            }

            if (!found) return 0;
        }

        return score >= typedText.Length * SubsequenceMinQualityPerCharacter ? score : 0;
    }

    /// <summary>True at the first character of a word: the start, after an underscore or digit, or a hump.</summary>
    private static bool IsWordStart(string name, int index)
    {
        if (index <= 0)
            return true;

        char previous = name[index - 1];
        return previous == '_' || char.IsDigit(previous) || (char.IsUpper(name[index]) && !char.IsUpper(previous));
    }
}

using System;
using System.Collections.Generic;
using System.Text;

namespace SQLExtended.IntelliSense;

/// <summary>Which rule admitted a candidate name, ordered from strongest to weakest.</summary>
internal enum CompletionMatchKind
{
    None = 0,

    /// <summary>Every typed character appears in order, with characters skipped between them.</summary>
    Subsequence,

    /// <summary>The same, but at least half the characters land on a word start.</summary>
    CamelPartial,

    /// <summary>Every typed character lands on a word start (<c>PL</c> → ProductList, <c>BPRM</c> → BS_…).</summary>
    CamelAll,

    /// <summary>Substring of the filter text, which is where bracketed and snippet bodies live.</summary>
    FilterTextSubstring,

    /// <summary>Substring of the primary name, inside a word.</summary>
    Substring,

    /// <summary>Substring of the primary name that starts a word (<c>Order</c> → Sales_Order).</summary>
    WordStartSubstring,

    /// <summary>The name begins with the typed text.</summary>
    Prefix,

    /// <summary>The name is the typed text.</summary>
    Exact,
}

/// <summary>What one candidate matched, and how well.</summary>
internal readonly struct CompletionMatch
{
    public CompletionMatch(
        bool matched,
        CompletionMatchKind kind,
        string candidate,
        int startIndex,
        int span,
        int wordStartHits,
        bool caseExact,
        bool endsAtBoundary)
    {
        Matched = matched;
        Kind = kind;
        Candidate = candidate ?? string.Empty;
        StartIndex = startIndex;
        Span = span;
        WordStartHits = wordStartHits;
        CaseExact = caseExact;
        EndsAtBoundary = endsAtBoundary;
    }

    public bool Matched { get; }

    public CompletionMatchKind Kind { get; }

    /// <summary>The string the match was found in — the primary name, or the filter text for that kind.</summary>
    public string Candidate { get; }

    public int StartIndex { get; }

    /// <summary>Characters of <see cref="Candidate"/> the match consumed; equal to the typed length when contiguous.</summary>
    public int Span { get; }

    public int WordStartHits { get; }

    public bool CaseExact { get; }

    public bool EndsAtBoundary { get; }

    /// <summary>Same match, a different rule's band — used when the loose scan lands on humps.</summary>
    public CompletionMatch WithKind(CompletionMatchKind kind)
        => new(Matched, kind, Candidate, StartIndex, Span, WordStartHits, CaseExact, EndsAtBoundary);
}

/// <summary>
/// One weighted score for a completion candidate, replacing the old "rank, then quality, then alphabet"
/// ordering. Every signal contributes a number; the numbers are chosen so that a stronger <b>kind</b> of
/// match cannot be overtaken by a weaker one however good its position, its casing or its usage history is.
///
/// <para>The bands are 250 apart and a candidate can gain at most 100 (quality) + 70 (context) on top of its
/// band's base, so crossing a band takes a difference of more than 250 — which no combination of the smaller
/// terms can produce. That is the invariant <c>CompletionRankingTests</c> pins: typing a name in full always
/// puts it first, and a table you use all day never outranks the prefix you just typed.</para>
///
/// <para>The bands are, highest first: <b>2000</b> a table alias that is in scope (not a kind of match —
/// whatever rule admitted the item, see <see cref="AliasScore"/>); <b>1750</b> exact; <b>1500</b> prefix;
/// <b>1250</b> word-start substring; <b>1000</b> mid-word substring; <b>750</b> filter-text substring;
/// <b>500</b> every typed letter on a hump; <b>250</b> most typed letters on a hump; <b>0</b> loose
/// subsequence. The alias band sits above every match kind on purpose: an alias is the only name a query
/// brings into scope itself, so when it matches the typed word it is what the user meant, while a table
/// called <c>PIM</c> that happens to be exact is a guess. Its base is 250 above <c>ExactScore</c>, and it
/// takes no usage context at all (see <c>SqlCompletionItemManager</c>), so only another alias item can
/// outrank it.</para>
///
/// <para>Within a band everything is free to move: <see cref="Quality"/> from where the match landed and how
/// tightly, <see cref="CompletionUsageStore"/> from how often and how recently the object was used. That is
/// what the old ladder could not express — every prefix match scored the same and came back alphabetically,
/// so "I use this table all day" had nowhere to go.</para>
/// </summary>
internal static class CompletionRanking
{
    // Band bases, 250 apart: quality (≤100) plus context (≤70) cannot cross a band.
    /// <summary>
    /// The band of an item that inserts a table alias declared in the current statement. Not a
    /// <see cref="CompletionMatchKind"/>: the alias band is chosen by the item, not by the rule that matched
    /// it, so a fuzzy-matched alias still beats an exactly typed table name. 250 above
    /// <see cref="ExactScore"/> keeps the band invariant, and the item manager never adds usage context to an
    /// alias, so nothing outside the band can reach it.
    /// </summary>
    internal const int AliasScore = 2000;

    internal const int ExactScore = 1750;
    internal const int PrefixScore = 1500;
    internal const int WordStartSubstringScore = 1250;
    internal const int SubstringScore = 1000;
    internal const int FilterTextSubstringScore = 750;
    internal const int CamelAllScore = 500;
    internal const int CamelPartialScore = 250;
    internal const int SubsequenceScore = 0;

    internal const int MaxQuality = 100;

    /// <summary>The most a usage history may add; below the 250 band gap on purpose.</summary>
    internal const int MaxContext = 70;

    /// <summary>Quality weights, summing to <see cref="MaxQuality"/>.</summary>
    private const int StartAtNameQuality = 30;
    private const int StartAtWordQuality = 20;
    private const int ContiguityQuality = 30;
    private const int BoundaryQuality = 15;
    private const int CaseQuality = 10;
    private const int DensityQuality = 15;

    /// <summary>A typed word shorter than this never reaches the loose kinds.</summary>
    internal const int LooseMinimumTypedLength = 3;

    /// <summary>
    /// A match's starting position is a word start when it opens the name, follows <c>_</c> or a digit, or
    /// is an uppercase letter after a lowercase one. Those three are what people type as initials, and they
    /// are the boundaries <c>BS_ProductReleaseMapping</c>, <c>order_line_item</c> and <c>ProductList</c>
    /// each present.
    /// </summary>
    internal static bool IsWordStart(string name, int index)
    {
        if (name == null || index < 0 || index >= name.Length)
            return false;
        if (index == 0)
            return true;

        char previous = name[index - 1];

        // A separator is a boundary too: "[Ongoing Qty]" has its second word behind a space, and the
        // bracketed form is what filter text carries, so without this "Qty" only matched mid-word.
        if (previous == '_' || char.IsDigit(previous) || !char.IsLetterOrDigit(previous))
            return true;

        return char.IsUpper(name[index]) && !char.IsUpper(previous);
    }

    /// <summary>Builds the applicable span of the primary name (the part after the last dot).</summary>
    internal static int PrimaryNameStart(string displayText)
    {
        if (string.IsNullOrEmpty(displayText))
            return 0;
        int dot = displayText.LastIndexOf('.');
        return dot >= 0 && dot + 1 < displayText.Length ? dot + 1 : 0;
    }

    /// <summary>
    /// Finds how <paramref name="typed"/> matches the item, strongest rule that applies first. The loose
    /// rules are opt-in (<paramref name="camelCase"/>, <paramref name="fuzzy"/>), matching the settings.
    /// </summary>
    internal static CompletionMatch Match(string typed, string displayText, string filterText, bool camelCase, bool fuzzy)
    {
        if (string.IsNullOrEmpty(typed))
            return default;

        string display = displayText ?? string.Empty;
        if (display.Length == 0)
            return default;

        string filter = string.IsNullOrEmpty(filterText) ? display : filterText;
        int primaryStart = PrimaryNameStart(display);
        string primary = display.Substring(primaryStart);

        if (string.Equals(display, typed, StringComparison.OrdinalIgnoreCase))
            return Contiguous(CompletionMatchKind.Exact, primary, typed, 0);

        if (string.Equals(primary, typed, StringComparison.OrdinalIgnoreCase))
            return Contiguous(CompletionMatchKind.Exact, primary, typed, 0);

        if (display.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            return Contiguous(CompletionMatchKind.Prefix, primary, typed, 0);

        if (primary.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            return Contiguous(CompletionMatchKind.Prefix, primary, typed, 0);

        int index = primary.IndexOf(typed, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            var kind = IsWordStart(primary, index) ? CompletionMatchKind.WordStartSubstring : CompletionMatchKind.Substring;
            return Contiguous(kind, primary, typed, index);
        }

        int filterIndex = filter.IndexOf(typed, StringComparison.OrdinalIgnoreCase);
        if (filterIndex >= 0)
            return Contiguous(CompletionMatchKind.FilterTextSubstring, filter, typed, filterIndex);

        if (typed.Length < 2)
            return default;

        // The hump rule gets its own scan rather than the greedy scan's word-start count: the greedy scan takes
        // the first occurrence of each typed character, so "bprm" against BS_ProductReleaseMapping stops at the
        // r inside Product instead of the R that opens Release, and reports three initials where the user typed
        // four. Scanning word starts only cannot drift off an initial.
        if (camelCase)
        {
            var humps = Subsequence(primary, typed, wordStartsOnly: true);
            if (humps.Matched)
                return humps.WithKind(CompletionMatchKind.CamelAll);
        }

        var loose = Subsequence(primary, typed);
        if (!loose.Matched)
            return default;

        if (camelCase && typed.Length >= LooseMinimumTypedLength && loose.WordStartHits * 2 >= typed.Length)
            return loose.WithKind(CompletionMatchKind.CamelPartial);

        return fuzzy && typed.Length >= LooseMinimumTypedLength ? loose : default;
    }

    /// <summary>Quality of the match in 0..<see cref="MaxQuality"/>, independent of which band it is in.</summary>
    internal static int Quality(CompletionMatch match, int typedLength)
    {
        if (!match.Matched || typedLength <= 0)
            return 0;

        int start = match.StartIndex == 0
            ? StartAtNameQuality
            : IsWordStart(match.Candidate, match.StartIndex) ? StartAtWordQuality : 0;

        int contiguity = match.Span <= typedLength
            ? ContiguityQuality
            : ContiguityQuality * typedLength / match.Span;

        int boundary = match.EndsAtBoundary ? BoundaryQuality : 0;

        int casing = match.CaseExact ? CaseQuality : 0;

        int density = match.Kind is CompletionMatchKind.Subsequence or CompletionMatchKind.CamelPartial or CompletionMatchKind.CamelAll
            ? DensityQuality * match.WordStartHits / typedLength
            : DensityQuality;

        return Math.Min(MaxQuality, start + contiguity + boundary + casing + density);
    }

    /// <summary>The band's base score, before quality and context.</summary>
    internal static int BaseScore(CompletionMatchKind kind) => kind switch
    {
        CompletionMatchKind.Exact => ExactScore,
        CompletionMatchKind.Prefix => PrefixScore,
        CompletionMatchKind.WordStartSubstring => WordStartSubstringScore,
        CompletionMatchKind.Substring => SubstringScore,
        CompletionMatchKind.FilterTextSubstring => FilterTextSubstringScore,
        CompletionMatchKind.CamelAll => CamelAllScore,
        CompletionMatchKind.CamelPartial => CamelPartialScore,
        CompletionMatchKind.Subsequence => SubsequenceScore,
        _ => -1,
    };

    /// <summary>
    /// The score everything is sorted by: band base + quality + context. Context is capped at
    /// <see cref="MaxContext"/>, the small term that lets usage reorder a band without crossing out of it.
    /// </summary>
    /// <param name="isAlias">
    /// True for an item that inserts an alias declared on a table reference in the current statement. Such an
    /// item takes <see cref="AliasScore"/> instead of its match kind's band; the match still has to have
    /// happened, so the guards on the loose rules apply to aliases too.
    /// </param>
    internal static int Score(CompletionMatch match, int typedLength, int context, bool isAlias = false)
    {
        // An alias takes its own band, but only once a rule has actually matched it: the guards on the loose
        // kinds (three typed characters, first character anchored) decide that before the band is chosen.
        if (!match.Matched)
            return -1;

        int baseScore = isAlias ? AliasScore : BaseScore(match.Kind);
        if (baseScore < 0)
            return -1;

        int clamped = Math.Max(0, Math.Min(MaxContext, context));
        return baseScore + Quality(match, typedLength) + clamped;
    }

    /// <summary>
    /// Greedy forward scan for the typed characters in order. Greedy is not always the highest-scoring
    /// alignment, but it is the same order the reader expects and it costs one pass over a short name.
    /// </summary>
    internal static CompletionMatch Subsequence(string candidate, string typed, bool wordStartsOnly = false)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(typed) || typed.Length > candidate.Length)
            return default;

        int hits = 0;
        int wordStartHits = 0;
        int lastIndex = -1;
        int firstIndex = -1;
        bool caseExact = true;
        var matched = new StringBuilder(typed.Length);

        for (int i = 0; i < candidate.Length && hits < typed.Length; i++)
        {
            if (char.ToUpperInvariant(candidate[i]) != char.ToUpperInvariant(typed[hits]))
                continue;

            bool atWordStart = IsWordStart(candidate, i);
            if (wordStartsOnly && !atWordStart)
                continue;

            if (firstIndex < 0)
                firstIndex = i;

            if (candidate[i] != typed[hits])
                caseExact = false;

            if (atWordStart)
                wordStartHits++;

            matched.Append(candidate[i]);
            lastIndex = i;
            hits++;
        }

        if (hits < typed.Length)
            return default;

        int span = lastIndex - firstIndex + 1;

        // Two guards, both for matches that look like a false positive on screen, and both anchored on a word
        // start rather than on the name's first character. The first typed character has to open the name or a
        // word inside it: "ist" (contiguous, but mid-word) does not find ProductList, and "odt" does not either,
        // because its "o" is in the middle of "Product". It used to require the name's very first character, which
        // also rejected "prolist" against "BS_ProductList" — an ordered subsequence that lands on P, R, O, L, I, S,
        // T and is exactly how people abbreviate a warehouse name. That was invisible while the typed name started
        // with the table's own first letter and silently empty the moment it did not.
        if (firstIndex != 0 && !IsWordStart(candidate, firstIndex))
            return default;

        // The second guard: the match has to have bought something — two word starts, or a span no wider than
        // three times the typed length.
        if (wordStartHits < 2 && span > typed.Length * 3)
            return default;

        return new CompletionMatch(
            matched: true,
            kind: CompletionMatchKind.Subsequence,
            candidate: candidate,
            startIndex: firstIndex,
            span: span,
            wordStartHits: wordStartHits,
            caseExact: caseExact,
            endsAtBoundary: IsBoundaryAt(candidate, lastIndex + 1));
    }

    /// <summary>A contiguous match: the typed text appears in the candidate at <paramref name="index"/>.</summary>
    private static CompletionMatch Contiguous(CompletionMatchKind kind, string candidate, string typed, int index)
    {
        int wordStartHits = 0;
        for (int i = index; i < index + typed.Length && i < candidate.Length; i++)
        {
            if (IsWordStart(candidate, i))
                wordStartHits++;
        }

        bool caseExact = string.CompareOrdinal(candidate.Substring(index, Math.Min(typed.Length, candidate.Length - index)), typed) == 0;

        return new CompletionMatch(
            matched: true,
            kind: kind,
            candidate: candidate,
            startIndex: index,
            span: typed.Length,
            wordStartHits: wordStartHits,
            caseExact: caseExact,
            endsAtBoundary: IsBoundaryAt(candidate, index + typed.Length));
    }

    /// <summary>True when position <paramref name="index"/> ends a word — the name ends there, or a new word starts.</summary>
    internal static bool IsBoundaryAt(string name, int index)
    {
        if (name == null)
            return true;
        if (index <= 0 || index >= name.Length)
            return true;

        char next = name[index];
        if (next == '_' || char.IsDigit(next) || char.IsUpper(next))
            return true;

        return IsWordStart(name, index);
    }
}
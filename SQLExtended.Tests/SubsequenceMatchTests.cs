using System.Collections.Generic;
using System.Linq;
using SQLExtended.IntelliSense;
using Xunit;

namespace SQLExtended.Tests;

/// <summary>
/// Covers <see cref="SqlCompletionContext.MatchSubsequence"/>, which ranks the loosest tier of the
/// completion list (<c>SqlCompletionItemManager.Score</c> rank 7) when "Fuzzy matching" is on: the typed
/// characters appear in the name in order, with characters skipped between them.
///
/// <para>The case it exists for is typing a long identifier by its recognisable letters — <c>prolist</c>
/// for <c>ProductList</c>, <c>bprm</c> for <c>BS_ProductReleaseMapping</c> — which the other rules all
/// reject: it is not the name, not a prefix of it, not a substring of it, and not its hump initials. Before
/// this, the list simply dismissed, which reads as "the extension does not know that table".</para>
///
/// <para>Pinned because both failure directions are silent: too strict and the typed word still dismisses
/// the list or hides the long names this is for; too loose and the rule matches most of the catalogue — a
/// list that no longer narrows as you type looks like a matcher that works.</para>
/// </summary>
public class SubsequenceMatchTests
{
    [Theory]
    [InlineData("prolist", "ProductList")]         // the reported case: p-r-o…l-i-s-t
    [InlineData("PROLIST", "ProductList")]         // case-insensitive
    [InlineData("cstmr", "Customer")]
    [InlineData("prl", "ProductList")]             // hump initials also fit, but rank 6 owns them
    [InlineData("ordt", "OrderDetails")]           // skipped characters in the middle

    // A prefix is a subsequence too. The manager never reaches this rule for one — rank 3 has already
    // accepted it — so the matcher saying yes is the honest answer, not a leak.
    [InlineData("Product", "ProductList")]
    public void Matches(string typed, string candidate)
    {
        Assert.True(SqlCompletionContext.IsSubsequenceMatch(typed, candidate));
    }

    [Theory]
    [InlineData("ist", "ProductList")]             // unanchored: not the first character
    [InlineData("list", "ProductList")]            // a substring, but not from the first character
    [InlineData("oxd", "OrderDetails")]            // no 'x' in the name at all
    [InlineData("prolist", "ProductLineItem")]     // no 's' after the 'i'
    [InlineData("prolist", "OrderProductList")]    // anchored at the wrong first character
    [InlineData("pr", "ProductList")]              // below the three-character floor
    [InlineData("", "ProductList")]
    [InlineData("prolist", "")]
    [InlineData("prolist", "Pro")]                 // candidate shorter than typed
    public void DoesNotMatch(string typed, string candidate)
    {
        Assert.False(SqlCompletionContext.IsSubsequenceMatch(typed, candidate));
    }

    /// <summary>
    /// The names <c>bprm</c> is actually typed for: four long identifiers whose letters are far apart. The
    /// first version of this rule capped the matched span at <c>typed × 2 + 2</c>, which rejected every one of
    /// them — <c>BS_ProductReleaseMapping</c> consumes 18 characters against a budget of 10 — so the feature
    /// worked on <c>ProductList</c> and not on the catalog it was reported against.
    /// </summary>
    [Fact]
    public void LongNamesWithSparseLettersStillMatch()
    {
        var names = new[]
        {
            "BS_ProductReleaseMapping",
            "BS_ProductHierarchyMapping",
            "BS_ProductMappingPORConfig",
            "BS_SpecFeatureProcessorIdMapping",
        };

        foreach (var name in names)
            Assert.True(SqlCompletionContext.MatchSubsequence("bprm", name) > 0, $"{name} should match bprm");
    }

    /// <summary>
    /// Every subsequence match shares one rank, so the score is the only thing that can order them. Without it
    /// the list comes back alphabetically — an answer to "which names contain these letters", not to "which
    /// name did I mean". The order pinned here is the one the weights produce: a match that starts the name,
    /// lands on word boundaries and keeps its characters together wins.
    /// </summary>
    [Fact]
    public void TheScoreOrdersTheFourTablesThatMatchBprm()
    {
        var typed = "bprm";
        var scores = new[]
        {
            "BS_ProductReleaseMapping",
            "BS_ProductHierarchyMapping",
            "BS_ProductMappingPORConfig",
            "BS_SpecFeatureProcessorIdMapping",
        }.ToDictionary(name => name, name => SqlCompletionContext.MatchSubsequence(typed, name));

        // ReleaseMapping is the hump/initials match (B…P…R…M on word boundaries) and the camel rule
        // (rank 6) owns it, so among the rank-7 matches PORConfig is the strongest: its 'p' and 'r' are
        // adjacent, and the 'm' is only five characters later.
        Assert.True(scores["BS_ProductMappingPORConfig"] > scores["BS_ProductHierarchyMapping"]);
        Assert.True(scores["BS_ProductHierarchyMapping"] > scores["BS_SpecFeatureProcessorIdMapping"]);
    }

    /// <summary>
    /// The quality floor is what replaced the span cap as the noise guard: a character must have bought a
    /// word start or an adjacency, not merely an appearance far away. A compact three-letter word still
    /// matches a name that spreads its letters out, but scores below the compact name — which is the point of
    /// ordering rather than rejecting.
    /// </summary>
    [Fact]
    public void ScatteredLettersScoreBelowCompactOnes()
    {
        int compact = SqlCompletionContext.MatchSubsequence("abc", "aXbXc");
        int scattered = SqlCompletionContext.MatchSubsequence("abc", "axxxxxxxxxbxc");

        Assert.True(compact > 0);
        Assert.True(scattered > 0);
        Assert.True(scattered < compact);
    }

    /// <summary>
    /// An uppercase letter after a lowercase one is a word start, even inside a run with no underscores, so
    /// <c>abc</c> scores <b>higher</b> against <c>AxxxxxxxxBxC</c> (39) than against <c>aXbXc</c> (22): the
    /// letters land on humps in the first and on plain letters in the second. Worth pinning, because "the
    /// letters are far apart" is not the same as "the match is weak" once humps are counted.
    /// </summary>
    [Fact]
    public void AHumpCountsAsAWordStartEvenWhenTheLettersAreFarApart()
    {
        Assert.True(SqlCompletionContext.MatchSubsequence("abc", "AxxxxxxxxBxC")
            > SqlCompletionContext.MatchSubsequence("abc", "aXbXc"));
    }

    /// <summary>
    /// The two loose rules are layers, not alternatives: hump initials are a stronger signal than the same
    /// letters happening to occur in order, so they rank above the subsequence rule and must keep their own
    /// acceptance. If the hump rule were widened to subsequences, rank 6 and rank 7 would admit the same
    /// items and the ordering between them would be meaningless.
    /// </summary>
    [Fact]
    public void TheCamelHumpRuleStaysStricterThanTheSubsequenceRule()
    {
        Assert.True(SqlCompletionContext.IsCamelCaseMatch("pl", "ProductList"));
        Assert.False(SqlCompletionContext.IsCamelCaseMatch("prolist", "ProductList"));
        Assert.True(SqlCompletionContext.IsSubsequenceMatch("prolist", "ProductList"));

        // The reported catalog case, both halves: the initials rule finds ReleaseMapping and only it — the
        // other three reach the list through the subsequence rule below it.
        Assert.True(SqlCompletionContext.IsCamelCaseMatch("bprm", "BS_ProductReleaseMapping"));
        Assert.False(SqlCompletionContext.IsCamelCaseMatch("bprm", "BS_ProductHierarchyMapping"));
        Assert.False(SqlCompletionContext.IsCamelCaseMatch("bprm", "BS_ProductMappingPORConfig"));
        Assert.False(SqlCompletionContext.IsCamelCaseMatch("bprm", "BS_SpecFeatureProcessorIdMapping"));
    }
}
using SQLExtended.IntelliSense;
using Xunit;

namespace SQLExtended.Tests.IntelliSense;

/// <summary>
/// <see cref="CompletionRanking"/> is the whole filter — the MEF part claims the SQL content type, so the
/// shell's own item manager never runs and a rule that is wrong here is a table missing from the list, with
/// nothing on screen naming the rule.
///
/// <para>Two things are pinned. The <b>ladder</b>: a stronger kind of match always outranks a weaker one
/// (typing <c>ProductList</c> in full must put it first). And the <b>band distance</b>: the usage history can
/// reorder names inside a band and never across one — the number that makes that true (250) is only ever
/// checked indirectly, by the pairwise assertions here.</para>
/// </summary>
public class CompletionRankingTests
{
    private static int ScoreOf(string typed, string display, int context = 0)
    {
        var match = CompletionRanking.Match(typed, display, display, camelCase: true, fuzzy: true);
        Assert.True(match.Matched, $"'{typed}' should match '{display}'");
        return CompletionRanking.Score(match, typed.Length, context);
    }

    private static CompletionMatchKind KindOf(string typed, string display)
        => CompletionRanking.Match(typed, display, display, camelCase: true, fuzzy: true).Kind;

    [Fact]
    public void AnExactNameOutranksEveryLooserMatchEvenWithAFullUsageHistory()
    {
        int exact = ScoreOf("ProductList", "ProductList", context: 0);
        Assert.True(exact > ScoreOf("ProductList", "ProductList_BU", context: CompletionRanking.MaxContext));
        Assert.True(exact > ScoreOf("ProductList", "MyProductList", context: CompletionRanking.MaxContext));
        Assert.True(exact > ScoreOf("prolist", "ProductList", context: CompletionRanking.MaxContext));
    }

    [Fact]
    public void APrefixOutranksASubstringAndAWordStartSubstringOutranksAMidWordOne()
    {
        Assert.True(ScoreOf("prod", "Product") > ScoreOf("prod", "MyProduct", context: CompletionRanking.MaxContext));
        Assert.True(ScoreOf("order", "Sales_Order") > ScoreOf("order", "PreorderQueue", context: CompletionRanking.MaxContext));
        Assert.Equal(CompletionMatchKind.WordStartSubstring, KindOf("order", "Sales_Order"));
        Assert.Equal(CompletionMatchKind.Substring, KindOf("order", "PreorderQueue"));
    }

    [Fact]
    public void UsageReordersTwoNamesThatMatchEquallyWell()
    {
        int unused = ScoreOf("prod", "ProductList", context: 0);
        int used = ScoreOf("prod", "ProductMaster", context: CompletionRanking.MaxContext);

        // Same band, so the history decides — the promise the setting makes.
        Assert.True(used > unused);
    }

    [Fact]
    public void UsageNeverLiftsALooseMatchAboveATighterOne()
    {
        for (int context = 0; context <= CompletionRanking.MaxContext; context += 10)
        {
            Assert.True(ScoreOf("prod", "Product", context) > ScoreOf("prod", "MyProduct", CompletionRanking.MaxContext));
            Assert.True(ScoreOf("ProductList", "ProductList", context) > ScoreOf("prolist", "ProductList", CompletionRanking.MaxContext));
        }
    }

    /// <summary>
    /// The four tables the user asked about, from one real catalog. <c>BS_ProductReleaseMapping</c> has the
    /// typed letters on its initials, so the hump rule owns it; the other three only appear as an ordered
    /// subsequence and are ordered among themselves by how tightly the letters land.
    /// </summary>
    [Fact]
    public void TheFourTablesThatBprmMatchesComeBackBestFirst()
    {
        Assert.Equal(CompletionMatchKind.CamelAll, KindOf("bprm", "BS_ProductReleaseMapping"));
        Assert.Equal(CompletionMatchKind.CamelPartial, KindOf("bprm", "BS_ProductMappingPORConfig"));

        int release = ScoreOf("bprm", "BS_ProductReleaseMapping");
        int porConfig = ScoreOf("bprm", "BS_ProductMappingPORConfig");
        int hierarchy = ScoreOf("bprm", "BS_ProductHierarchyMapping");
        int specFeature = ScoreOf("bprm", "BS_SpecFeatureProcessorIdMapping");

        Assert.True(release > porConfig, "the hump match should lead");
        Assert.True(porConfig > hierarchy, "the tighter subsequence should lead");
        Assert.True(hierarchy > specFeature);
    }

    [Fact]
    public void AHumpMatchOutranksALooseSubsequence()
    {
        Assert.True(ScoreOf("bprm", "BS_ProductReleaseMapping") > ScoreOf("bprm", "BS_ProductHierarchyMapping"));
    }

    [Fact]
    public void TwoLettersOnlyReachTheListThroughTheHumpRule()
    {
        // "pt" is a subsequence of ProductList but far too loose to admit on that strength alone — the letters
        // are seven characters apart with nothing on a boundary. "PL" is admitted, and only by the hump rule,
        // which is the user's to turn off.
        Assert.False(CompletionRanking.Match("pt", "ProductList", "ProductList", camelCase: false, fuzzy: true).Matched);
        Assert.True(CompletionRanking.Match("PL", "ProductList", "ProductList", camelCase: true, fuzzy: false).Matched);
    }

    [Fact]
    public void AnUnanchoredSubsequenceIsRejected()
    {
        // "odt" is in order in ProductList (o, d, t) but starts inside it; an anchorless scan matches nearly
        // everything. (Note "ist" is no good here: it is a contiguous substring of ProductList.)
        Assert.False(CompletionRanking.Match("odt", "ProductList", "ProductList", camelCase: false, fuzzy: true).Matched);
        Assert.False(CompletionRanking.Match("odt", "BS_ProductList", "BS_ProductList", camelCase: false, fuzzy: true).Matched);
    }

    /// <summary>
    /// The warehouse report: <c>SELECT * FROM PSREF_PCG_WindChill.prolist</c> offered nothing although that
    /// database owns <c>BS_ProductList</c>. <c>prolist</c> is not a contiguous substring of it, and its first
    /// letter is the <c>P</c> that opens the second word — the same ordered subsequence that matches
    /// <c>ProductList</c> from its first character, refused only because an earlier word sat in front of it.
    /// The anchor is a word start, not the name's first character; <c>odt</c> above is still refused because
    /// its <c>o</c> opens no word.
    /// </summary>
    [Fact]
    public void ASubsequenceAnchoredOnAWordStartInsideTheNameIsAdmitted()
    {
        var qualified = CompletionRanking.Match("prolist", "dbo.BS_ProductList", "dbo.BS_ProductList BS_ProductList", camelCase: true, fuzzy: true);
        Assert.True(qualified.Matched, "prolist should match BS_ProductList after a database qualifier");
        Assert.Equal(CompletionMatchKind.Subsequence, qualified.Kind);
        Assert.Equal(3, qualified.StartIndex);
        Assert.True(CompletionRanking.Score(qualified, "prolist".Length, 0) > 0);

        // The same name without the prefix is the case that already worked; the rule has been widened, not replaced.
        Assert.Equal(CompletionMatchKind.Subsequence, KindOf("prolist", "ProductList"));

        // The second guard is unchanged: one word start and a span far wider than the typed text is still noise.
        Assert.False(CompletionRanking.Match("pst", "BS_ProductList", "BS_ProductList", camelCase: false, fuzzy: true).Matched);
    }

    [Fact]
    public void QualityIsCappedAtTheMaximumTheBandsAreCalculatedFrom()
    {
        var match = CompletionRanking.Match("Product", "Product", "Product", camelCase: true, fuzzy: true);
        int quality = CompletionRanking.Quality(match, "Product".Length);

        Assert.InRange(quality, 0, CompletionRanking.MaxQuality);
        Assert.Equal(CompletionRanking.MaxQuality, quality);
    }

    [Fact]
    public void AFilterTextMatchIsTheLastOfTheContiguousRules()
    {
        // "[Ongoing Qty]" lives in the filter text, not in the display name — the brackets are what the user
        // types for it — and a filter-text match must still sit above the loose rules.
        var bracketed = CompletionRanking.Match("[Ong", "Ongoing Qty", "[Ongoing Qty]", camelCase: false, fuzzy: false);
        Assert.Equal(CompletionMatchKind.FilterTextSubstring, bracketed.Kind);

        // The space is a word boundary, so the second word is still reachable as a word start on the name.
        Assert.Equal(CompletionMatchKind.WordStartSubstring, KindOf("Qty", "Ongoing Qty"));

        Assert.True(CompletionRanking.BaseScore(CompletionMatchKind.FilterTextSubstring)
            > CompletionRanking.BaseScore(CompletionMatchKind.CamelAll));
    }
}
using SQLExtended.IntelliSense;
using Xunit;

namespace SQLExtended.Tests;

/// <summary>
/// Covers <see cref="SqlCompletionContext.IsSubsequenceMatch"/>, which ranks the loosest tier of the
/// completion list (<c>SqlCompletionItemManager.Score</c> rank 7) when "Fuzzy matching" is on: the typed
/// characters appear in the name in order, with characters skipped between them.
///
/// <para>The case it exists for is typing a long identifier by its recognisable letters — <c>prolist</c>
/// for <c>ProductList</c> — which the other six rules all reject: it is not the name, not a prefix of it,
/// not a substring of it, and not its hump initials. Before this, the list simply dismissed, which reads as
/// "the extension does not know that table".</para>
///
/// <para>Pinned because both failure directions are silent: too strict and the typed word still dismisses
/// the list, too loose and the three guards that keep this rule from matching most of the catalogue go
/// away — a list that no longer narrows as you type looks like a matcher that works.</para>
/// </summary>
public class SubsequenceMatchTests
{
    [Theory]
    [InlineData("prolist", "ProductList")]         // the reported case: p-r-o…l-i-s-t
    [InlineData("PROLIST", "ProductList")]         // case-insensitive
    [InlineData("cstmr", "Customer")]
    [InlineData("prl", "ProductList")]             // hump initials also fit, but rank 6 owns them
    [InlineData("ordt", "OrderDetails")]           // skipped characters in the middle, span 9 of 10 allowed
    [InlineData("abc", "aXbXc")]                   // span 5, budget 3*2+2 = 8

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
    [InlineData("abc", "AxxxxxxxxBxC")]            // span 11, over the budget
    [InlineData("pr", "ProductList")]              // below the three-character floor
    [InlineData("", "ProductList")]
    [InlineData("prolist", "")]
    [InlineData("prolist", "Pro")]                 // candidate shorter than typed
    public void DoesNotMatch(string typed, string candidate)
    {
        Assert.False(SqlCompletionContext.IsSubsequenceMatch(typed, candidate));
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
    }
}
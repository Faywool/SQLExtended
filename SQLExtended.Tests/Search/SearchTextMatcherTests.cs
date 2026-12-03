using SQLExtended.Cache;
using SQLExtended.Search;
using Xunit;

namespace SQLExtended.Tests.Search;

/// <summary>
/// Pins SQL Search's "Match whole word" (issue #9) and the SQLite LIKE escaping. Both fail silently on screen:
/// a word boundary drawn in the wrong place either buries the term again or hides the hit, and an unescaped
/// <c>_</c> turned every column-name search into a wildcard.
/// </summary>
public class SearchTextMatcherTests
{
    [Theory]
    [InlineData("person")]
    [InlineData("dbo.person")]
    [InlineData("[person]")]
    [InlineData("WHERE person = 1")]
    [InlineData("SELECT * FROM PERSON")]
    [InlineData("person.name")]
    [InlineData("(person)")]
    public void WholeWord_FindsTheTermStandingAlone(string text) => Assert.True(SearchTextMatcher.Contains(text, "person", wholeWord: true));

    /// <summary>
    /// Identifier characters are word characters, so <c>@person</c>, <c>#person</c> and <c>person_id</c> are
    /// different names, not the column <c>person</c>.
    /// </summary>
    [Theory]
    [InlineData("personal")]
    [InlineData("personification")]
    [InlineData("PersonAddress")]
    [InlineData("vPerson")]
    [InlineData("person_id")]
    [InlineData("@person")]
    [InlineData("#person")]
    [InlineData("person$")]
    [InlineData("person2")]
    public void WholeWord_SkipsTheTermInsideALongerName(string text) => Assert.False(SearchTextMatcher.Contains(text, "person", wholeWord: true));

    [Fact]
    public void WholeWord_KeepsLookingPastAPartialMatch()
    {
        Assert.Equal(13, SearchTextMatcher.IndexOf("personal and person", "person", 0, wholeWord: true));
        Assert.Equal(13, SearchTextMatcher.IndexOf("personal and person", "person", 1, wholeWord: true));
    }

    /// <summary>A term that starts or ends with a non-word character is already its own edge on that side.</summary>
    [Theory]
    [InlineData("[person]", "SELECT [person].id")]
    [InlineData("@id", "WHERE x=@id")]
    [InlineData("dbo.person", "FROM dbo.person p")]
    [InlineData(".person", "dbo.person")]
    public void WholeWord_OnlyChecksTheSidesWhereTheTermIsAWord(string term, string text) => Assert.True(SearchTextMatcher.Contains(text, term, wholeWord: true));

    [Fact]
    public void WholeWord_StillChecksTheWordSideOfAMixedTerm()
    {
        Assert.False(SearchTextMatcher.Contains("dbo.personal", "dbo.person", wholeWord: true));
        Assert.False(SearchTextMatcher.Contains("x=@identity", "@id", wholeWord: true));
    }

    [Fact]
    public void Substring_IsUnchangedWithTheBoxOff()
    {
        Assert.True(SearchTextMatcher.Contains("PersonAddress", "person", wholeWord: false));
        Assert.Equal(-1, SearchTextMatcher.IndexOf(null, "person", 0, wholeWord: false));
        Assert.Equal(-1, SearchTextMatcher.IndexOf("person", "", 0, wholeWord: false));
    }

    [Fact]
    public void WholeWord_DoesNotRunOffTheEnd()
    {
        Assert.Equal(-1, SearchTextMatcher.IndexOf("personX", "person", 0, wholeWord: true));
        Assert.Equal(-1, SearchTextMatcher.IndexOf("per", "person", 0, wholeWord: true));
        Assert.Equal(-1, SearchTextMatcher.IndexOf("person", "person", 6, wholeWord: true));
    }

    /// <summary>
    /// SQLite's LIKE treats <c>%</c> and <c>_</c> as wildcards; the query declares <c>ESCAPE '\'</c>. It has no
    /// <c>[…]</c> class, so unlike the msdb pattern a bracket passes through as itself.
    /// </summary>
    [Theory]
    [InlineData("person", "%person%")]
    [InlineData("person_id", @"%person\_id%")]
    [InlineData("50%", @"%50\%%")]
    [InlineData(@"C:\Data", @"%C:\\Data%")]
    [InlineData("[dbo]", "%[dbo]%")]
    public void SqliteLikePattern_EscapesItsWildcards(string term, string expected) => Assert.Equal(expected, SearchTextMatcher.BuildSqliteLikePattern(term));

    private static JobStepMatch Step(string command, string stepName = "Load", string jobName = "Nightly") =>
        new() { Command = command, StepName = stepName, JobName = jobName };

    /// <summary>
    /// Under whole word the server only matched substrings, so Classify is the match: a step with no whole-word
    /// hit in any field is rejected, not kept with the generic label the substring search gives it.
    /// </summary>
    [Fact]
    public void JobStep_WholeWord_RejectsASubstringOnlyRow()
    {
        Assert.False(JobStepSearchService.Classify(Step("EXEC dbo.usp_LoadPersonal;"), "person", wholeWord: true));
        Assert.True(JobStepSearchService.Classify(Step("EXEC dbo.usp_LoadPersonal;"), "person"));
    }

    [Fact]
    public void JobStep_WholeWord_SnippetsTheWholeWordHitNotTheFirstSubstring()
    {
        var step = Step("UPDATE dbo.personal SET x = 1; DELETE dbo.person WHERE id = 2;");
        Assert.True(JobStepSearchService.Classify(step, "person", wholeWord: true));

        Assert.Equal("Command", step.MatchedIn);
        Assert.Contains("DELETE dbo.person", step.Snippet);
    }

    [Fact]
    public void JobStep_WholeWord_FallsBackToTheNames()
    {
        var step = Step("EXEC dbo.usp_personal;", stepName: "Step one", jobName: "Person load");
        Assert.True(JobStepSearchService.Classify(step, "person", wholeWord: true));
        Assert.Equal("JobName", step.MatchedIn);
    }

    /// <summary>
    /// The wildcard box is off by default: with it off a <c>*</c> is just a character, and with it on the same
    /// term spans a run. Everything else about the match — the word boundaries included — is unchanged.
    /// </summary>
    [Fact]
    public void Wildcard_IsOffByDefaultSoItsCharactersAreLiteral()
    {
        Assert.True(SearchTextMatcher.Matches("PersonAddress", "person", wholeWord: false, wildcard: false));
        Assert.False(SearchTextMatcher.Matches("PersonAddress", "person*", wholeWord: false, wildcard: false));
        Assert.True(SearchTextMatcher.Matches("PersonAddress", "person*", wholeWord: false, wildcard: true));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.person", "dbo.*n")]
    [InlineData("dbo.person", "dbo.p%n")]
    [InlineData("UPDATE x SET y = 1; DELETE dbo.person", "d*person")]
    public void Wildcard_StarAndPercentSpanAnyRun(string text, string term) => Assert.True(SearchTextMatcher.Matches(text, term, wholeWord: false, wildcard: true));

    [Theory]
    [InlineData("col1", "col?")]
    [InlineData("colx1", "col_1")]
    [InlineData("dbo.person", "dbo?person")]
    [InlineData("axb", "a?b")]
    public void Wildcard_QuestionAndUnderscoreSpanOneCharacter(string text, string term) => Assert.True(SearchTextMatcher.Matches(text, term, wholeWord: false, wildcard: true));

    [Theory]
    [InlineData("ab", "a?b")]
    [InlineData("axb", "a.b")]
    [InlineData("person", "person?")]
    [InlineData("axb", "a[bc]b")]
    public void Wildcard_QuestionIsOneCharacterAndOtherCharactersStayLiteral(string text, string term) => Assert.False(SearchTextMatcher.Matches(text, term, wholeWord: false, wildcard: true));

    [Fact]
    public void Wildcard_SpansNewlinesInADefinition() => Assert.True(SearchTextMatcher.Matches("CREATE VIEW v AS\nSELECT 1;", "VIEW*SELECT", wholeWord: false, wildcard: true));

    /// <summary>
    /// Only the edges of the pattern that are literal word characters draw a boundary; an edge that is a wildcard
    /// has nothing to bound.
    /// </summary>
    [Fact]
    public void Wildcard_WholeWordBoundsOnlyTheLiteralEdges()
    {
        Assert.True(SearchTextMatcher.Matches("dbo.person p", "*person", wholeWord: true, wildcard: true));
        Assert.True(SearchTextMatcher.Matches("xperson;", "*person", wholeWord: true, wildcard: true));
        // A wildcard on the left draws no boundary, so any prefix is fine; a literal left edge still does.
        Assert.True(SearchTextMatcher.Matches("xperson_id", "*person*", wholeWord: true, wildcard: true));
        Assert.False(SearchTextMatcher.Matches("xperson", "person*", wholeWord: true, wildcard: true));
        Assert.False(SearchTextMatcher.Matches("xperson_id", "*person", wholeWord: true, wildcard: true));
    }

    /// <summary>A pattern the matcher cannot compile returns no match rather than throwing out of a search.</summary>
    [Fact]
    public void Wildcard_NeverThrowsOnOddPatterns()
    {
        Assert.False(SearchTextMatcher.Matches("abc", "[", wholeWord: false, wildcard: true));
        Assert.False(SearchTextMatcher.Matches("abc", @"\", wholeWord: false, wildcard: true));
        Assert.True(SearchTextMatcher.Matches("abc", "*", wholeWord: true, wildcard: true));
        Assert.Equal(-1, SearchTextMatcher.IndexOf(null, "*", 0, wholeWord: false, wildcard: true));
        Assert.Equal(-1, SearchTextMatcher.IndexOf("abc", "", 0, wholeWord: false, wildcard: true));
    }

    /// <summary>
    /// The LIKE pattern for a wildcard search translates <c>*</c> and <c>?</c> and then puts a <c>%</c> around the
    /// result, so a user-typed <c>%</c> or <c>_</c> deliberately stays a wildcard.
    /// </summary>
    [Theory]
    [InlineData("person", "%person%")]
    [InlineData("per*on", "%per%on%")]
    [InlineData("per?on", "%per_on%")]
    [InlineData("50%", "%50%%")]
    [InlineData("person_id", "%person_id%")]
    [InlineData(@"C:\Data", @"%C:\\Data%")]
    [InlineData("[dbo]", "%[dbo]%")]
    public void BuildWildcardLikePattern_TranslatesTheWildcards(string term, string expected) =>
        Assert.Equal(expected, SearchTextMatcher.BuildWildcardLikePattern(term));

    [Fact]
    public void JobStep_Wildcard_TranslatesItsLikePatternAndClassifiesOnTheClient()
    {
        Assert.Equal("%per%on%", JobStepSearchService.BuildLikePattern("per*on", wildcard: true));

        var step = Step("EXEC dbo.person_load;");
        Assert.True(JobStepSearchService.Classify(step, "per*", wildcard: true));
        Assert.Equal("Command", step.MatchedIn);

        // Under whole word the wildcard still has to land on a word start, so Classify drops the substring row.
        Assert.False(JobStepSearchService.Classify(Step("EXEC dbo.usp_Personal;"), "person*", wholeWord: true, wildcard: true));
        Assert.True(JobStepSearchService.Classify(Step("EXEC dbo.Person_Load;"), "person*", wholeWord: true, wildcard: true));
    }
}

using System;
using System.Linq;
using SQLExtended.IntelliSense;
using Xunit;

namespace SQLExtended.Tests.IntelliSense;

/// <summary>
/// Pins the alias band (issue: typing <c>pim</c> after <c>ON PL.Id = </c> buried <c>PIM</c> under its own
/// columns). An alias the current statement declares outranks every kind of match, is offered only in the
/// positions where an alias is a valid thing to type, and still has to have really matched — the two loose
/// guards apply to it exactly as they do to any other item.
/// </summary>
public class AliasCompletionTests
{
    // The query from the report: the alias is typed out in full, after a comparison.
    private const string AfterOnEquals =
        "SELECT *\r\nFROM dbo.ProductList AS PL\r\nINNER JOIN dbo.ProductImages AS PIM\r\n\tON PL.Id = pim";

    // The same statement, complete, so a cursor placed after FROM still has the rest of it to parse.
    private const string CompleteStatement =
        "SELECT *\r\nFROM dbo.ProductList AS PL\r\nINNER JOIN dbo.ProductImages AS PIM\r\n\tON PL.Id = PIM.Id";

    [Fact]
    public void AnAliasRanksAboveAnExactlyTypedTableName()
    {
        int alias = ScoreOf("pim", "PIM", isAlias: true);
        int exactTableName = ScoreOf("pim", "PIM");
        int qualifiedColumn = ScoreOf("pim", "PIM.Id");
        int prefixedColumn = ScoreOf("pim", "PIM.ProductId");

        Assert.True(alias > exactTableName, $"{alias} should beat the exact table name's {exactTableName}");
        Assert.True(alias > qualifiedColumn, $"{alias} should beat {qualifiedColumn} for PIM.Id");
        Assert.True(alias > prefixedColumn, $"{alias} should beat {prefixedColumn} for PIM.ProductId");
    }

    [Fact]
    public void TheAliasIsTheFirstItemForPim()
    {
        // What the column-position list holds for this statement: the table's columns, the table itself, and
        // the alias item the source now adds.
        var candidates = new[]
        {
            ("PIM.Id", false), ("PIM.Name", false), ("PL.Id", false), ("ProductImages", false), ("PIM", true),
        };

        var ordered = candidates
            .Select(c => (Name: c.Item1, Score: ScoreFor("pim", c.Item1, c.Item2)))
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.Equal("PIM", ordered[0].Name);
        Assert.True(ordered[0].Score >= CompletionRanking.AliasScore);
    }

    [Fact]
    public void NothingButAnotherAliasOutranksTheAliasBand()
    {
        // The weakest alias the guards let through: three typed characters that are only a subsequence, and
        // no usage history.
        int weakestAlias = ScoreOf("pri", "ProductImages", isAlias: true);

        // The strongest anything-else: typed in full, with a full usage history behind it.
        int strongestName = ScoreOf("ProductImages", "ProductImages", context: CompletionRanking.MaxContext);

        Assert.True(weakestAlias > strongestName, $"{weakestAlias} should beat {strongestName}");
        Assert.True(
            CompletionRanking.AliasScore > CompletionRanking.ExactScore + CompletionRanking.MaxQuality + CompletionRanking.MaxContext,
            "the alias band's base has to stay above every other band's base plus quality and context");
    }

    [Fact]
    public void TwoAliasesAreOrderedByHowWellTheyMatch()
    {
        // Inside the band the ordinary rules still apply: this is what "the alias band loses to nothing but
        // itself" means in practice.
        Assert.True(ScoreOf("pim", "PIM", isAlias: true) > ScoreOf("pim", "ProductImages", isAlias: true));
    }

    [Fact]
    public void ATwoCharacterLooseSequenceNeverReachesTheAliasBand()
    {
        // pm is a subsequence of PIM, but two characters is not a claim (CompletionRanking's guard) …
        Assert.False(Match("pm", "PIM").Matched);
        Assert.Equal(-1, ScoreFor("pm", "PIM", isAlias: true));

        // … and three characters that do not open the name are refused too.
        Assert.False(Match("imp", "PIM").Matched);
        Assert.Equal(-1, ScoreFor("imp", "PIM", isAlias: true));

        // What is typed for a real alias is a prefix or the whole name, and both are admitted.
        Assert.Equal(CompletionRanking.PrefixScore, CompletionRanking.BaseScore(Match("PI", "PIM").Kind));
        Assert.True(ScoreFor("PI", "PIM", isAlias: true) >= CompletionRanking.AliasScore);
        Assert.True(ScoreFor("pim", "PIM", isAlias: true) >= CompletionRanking.AliasScore);

        // A three-character subsequence is admitted, which is the boundary the guard draws.
        Assert.True(Match("pri", "ProductImages").Matched);
    }

    [Fact]
    public void TheAliasesOfTheStatementAreInScopeAfterOnEquals()
    {
        var analysis = SqlContextAnalyzer.Analyze(AfterOnEquals, AfterOnEquals.Length);
        Assert.Equal(SqlContextAnalyzer.CompletionType.ColumnInContext, analysis.Type);

        var tables = AliasResolver.Resolve(analysis.StatementText);
        var aliases = AliasCompletion.InScope(analysis, tables);

        Assert.Equal(new[] { "PL", "PIM" }, aliases.Select(a => a.Alias).ToArray());

        // The suffix the item shows names the table the alias stands for.
        Assert.Equal("ProductImages", aliases[1].Table);
    }

    [Fact]
    public void TheSameAliasesAreNotOfferedInAFromPosition()
    {
        int afterFrom = CompleteStatement.IndexOf("FROM ", StringComparison.Ordinal) + "FROM ".Length;
        var analysis = SqlContextAnalyzer.Analyze(CompleteStatement, afterFrom);
        Assert.Equal(SqlContextAnalyzer.CompletionType.TableName, analysis.Type);

        // Both aliases are still in scope for the statement — it is the position, not an empty parse, that
        // keeps them out: an alias item there would insert "FROM PL".
        var tables = AliasResolver.Resolve(analysis.StatementText);
        Assert.Contains(tables, t => string.Equals(t.Alias, "PIM", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(AliasCompletion.InScope(analysis, tables));
    }

    [Fact]
    public void AStatementWithoutAliasesOffersNone()
    {
        const string sql = "SELECT * FROM dbo.ProductList WHERE ";
        var analysis = SqlContextAnalyzer.Analyze(sql, sql.Length);
        Assert.Equal(SqlContextAnalyzer.CompletionType.ColumnInContext, analysis.Type);

        var tables = AliasResolver.Resolve(analysis.StatementText);
        Assert.NotEmpty(tables);
        Assert.Empty(AliasCompletion.InScope(analysis, tables));
    }

    [Fact]
    public void ADuplicatedAliasIsOfferedOnce()
    {
        const string sql = "SELECT * FROM dbo.A AS x JOIN dbo.B AS x ON ";
        var analysis = SqlContextAnalyzer.Analyze(sql, sql.Length);
        Assert.Equal(SqlContextAnalyzer.CompletionType.JoinOnCondition, analysis.Type);

        var tables = AliasResolver.Resolve(analysis.StatementText);
        Assert.Single(AliasCompletion.InScope(analysis, tables), a => string.Equals(a.Alias, "x", StringComparison.OrdinalIgnoreCase));
    }

    private static CompletionMatch Match(string typed, string display)
        => CompletionRanking.Match(typed, display, display, camelCase: true, fuzzy: true);

    /// <summary>The score of an item whose name is <paramref name="display"/>, asserting that it matched.</summary>
    private static int ScoreOf(string typed, string display, bool isAlias = false, int context = 0)
    {
        var match = Match(typed, display);
        Assert.True(match.Matched, $"'{typed}' should match '{display}'");
        return CompletionRanking.Score(match, typed.Length, context, isAlias);
    }

    /// <summary>The score, or -1 when nothing matched — for the cases that must be refused.</summary>
    private static int ScoreFor(string typed, string display, bool isAlias = false, int context = 0)
        => CompletionRanking.Score(Match(typed, display), typed.Length, context, isAlias);
}
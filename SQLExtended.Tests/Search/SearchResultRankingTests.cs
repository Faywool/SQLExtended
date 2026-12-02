using System.Collections.Generic;
using System.Linq;
using SQLExtended.Cache.Models;
using SQLExtended.Search;
using Xunit;

namespace SQLExtended.Tests.Search;

/// <summary>
/// <see cref="SearchResultRanking"/> decides two things the list is read for and that no rendered row shows:
/// which object comes first, and which several hits are one object. Both are silent when wrong — a table
/// listed four times and an object listed below a weaker match both read as "this is what the search found".
/// </summary>
public class SearchResultRankingTests
{
    private static SearchResult ObjectNameHit(string schema, string name, string type = "U") => new()
    {
        SchemaName = schema,
        ObjectName = name,
        ObjectType = type,
        MatchLocation = "ObjectName"
    };

    private static SearchResult ColumnHit(string schema, string table, string column, string parentType = "U") => new()
    {
        SchemaName = schema,
        ObjectName = table,
        ObjectType = "Column",
        MatchLocation = "ColumnName",
        MatchDetail = column,
        ParentObjectType = parentType
    };

    private static SearchResult DefinitionHit(string schema, string name, string snippet, string type = "P") => new()
    {
        SchemaName = schema,
        ObjectName = name,
        ObjectType = type,
        MatchLocation = "Definition",
        MatchDetail = snippet
    };

    /// <summary>
    /// The database order the caller passes in is the database's position in the selection, not the hit's
    /// position in the list — every hit from one database carries the same value. Deriving it from the row
    /// index instead would make every hit its own "database" as far as the ordering is concerned.
    /// </summary>
    private static List<(string Database, int DatabaseOrder, SearchResult Result)> Hits(params (string Db, SearchResult Hit)[] hits)
    {
        var orderOf = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
        var rows = new List<(string Database, int DatabaseOrder, SearchResult Result)>(hits.Length);
        foreach (var (database, hit) in hits)
        {
            if (!orderOf.TryGetValue(database, out int order))
            {
                order = orderOf.Count;
                orderOf[database] = order;
            }

            rows.Add((database, order, hit));
        }

        return rows;
    }

    [Fact]
    public void ADatabaseIsNotCollapsedWithASameNamedObjectInAnother()
    {
        var groups = SearchResultRanking.Group("orders", false, Hits(
            ("Sales", ObjectNameHit("dbo", "orders")),
            ("Archive", ObjectNameHit("dbo", "orders"))));

        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { "Sales", "Archive" }, groups.Select(g => g.DatabaseName));
    }

    [Fact]
    public void SeveralHitsOnOneObjectAreOneRowWithTheHitsRanked()
    {
        var groups = SearchResultRanking.Group("customer_id", false, Hits(
            ("Sales", ColumnHit("dbo", "orders", "customer_id_old")),
            ("Sales", ColumnHit("dbo", "orders", "customer_id"))));

        var group = Assert.Single(groups);
        Assert.Equal(2, group.HitCount);
        Assert.Equal("customer_id", group.Best.MatchDetail);
        Assert.Equal("customer_id", group.Hits[0].MatchDetail);
    }

    [Fact]
    public void AnExactObjectNameOutranksAColumnOfTheSameName()
    {
        var groups = SearchResultRanking.Group("orders", false, Hits(
            ("Sales", ColumnHit("dbo", "order_lines", "orders")),
            ("Sales", ObjectNameHit("dbo", "orders"))));

        Assert.Equal(2, groups.Count);
        Assert.Equal("orders", groups[0].ObjectName);
        Assert.Equal("order_lines", groups[1].ObjectName);
    }

    [Fact]
    public void AnObjectNameHitOutranksABodyHitOnTheSameTerm()
    {
        var groups = SearchResultRanking.Group("orders", false, Hits(
            ("Sales", DefinitionHit("dbo", "usp_GetOrders", "FROM dbo.orders")),
            ("Sales", ObjectNameHit("dbo", "vOrders", "V"))));

        Assert.Equal("vOrders", groups[0].ObjectName);
    }

    [Fact]
    public void EquallyGoodHitsKeepTheDatabaseSelectionOrder()
    {
        var groups = SearchResultRanking.Group("orders", false, Hits(
            ("Zeta", ObjectNameHit("dbo", "orders_archive")),
            ("Alpha", ObjectNameHit("dbo", "orders_history")),
            ("Zeta", ObjectNameHit("dbo", "orders_staging"))));

        Assert.Equal(new[] { "Zeta", "Zeta", "Alpha" }, groups.Select(g => g.DatabaseName));
        Assert.Equal(new[] { "orders_archive", "orders_staging" }, groups.Where(g => g.DatabaseName == "Zeta").Select(g => g.ObjectName));
    }

    [Fact]
    public void WithinATieTheTypeDecidesTableThenViewThenProcedure()
    {
        var groups = SearchResultRanking.Group("orders", false, Hits(
            ("Sales", ObjectNameHit("dbo", "usp_orders", "P")),
            ("Sales", ObjectNameHit("dbo", "v_orders", "V")),
            ("Sales", ObjectNameHit("dbo", "t_orders", "U"))));

        Assert.Equal(new[] { "t_orders", "v_orders", "usp_orders" }, groups.Select(g => g.ObjectName));
    }

    [Fact]
    public void AColumnRowReportsTheParentTypeSoItCanBeRevealed()
    {
        var groups = SearchResultRanking.Group("customer_id", false, Hits(
            ("Sales", ColumnHit("dbo", "vCustomers", "customer_id", "V"))));

        var group = Assert.Single(groups);
        Assert.Equal("V", group.EffectiveType);
        Assert.True(group.IsColumnMatch);
    }

    [Fact]
    public void AnObjectNameRowKeepsItsOwnType()
    {
        var groups = SearchResultRanking.Group("orders", false, Hits(
            ("Sales", ObjectNameHit("dbo", "orders", "V"))));

        Assert.Equal("V", Assert.Single(groups).EffectiveType);
    }

    [Fact]
    public void ASchemaDifferenceIsADifferentObject()
    {
        var groups = SearchResultRanking.Group("orders", false, Hits(
            ("Sales", ObjectNameHit("dbo", "orders")),
            ("Sales", ObjectNameHit("staging", "orders"))));

        Assert.Equal(2, groups.Count);
    }

    [Fact]
    public void NoHitsMeansNoRows()
    {
        Assert.Empty(SearchResultRanking.Group("orders", false, new List<(string, int, SearchResult)>()));
    }

    [Theory]
    [InlineData("orders", "orders", SearchResultRanking.ExactScore)]
    [InlineData("orders", "orders_archive", SearchResultRanking.PrefixScore)]
    [InlineData("orders", "v_orders", SearchResultRanking.ContainsScore)]
    [InlineData("orders", "FROM dbo.Orders WHERE x = 1", SearchResultRanking.ContainsScore)]
    public void ScoreDescribesHowWellTheTermMatches(string term, string text, int expected)
    {
        Assert.Equal(expected, SearchResultRanking.Score(term, text, false));
    }

    [Fact]
    public void ScoreIsZeroForAMissingSide()
    {
        Assert.Equal(0, SearchResultRanking.Score("", "orders", false));
        Assert.Equal(0, SearchResultRanking.Score("orders", "", false));
    }

    [Theory]
    [InlineData("ObjectName", true)]
    [InlineData("oBjEcTnAmE", true)]
    [InlineData("ColumnName", false)]
    [InlineData("Definition", false)]
    [InlineData(null, false)]
    public void ALocationIsRankedByNameThenColumnThenBody(string location, bool outranksColumn)
    {
        int weight = SearchResultRanking.LocationWeight(location);
        Assert.Equal(outranksColumn, weight > SearchResultRanking.LocationWeight("ColumnName"));
    }

    [Fact]
    public void TheMatchIsScoredOnTheNameNotOnTheSnippet()
    {
        // A definition snippet carrying the term mid-sentence must not outrank an exact column name.
        var groups = SearchResultRanking.Group("customer", false, Hits(
            ("Sales", DefinitionHit("dbo", "usp_Load", "JOIN dbo.customer c ON 1 = 1")),
            ("Sales", ColumnHit("dbo", "orders", "customer"))));

        Assert.Equal("orders", groups[0].ObjectName);
    }
}
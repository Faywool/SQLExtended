using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLExtended.Cache;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLExtended.Tests.Cache;

/// <summary>
/// Pins the four reads that answer a cross-database keystroke before the database is cached.
///
/// <para>They are worth pinning for the reason <c>CrossDatabaseLookup</c> exists: it catches the exception and
/// returns nothing, so a statement that does not parse, or one that filters differently from
/// <c>SchemaCacheLoader</c>, produces an empty list that is indistinguishable on screen from a schema with no
/// tables — the very failure the feature is about. Each statement is one result set, read in one pass, so a
/// second statement added by mistake would shift the columns onto the objects.</para>
///
/// <para>Parsing cannot tell whether a column exists on a given release. Nothing here has been run against a
/// live instance.</para>
/// </summary>
public class CrossDatabaseSqlTests
{
    [Theory]
    [InlineData(nameof(CrossDatabaseSql.Schemas))]
    [InlineData(nameof(CrossDatabaseSql.Objects))]
    [InlineData(nameof(CrossDatabaseSql.DatabaseObjects))]
    [InlineData(nameof(CrossDatabaseSql.Columns))]
    public void EveryStatement_ParsesAsOneSelect(string name)
    {
        string sql = Sql(name);

        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out IList<ParseError> errors);

        Assert.True(errors.Count == 0,
            $"{name} does not parse: " + string.Join("; ", errors.Select(e => $"line {e.Line}: {e.Message}")));

        var script = Assert.IsType<TSqlScript>(fragment);
        var statements = script.Batches.SelectMany(b => b.Statements).ToList();
        Assert.Single(statements);
        Assert.IsType<SelectStatement>(statements[0]);
    }

    /// <summary>
    /// The complement of the system catalog read, and the same filter <c>SchemaCacheLoader.LoadObjects</c>
    /// applies. Dropping it would offer system objects in the user-object list, and flipping it to 1 would make
    /// the list empty — both silent.
    /// </summary>
    [Theory]
    [InlineData(nameof(CrossDatabaseSql.Schemas))]
    [InlineData(nameof(CrossDatabaseSql.Objects))]
    [InlineData(nameof(CrossDatabaseSql.DatabaseObjects))]
    [InlineData(nameof(CrossDatabaseSql.Columns))]
    public void EveryStatement_ReadsUserObjectsOnly(string name)
    {
        string sql = Sql(name);
        Assert.Contains("is_ms_shipped = 0", sql);
        Assert.DoesNotContain("is_ms_shipped = 1", sql);
        Assert.DoesNotContain("sys.all_objects", sql);
    }

    /// <summary>
    /// A schema that owns only a view or a synonym still owns something the list should offer, so the "does this
    /// schema have anything in it" test must run over <c>sys.objects</c>. Over <c>sys.tables</c> it would hide
    /// exactly those schemas, and the list would be short without ever saying so.
    /// </summary>
    [Fact]
    public void Schemas_KeepsSchemasThatOwnOnlyViewsOrSynonyms()
    {
        string sql = CrossDatabaseSql.Schemas;
        Assert.Contains("EXISTS", sql);
        Assert.Contains("sys.objects", sql);
        Assert.DoesNotContain("sys.tables", sql);
        Assert.DoesNotContain("sys.views", sql);
    }

    /// <summary>
    /// The object list is the one that is completed after <c>OtherDb.dbo.</c>, so it must be scoped to the typed
    /// schema and must include the types the list can offer. <c>sys.tables</c> + <c>sys.views</c> instead of
    /// <c>sys.objects</c> would drop every synonym, which is a table list missing names rather than an error.
    /// </summary>
    [Fact]
    public void Objects_IsScopedToOneSchemaAndOffersTablesViewsAndSynonyms()
    {
        string sql = CrossDatabaseSql.Objects;
        Assert.Contains("sys.objects", sql);
        Assert.Contains("@schema", sql);
        Assert.Contains("'U'", sql);
        Assert.Contains("'V'", sql);
        Assert.Contains("'SN'", sql);
        Assert.DoesNotContain("sys.tables", sql);
        Assert.DoesNotContain("sys.views", sql);
    }

    /// <summary>
    /// The all-schema object list is what <c>OtherDb.</c> completes, where no schema has been typed. It must not
    /// carry the <c>@schema</c> predicate of <see cref="CrossDatabaseSql.Objects"/>: restricting the bare-database
    /// form to <c>dbo</c> is exactly the bug this statement exists to fix, and a table outside <c>dbo</c> then
    /// vanishes from a list that looks complete. It still offers the same types, so a synonym does not disappear
    /// on the way from <c>OtherDb.dbo.</c> to <c>OtherDb.</c>, and it orders by schema so the caller can put
    /// <c>dbo</c> first without losing the rest.
    /// </summary>
    [Fact]
    public void DatabaseObjects_SpansEverySchemaAndOffersTablesViewsAndSynonyms()
    {
        string sql = CrossDatabaseSql.DatabaseObjects;
        Assert.Contains("sys.objects", sql);
        Assert.Contains("JOIN sys.schemas", sql);
        Assert.DoesNotContain("@schema", sql);
        Assert.Contains("'U'", sql);
        Assert.Contains("'V'", sql);
        Assert.Contains("'SN'", sql);
        Assert.Contains("ORDER BY s.name", sql);
        Assert.DoesNotContain("sys.tables", sql);
        Assert.DoesNotContain("sys.views", sql);
    }

    /// <summary>
    /// The columns are read for one table only. Without the <c>@table</c> predicate this answers with the whole
    /// schema's columns — a list of every column of every table, which is worse than an empty one because it
    /// looks populated. <c>sys.types</c> is joined on <c>user_type_id</c> so an alias type reports its own name.
    /// </summary>
    [Fact]
    public void Columns_IsScopedToOneTableAndFormatsTheTypeFromSysTypes()
    {
        string sql = CrossDatabaseSql.Columns;
        Assert.Contains("sys.columns", sql);
        Assert.Contains("JOIN sys.objects", sql);
        Assert.Contains("sys.types", sql);
        Assert.Contains("user_type_id", sql);
        Assert.Contains("@schema", sql);
        Assert.Contains("@table", sql);
        Assert.Contains("default_constraints", sql);
    }

    private static string Sql(string name) => name switch
    {
        nameof(CrossDatabaseSql.Schemas) => CrossDatabaseSql.Schemas,
        nameof(CrossDatabaseSql.Objects) => CrossDatabaseSql.Objects,
        nameof(CrossDatabaseSql.DatabaseObjects) => CrossDatabaseSql.DatabaseObjects,
        _ => CrossDatabaseSql.Columns
    };
}
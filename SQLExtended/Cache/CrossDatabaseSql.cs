namespace SQLExtended.Cache;

/// <summary>
/// The narrowly scoped reads behind <see cref="CrossDatabaseLookup"/>, in their own file — free of
/// SqlClient — so the test project can link and parse them (<c>SQLExtended.Tests/Cache/CrossDatabaseSqlTests.cs</c>),
/// the same split <c>SystemCatalogSql</c> and <c>LinkedServerSql</c> are here for.
///
/// <para>They exist because a cross-database reference (<c>SELECT * FROM OtherDb.dbo.Orders</c>) used to answer
/// with an empty list until the whole of OtherDb had been loaded: <c>SchemaCache.LoadDatabaseAsync</c> reads every
/// object, column, index and foreign key in the database, which on a real database takes seconds, and the
/// keystroke that started it got nothing. Each statement here is scoped to one database, one schema or one table
/// so it can answer that keystroke instead of waiting.</para>
///
/// <para>Every failure mode is silent: the caller catches the exception and offers nothing, which on screen is
/// indistinguishable from a schema that really has no tables, so the things worth pinning are the ones a reader
/// cannot check by looking — that each statement parses, that it is one result set, and that it filters the same
/// way the cache loader does.</para>
/// </summary>
internal static class CrossDatabaseSql
{
    /// <summary>
    /// One row per schema that owns at least one user object. <c>sys.schemas</c> alone cannot be used: it lists
    /// <c>db_owner</c>, <c>guest</c>, the fixed role schemas and every schema that has been emptied, and a list of
    /// schemas nobody can put a table in is worse than no list at all. The EXISTS over <c>sys.objects</c> is what
    /// keeps only the schemas that will actually have something behind them.
    /// </summary>
    public const string Schemas = @"
        SELECT s.name AS schema_name
        FROM sys.schemas s
        WHERE EXISTS (SELECT 1 FROM sys.objects o WHERE o.schema_id = s.schema_id AND o.is_ms_shipped = 0)
        ORDER BY s.name;";

    /// <summary>
    /// The user tables, views and synonyms of one schema. Types match what the completion list can offer (U, V,
    /// and SN, whose target is checked by the caller): a synonym is only useful where its target would be, and
    /// its target is not read here — the item says so rather than the list dropping it.
    ///
    /// <para><c>is_ms_shipped = 0</c> is the same filter <c>SchemaCacheLoader.LoadObjects</c> applies, so a
    /// database that later finishes loading does not gain a different set of objects than this pass showed.</para>
    ///
    /// <para>The row count is the correlation for one table, not the full group-by over <c>sys.partitions</c> the
    /// loader runs, because this statement only ever wants one table's rows.</para>
    /// </summary>
    public const string Objects = @"
        SELECT s.name AS schema_name, o.name AS object_name, o.type,
               (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id IN (0, 1)) AS row_count
        FROM sys.objects o
        JOIN sys.schemas s ON o.schema_id = s.schema_id
        WHERE o.is_ms_shipped = 0
          AND s.name = @schema
          AND o.type IN ('U', 'V', 'SN')
        ORDER BY o.name;";

    /// <summary>
    /// Every user table, view and synonym in the database, across every schema, in one read. This is what
    /// <c>OtherDb.</c> completes: a qualifier alone carries no schema, so the list must not be narrowed to
    /// <c>dbo</c> — a table living in <c>Final</c>, <c>Product</c> or any other schema is just as much a name the
    /// user may type after the database. Reading one schema at a time would cost a query per schema and still
    /// need to be merged; this is the same result set as <see cref="Objects"/> without the schema predicate.
    ///
    /// <para>Types and <c>is_ms_shipped</c> match <see cref="Objects"/> and <c>SchemaCacheLoader.LoadObjects</c>,
    /// so a name listed here does not change partner when the database finishes loading. The row count is the
    /// same partitioned correlation; the extra column here is the schema name itself, which the caller uses to
    /// qualify a non-<c>dbo</c> object in the inserted text.</para>
    /// </summary>
    public const string DatabaseObjects = @"
        SELECT s.name AS schema_name, o.name AS object_name, o.type,
               (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id IN (0, 1)) AS row_count
        FROM sys.objects o
        JOIN sys.schemas s ON o.schema_id = s.schema_id
        WHERE o.is_ms_shipped = 0
          AND o.type IN ('U', 'V', 'SN')
        ORDER BY s.name, o.name;";

    /// <summary>
    /// The columns of one table or view, shaped exactly as <c>CachedColumn</c> expects: ordinal, formatted type,
    /// nullability, identity, computed, and the default constraint's text. <c>sys.types</c> is joined on
    /// <c>user_type_id</c> so an alias type reports its own name, as the loader does.
    ///
    /// <para>No primary or foreign key flags: reading those costs two more statements (indexes, foreign keys), and
    /// the flag is a parenthetical on the item. The load that was just started fills them in for the next
    /// completion.</para>
    /// </summary>
    public const string Columns = @"
        SELECT c.name AS column_name, c.column_id, t.name AS type_name,
               c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed,
               dc.definition AS default_definition
        FROM sys.columns c
        JOIN sys.objects o ON c.object_id = o.object_id
        JOIN sys.schemas s ON o.schema_id = s.schema_id
        JOIN sys.types t ON c.user_type_id = t.user_type_id
        LEFT JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
        WHERE o.is_ms_shipped = 0
          AND o.type IN ('U', 'V')
          AND s.name = @schema
          AND o.name = @table
        ORDER BY c.column_id;";
}
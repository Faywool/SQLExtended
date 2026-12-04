# Schema viewer: the Summary tab and the complete script

`SchemaDetails/TableDetailsService.cs` reads one table's columns, keys and indexes for the **Summary** tab of
the Schema Viewer; `TableScriptService.cs` replaces the hand-built `CREATE TABLE` with SMO's complete script.
Both answer the same question — "what is actually in this table" — and both exist because the older,
hand-built answer was good enough to read and not good enough to rely on.

## Why the script is SMO's

`SchemaQueryService` has a hand-built `CREATE TABLE` (columns, primary key, indexes, foreign keys). It exists
for completion and hover, where a missing check constraint costs nothing, and it must not grow a second,
subtly different scripter: the folder export already uses SMO (`Export/SchemaExportService.cs`), and "create
exactly this table again" is the one question where an absent `DEFAULT`, filtered index or `CHECK` is not
cosmetic. So a table's Schema tab is scripted by SMO with `Indexes`, `DriAll` (keys, checks, defaults),
`Triggers`, `ExtendedProperties` and `SchemaQualify` on, one `GO` between statements. A view, procedure or
function keeps the module definition, and anything SMO could not script falls back to the old text.

`PrefetchObjects = false` is deliberate: left on, SMO re-runs its own prefetch on every `Script()` call.

## Why the summary is SQL, not SMO

Four small statements in one batch (columns + `MS_Description`, primary-key columns, foreign-key columns,
index columns) and a table-level description, all against `sys.*`. SMO would load the same information through
child collections that are slower to fault in, and the summary is drawn while the dialog is already on screen.

## What a badge means

`TableSummaryBadge.ForKind` is the single place the colours are decided, and it is deliberately in code:
the colours are frozen `SolidColorBrush`es rather than `DynamicResource`, because the badges are built on a
worker thread and WPF only permits a brush created on another thread if it is frozen.

| Kind | Looks like | What it says |
|---|---|---|
| `PK` | gold, key glyph (Segoe MDL2 `E192`) | the column is part of the primary key |
| `FK` | blue | the column is part of a foreign key |
| `CI` | green | the column is a key column of a **clustered** index |
| `NCI` | teal | … of a non-clustered index |
| `UQ` | purple | … of a unique constraint |

- **A composite index has to be distinguishable from a single-column one**, which is why the badge's tooltip
  carries the index name, its key-column count and the column list: `IX_Order_Customer (2) — CustomerId, Seq`.
  Two columns flagged `NCI` with the same tooltip are one index, not two.
- **The primary key's own index is not shown twice.** `PK_…` arrives in the index rows as a clustered unique
  index; drawing `PK` and `CI` for the same constraint reads as two indexes on the column.
- **`type_desc` containing `CLUSTERED` is not enough** — `NONCLUSTERED` contains it too, so `CI` requires
  "clustered" and not "nonclustered".
- Indexes are collected whole before badges are handed out: a badge states how many key columns the index has,
  which is only known after its last row.

## Why the hover has no row count

The hover used to run `sys.partitions` for the table to print "N rows". On a large table that is the whole
cost of the tip, and the number is not what anyone hovers for — the type, the database and the `MS_Description`
are. The description is one indexed lookup in `sys.extended_properties`, memoised with the rest of the
`QuickInfoResult`, with a `DescriptionFetched` flag so a table that has no description is asked only once.

**Both timing tweaks tried here made the tip worse and were removed.** An artificial 200 ms delay before the
first query never produced a tip on a still pointer - VS cancels and re-asks the source as the pointer
settles, so the wait became a permanent cancellation. A transparent 12 px wrapper with a negative margin
(to bridge the gap between the identifier and the tip) changed what the presenter measured and the tip
stopped appearing at all. VS owns both the dwell and the dismissal timer; the source is expected to
answer quickly, which is what dropping the row count achieves.

## The viewer reads the database the object is in

`TableDetailsService.Load` switches the connection to `database` before it runs anything
(`ConnectionHelper.GetConnectionStringForDatabase`). Without it `OBJECT_ID(@object)` resolved a
three-part name against whichever database the connection happened to be on, so a Summary of
`OtherDb.dbo.Orders` read the *current* database's object with the same id - a real table, with
real columns, and not the one under the cursor. The catalog views in the same batch inherited the
same mistake, which is why the fix is one line at the top rather than a schema argument per
statement.

`TableScriptService.ScriptCreate` disconnects the SMO `Server` it opened in a `finally`. This runs
once per table selected in the viewer, and each `Server` holds its own pooled connection; `Server`
is not `IDisposable` in this SMO build, so `ConnectionContext.Disconnect()` is the release. A failed
disconnect is swallowed - it must not replace a script that was already produced.

## The script cache key has to name the database

`SchemaQueryService.GetSchemaScript` caches per session, and the key was `{connectionKey}|{schema}|{name}`. A
caller that passes a connection key passes `SchemaCache.GetConnectionKey`, which is the DataSource alone — so
`dbo.Orders` in two databases on one server shared one entry and the second one showed, and copied, the first
one's table with no round trip. The key now carries the database. The lesson is the same one the viewer had
before it switched the connection: a name is not unique until you say which database it is in.

## The fallback CREATE TABLE brackets its key columns

The cache path wrote `PRIMARY KEY CLUSTERED (Order Date)` because `CachedIndex.KeyColumns` is stored the way
`sys.columns` returns the names ("Id, OrderDate DESC"). The direct path brackets each column, so the two
disagreed, and the cache path is the one people see: the dialog showed a script that does not parse and Copy
handed it out. `BracketKeyColumns` brackets each part, keeps `DESC` outside the bracket and leaves a name that
is already bracketed alone, so re-running it cannot double-bracket.
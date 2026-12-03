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

The tip also waits 200 ms before its first query: VS asks for a tip as the pointer moves, and without the wait
a drag across a name issues a round trip per pixel. Cancellation means the pointer moved on, so nothing is
queried at all.

**The dismissal delay is not ours.** VS closes the tip when the pointer leaves the identifier, and the tip is
a few pixels away, so the pointer can fall through the gap on the way — the reason the returned element has a
transparent 12 px border around it with a negative margin: the visual size is unchanged, the hit area is not.
There is no API to lengthen VS's own timer.
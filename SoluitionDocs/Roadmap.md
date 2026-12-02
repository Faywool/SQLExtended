<!-- Pending work for this fork, kept separate from README.md (what exists) and CLAUDE.md (why it is shaped
     that way). Product names of other vendors' SSMS add-ins are deliberately absent: this list is our own
     scope, not a comparison, and nothing here should read as reverse-engineering another tool. -->

# Roadmap — what is not built yet

This is a working list of pending work, not a promise. Each item says what it is, why it matters, and how
big it looks; sizes are person-days for someone who already knows the codebase (S ≤ 2d, M 3–5d, L 1–2w,
XL > 2w). Anything shipped is deleted from here and described in `README.md` and `release-notes.md` instead.

## Scope: decided, not up for re-litigation

| Decision | Why | What it costs |
|---|---|---|
| **SSMS 22+ only** (Visual Studio 2026 shell) | One shell to track. The editor, results grid, tab colouring and Messages pane are all reached by reflection; every additional shell version multiplies that surface and its failure modes. | No SSMS 18–21, no Visual Studio host. Users on older shells cannot install this. |
| **No AI features** | Anything that calls a model needs a key, a provider, a data-handling story and a per-release prompt-format maintenance budget. Nothing in the current design needs it. | No text-to-SQL, no "explain this query", no suggested rewrites. |
| **No team collaboration** | Shared styles, shared snippets and shared target lists all want an account system and a server. That is a product, not an extension. | Configuration stays per-user and local. Sharing means sending a file. |
| **Local-first** | Every feature reads the schema cache or the server directly. Nothing is persisted server-side. | No cloud sync; a second machine starts from scratch. |

Anything below that appears to need one of these is out of scope by default.

## P1 — localization: the rest of the C# surface

The status lines, message boxes, tool windows, menus and the search window are localised, and
`LocalizationTests.No_user_visible_text_is_left_handed_in_code` fails on a new English literal in any of
those places. **A wider sweep still finds 106 English literals in 29 files** that reach the screen through
other shapes — a type label, a row's `Detail`, a compare counter, a dialog's own property (the shape list is
in `SoluitionDocs/Localization.md`). Sized M: the work is mechanical, the judgement is not (which of them is
data that must stay English).

- **Object-type labels**: `SQLExtended/SchemaQueryService.cs`, `SQLExtended/Cache/Models/CachedObject.cs`,
  `SQLExtended/Validation/Models/ValidationIssue.cs`, `SQLExtended/IntelliSense/SqlCompletionSource.cs`
  ("Stored Procedure", "Scalar Function", "Inline Table Function", "System table" …). These show in the
  schema viewer, hover, the completion list and validation results, so they are the most visible of the
  remainder and the natural first batch. **Size: S.**
- **Cache status bar verbs**: `SQLExtended/CacheStatusBar.cs`, `SQLExtended/Settings/SettingsCommand.cs`
  ("Schema: Ready — {0} ({1} objects)", "Schema: Not loaded", "Schema: Error"). **Size: S.**
- **Monitoring text composed into rows**: `SQLExtended/Monitoring/Replication/ReplMonitorControl.Detail.cs`,
  `SQLExtended/Monitoring/Replication/ReplDiagnostics.cs` (its `Area`, `Subject`, `Detail` and the all-clear
  recommendation), `DuplicateBranch` strings in the replication monitor, `ScriptCast`'s
  "Rolled back" / "Commit failed" / "Commit unknown". **Size: M.**
- **Dialogs that set text from code**: `SQLExtended/Settings/SQLExtendedSettingsDialog.xaml.cs`,
  `SQLExtended/FormatterOptionsDialog.xaml.cs`, `SQLExtended/EnvTabs/NewEnvTabRuleDialog.xaml.cs`,
  `SQLExtended/EnvTabs/EnvTabRulesDialog.xaml.cs`, `SQLExtended/SchemaDialog.xaml.cs`,
  `SchemaCompare/MainWindow.cs`. **Size: S–M.**
- **Then widen the guard test** to every member that puts text on screen (`Detail`, `Area`, `Subject`,
  `Caption`, `Title`, `Header`, `Verdict` …) and keep the two in step: a shape the test knows and the sweep
  has not covered is a failing build, which is the point. **Size: S.**

## P1 — editor depth

The editor already has formatting, qualification, alignment, snippets, completion and signature help. What
it lacks is the part that makes completion feel native rather than approximate.

- **Ranking and filtering of suggestions.** Today the list comes back in catalog order. Order by: exact
  prefix match, then prefix, then substring; recently used; then table-alias-owned columns before others.
  Add a filter-as-you-type box and make `Ctrl+Space` re-open with the broader set.
  **Size: M.**
- **JOIN awareness.** In `FROM a JOIN `, offer only tables that have a foreign key either way against the
  tables already in scope (from the cache's FK metadata), then insert the `ON` clause. This is the single
  highest-value completion feature and the cache already holds the FK graph.
  **Size: M.**
- **Local variables, parameters, temp tables, table variables.** `DECLARE @x` should make `@x` complete
  afterwards; `#tmp` declared earlier in the batch should complete with its columns. Today only catalog
  objects are offered. Requires a light in-document scope scan, not a full parse.
  **Size: M.**
- **Cross-database completion.** `OtherDb.dbo.` should list that database's objects once it is cached,
  instead of falling back to the current database.
  **Size: S–M.**
- **Aliases everywhere.** After `FROM dbo.Orders o`, `o.` should complete, and typing a column should be
  able to insert `o.Column` when the alias is unambiguous.
  **Size: S.**

## P1 — code analysis (the biggest single gap)

Right now the extension warns about exactly one class of dangerous statement (`UPDATE`/`DELETE` without a
`WHERE`, `SQLExtended/Safety/UnsafeDmlGuard.cs`) and can validate that referenced objects still exist. There
is no rule engine, no live squiggles, no quick fixes.

- **Rule set.** Start with the rules that catch real incidents and are decidable from a parse alone:
  `SELECT *` in a view or module, missing `SET NOCOUNT ON`, non-`SARGable` predicates (`WHERE YEAR(col) = …`,
  leading `%` in `LIKE`, function on an indexed column), implicit `CONVERT` between mismatched types,
  `MERGE` without `HOLDLOCK`, `NOLOCK` use, unaliased tables in a multi-table `SELECT`, `ORDER BY` without
  `TOP` in a view, `NULL` comparison with `=` instead of `IS NULL`, deprecated syntax (`*=`), `VARCHAR`
  without length in `CAST`/`CONVERT`, cursors, `TRUNCATE`/`DROP` outside a transaction.
  ScriptDom gives the parse tree; each rule is a visitor plus a message and a fix.
  **Size: L (rule engine S–M, then roughly 1–2h per rule).**
- **Surface it as squiggles.** The editor control exposes the error-list integration through
  `IVsTextLines`/taggers. Feasible but the least stable part on SSMS internals — treat the tool window
  listing findings as the fallback if the tagger path proves brittle.
  **Size: M–L.**
- **Quick fixes.** Each rule optionally ships a `CodeAction`-style edit (remove the `*`, wrap the predicate
  in `SARGable` form, add `HOLDLOCK`). Reuse the existing text-edit helpers the format commands already use.
  **Size: M, incremental per rule.**
- **Severity, enable/disable, suppression.** Settings UI lists rules with a checkbox and a severity, plus a
  `-- sqlx-ignore` comment on a line or a file-level pragma. Suppressions must survive reformatting.
  **Size: M.**
- **Consider an existing engine instead of writing all rules.** A DacFX-based open-source rule set exists
  (T-SQL Analyzer, MIT) with 100+ rules; wiring it in means one dependency and a mapping layer, but its
  rules are fixed and its editor integration is its own. Decide before writing the first 20 rules, because
  migrating later is a rewrite.
  **Size: M to evaluate, then L either way.**

## P2 — refactoring

- **Rename object or column across the database**, with a preview of every affected module and the option
  to script the change rather than apply it. Needs the dependency data that `Validate Schema References`
  already computes.
  **Size: L.**
- **Encapsulate selection as a procedure/function.** Wrap the selected `SELECT` with parameters inferred
  from literals. **Size: M.**
- **Extract CTE / derived table** from a subquery. **Size: M.**
- **Split table** into a new table plus a view that joins them. **Size: L, low priority.**

## P2 — schema viewer depth

`View Schema`, hover and `F12` produce a `CREATE` script. Missing:

- Object dependencies (what uses this, what this uses) as a tree, reusing the validation pass.
- Script as `SELECT` / `INSERT` / `UPDATE` / `DELETE` / `MERGE` templates, with the column list expanded.
- Indexes, statistics, permissions and triggers as tabs rather than one script.
- Save to file / copy as Markdown table for documentation.
  **Size: M total.**

## P2 — history and snippets

- History: pin/favourite an entry, filter by connection, database and date, export to file, and a retention
  policy (row count or age) so the SQLite file cannot grow without limit.
  **Size: M.**
- Snippets: per-folder grouping, search across the library, and import/export as a plain folder of files so
  a snippet set can be version-controlled. **Size: M.**

## P3 — environment tabs

- Colour rules inherited from server to database (a rule on the server colours every tab under it unless a
  database rule overrides), plus a live preview of which rule a given connection would match.
  **Size: M.**
- Categories (`Production` / `Staging` / `Dev`) with a default palette, so a fresh install is usable
  without editing rules first. **Size: S.**

## P1–P2 — search window

Current shape: object names and columns from the in-memory cache, definitions from the SQLite FTS index,
Agent job steps read live from msdb, optional whole-word matching, results ranked by match quality and
grouped one row per object (with a hit count), a schema preview pane that scrolls to the match, and
Locate in Object Explorer from the results menu (`SQLExtended/Search/SqlSearchControl.xaml`). The rules
behind those are in `SQLExtended/Search/CLAUDE.md`.

**Then the query language.**

- **Booleans and wildcards.** `AND` / `OR` / `NOT`, quoted phrases, `*` / `?`. The tricky part is that the
  match rules are shared by four consumers (memory pass, SQLite pass, msdb pass, highlighter) and must stay
  one definition — `SQLExtended/Cache/SearchTextMatcher.cs` is that definition today, and a boolean grammar
  would sit in front of it. LIKE metacharacters stay escaped while translating.
  **Size: M–L.**
- **Find references across every database on the server**, not only the selected ones, and distinguish
  "this object is used" from "this column is used". **Size: M.**
- **Search history and saved searches**, persisted next to the other settings. **Size: S.**
- **More filters and export.** Type filter currently offers tables, views, procedures and functions only
  (`SqlSearchControl.xaml:253-263`): add triggers, synonyms, sequences, table types. Add schema filter,
  exclude system objects, and export the result list to CSV/JSON. **Size: M.**

**Then performance.**

- **Parallel database search with cancellation per database.** The loop at `SqlSearchControl.xaml.cs:430-486`
  is sequential and every database pays the round trip. Bounded concurrency (4–8) with results streamed as
  they arrive. **Size: M.**
- **Index status.** Show per-database last-indexed time and staleness, and allow rebuilding a single
  database. **Size: S–M.**
- **Agent job step filters.** Subsystem, enabled state, target database — today only the text match exists.
  **Size: S.**

## Engineering backlog

- **Code-sign the VSIX** before any non-personal distribution; unsigned extensions get a SmartScreen prompt
  and the SSMS installer shows an unverified publisher. **Size: S (plus a certificate).**
- **CI builds only the test project** (`.github/workflows/ci.yml`) because the extension references SSMS
  assemblies by path. Acceptable, but it means a change that only breaks the extension project is caught
  locally or not at all. A self-hosted runner with SSMS installed would close that hole. **Size: S.**
- **Startup cost.** Reflection against SSMS internals is spread across commands; measure package load time
  before adding more eager initialization. **Size: S.**
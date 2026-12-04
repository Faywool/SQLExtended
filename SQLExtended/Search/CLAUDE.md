# SQL Search: Agent job steps

`Search/` searches the schema cache — object names and columns from memory, definitions from the SQLite FTS
index. `Search/JobStepSearchService.cs` adds the one source that is not in the cache at all: SQL Server Agent
job step commands, matched alongside step and job names, behind the **Agent jobs** checkbox in "Search in".

Jobs are a *server* object, and that is what shapes everything here:

- **It runs once per search, not once per selected database.** A step's target database is a column on the
  step (`sysjobsteps.database_name`, and only meaningful for the TSQL subsystem), not the database the job
  lives in — scoping the search to the database selection would drop every non-TSQL step. The type filter
  (Tables/Views/…) does not apply to it either. The checkbox's tooltip says both.
- **It is read live, not cached.** `sysjobsteps` is a few hundred rows behind a server-side LIKE, the search
  is already debounced, and job steps are edited far more casually than modules — a stale command body is
  worth less than the round trip that avoids it.
- **The match is server-side under an explicit `COLLATE Latin1_General_CI_AS`.** On a case-sensitive instance
  msdb would otherwise answer case-sensitively while every other part of the search is `OrdinalIgnoreCase`,
  so the same term would find a procedure and miss the job step that calls it. *Which* field matched is then
  worked out client-side, where the text is in hand and the snippet has to be built anyway — and a row the
  client scan cannot place (CI and OrdinalIgnoreCase disagree on width, kana and a few accent pairs) is kept
  with a generic label rather than dropped. The server is the authority on what matched — **except under Match
  whole word**, below, where the server only narrows and the client decides.
- **The LIKE pattern escapes `[` as well as `%` and `_`.** Searching for a bracketed identifier is a normal
  thing to type here, and unescaped it opens a character class that swallows the rest of the pattern — the
  search then returns nothing, which is indistinguishable from no matches. The escape character is `\`, which
  is not LIKE's default, so the `ESCAPE '\'` clause is load-bearing; `JobStepSearchTests` pins both, along
  with parsing the two batches.
- **A login outside SQLAgentReaderRole silently sees only the jobs it owns**, and an instance with no Agent
  returns nothing at all. Both are probed and reported on the status line, for the reason the Agent jobs
  dashboard does it: a short list that looks complete is the worst outcome available.
- A job whose *name* matches returns all of its steps, deliberately — the step is the addressable thing, each
  row says which field matched, and a job named for what you searched for is the one whose steps you wanted.

Results ride the same list as object results but are **not** `SearchResult`s: `JobStepMatch` is a separate
payload on `SearchResultViewModel` (`IsJobStep`), because a job step has no schema, no database and nothing to
script, and squeezing it into the schema/object fields would put a job name where every consumer expects a
schema. The item template swaps its name line on two Visibility properties rather than a converter. Selecting
one shows the step's command with no round trip — the text arrived with the search — and double-click opens
**SSMS's own Job Properties dialog** via `JobDialogLauncher`, the job equivalent of "Open in Schema Viewer".
That needs `SERVERPROPERTY('ServerName')` rather than the connection string's Data Source (they differ behind
an AG listener or a CNAME), which is why the probe returns it and the control remembers it.

## SQL Search: Match whole word (issue #9)

`Cache/SearchTextMatcher.cs` is the single definition of a match, used by the in-memory name and column pass,
the SQLite definition pass, `JobStepSearchService.Classify` and `SearchTermHighlighter`. Keep it that way: a
row listed by one rule and highlighted by another reads as a wrong result.

- **Word characters are T-SQL identifier characters** (letters, digits, `_`, `@`, `#`, `$`), not VS Find's
  letters-digits-underscore — `person` must not find `person_id`, `@person` or `#person`. A boundary is only
  checked on a side where the term itself ends in a word character, so `[person]` and `dbo.person` work.
- **Neither LIKE engine can express it**, so in SQLite and msdb LIKE narrows to substring hits and the word
  check runs on the client. **The SQL row cap must then be lifted** (SQLite `LIMIT -1`, msdb `TOP` given
  `int.MaxValue`) and applied after the check — capped first, substring-only rows fill the cap and the real hits
  behind them are never read, which on screen is "fewer matches than there are".
- **The definition pass's `object_name NOT LIKE` exclusion moves to the client too**, as a word check: a
  substring exclusion would drop `vPersonAddress` whose body uses `person` as a word.
- **That exclusion only applies when a name pass ran** (`ExcludeNameMatchesFromDefinitions`, set from
  `SearchObjectNames`). It exists to avoid listing an object twice; it used to apply always, so Find
  References — definitions only — silently missed `vPerson` when asked what uses `Person`.
- **Job steps: a row with no whole-word hit is dropped**, not given the generic `JobStep` label. That label
  exists because the server's CI collation is the authority; under whole word it is not.
- **The checkbox saves its last state** (`SearchMatchWholeWord`, as `GridFind*` do), unlike the `DefaultSearch*`
  boxes below, and toggling it re-runs the search.

SQLite's LIKE patterns are escaped (`%`, `_`, `\`) with `ESCAPE '\'` on every LIKE. They were not, so every
column search containing `_` — most of them — matched any character there. SQLite has no `[…]` class, so `[`
is not escaped there, unlike msdb.

## SQL Search: the Search tab's defaults

All five settings on the Search tab (`DefaultSearchScope`, the three `DefaultSearch*` "search in" boxes and
`DefaultMaxSearchResults`) were **never read** — the three checkboxes got their state from `IsChecked="True"`
in the XAML and the cap was a literal `MaxResults = 500` at both call sites, so the tab read as configuration
and behaved as decoration. The general case is recorded in `IntelliSense/CLAUDE.md`; what is specific here:

- **They are a starting point, not a policy.** Applied once from `Loaded`, before `LoadServers`; anything
  changed during a session stays changed, which is what "you can override them per search" in the dialog
  means. `FindReferences_Click` still forces definitions-only, because that is a different question being
  asked, not a default being overridden.
- **A target from the Object Explorer menu beats the default scope**, because it is an explicit answer to the
  same question. Only when there is no pending target does `ApplyDefaultScope` run.
- **`CurrentDatabase` falls back to selecting everything when the current database is not in the list** — the
  normal case when the chosen server is not the one the active query window is on. The literal reading would
  be an empty selection, and the window would then open unable to search at all, reporting "Select at least
  one database" for a scope the user never picked per search.
- **`DefaultMaxSearchResults` is clamped to at least 1.** A hand-edited `0` would otherwise make every search
  return nothing, which on screen is "no matches" — the same class of silence as the dead setting itself.
  The cap applies to the object search; job steps take it too, via the same `SearchOptions.MaxResults`.

## SQL Search: loading the database list on open

`LoadServers` suppresses `ServerCombo_SelectionChanged` with `_isLoadingServers` while it clears and refills
the combo, so **the selection it then makes never raises the event** and the database load has to be called
explicitly at the end. It used to be called only when there was a single server or a pending Object Explorer
target — which left the ordinary first open (two or more connected servers, no target) showing a server name
in the combo above an empty database list. Reselecting the same combo item raises nothing, so the only way
out was to pick a different server and come back. The trigger is now unconditional on anything being
selected; the single-server and pending-target cases were always just instances of that.

`Validation/SchemaValidationControl.xaml.cs` is a copy of this server/database block, carried the same bug and
took the same fix. There is no third copy — but if one is made, it starts with this.

## SQL Search: the index has to be there before the answer is

The cache is filled per database by a round trip, and the search used to fire those loads and search anyway:
`EnsureDatabasesCached` was `_ = Task.Run(...)`, started beside the loop that read the cache. On a fresh SSMS
that made the first search of every database report **"No matches found" while the load it needed was still
running** — the one screen where "nothing" and "not yet" are indistinguishable. `RunSearchAsync` now awaits
`EnsureDatabasesIndexedAsync` first, which joins any load already in flight (`_pendingLoads`) rather than
starting a second one, and gives up waiting after `IndexWaitTimeout` (90 s) instead of holding the search
open forever behind one slow database.

**A search that ran with a database still unindexed says so** — `BuildResultStatus` counts what is not Ready
and appends "results may be incomplete: … not indexed yet", and the zero-result line becomes "no matches (… not
indexed yet)" rather than the plain one. The timeout is the only way to reach those lines, and a timeout is
exactly when a short list is most likely to be read as a complete one.

The job step half runs *beside* the wait (`jobTask` is started before it, awaited after the object results are
in hand): it reads msdb live and does not depend on any index, so making it queue behind a cache load would
have cost a round trip for nothing.

## SQL Search: one row per object, ranked

`Search/SearchResultRanking.cs` decides the two things a flat result list hides: **which object comes first,
and which several hits are one object.** `SchemaCache.Search` returns one `SearchResult` per matched column,
so a table whose four columns match read as four tables; and it stops at `MaxResults` **per database**, so the
first selected database could fill the list with definition-snippet hits while an exact table name in the
second was never read. That cap counts *objects* now, not rows: counting rows let one wide table whose forty
columns matched consume a whole database's budget, and after grouping that read as a single row saying
"+39 more" with every other table in that database missing. The columns of objects already in the set are still
added (they are what "+N more" counts), capped per object so one table cannot fill memory on its own.

- **Grouping is by database + schema + object name, not by name.** The same `dbo.Orders` exists in every
  database on the server; folding across databases would delete one of them.
- **The group's row is its best hit** (`Hits[0]`), and `HitCount` is what the row appends ("+3 more") and what
  the status line counts. A group ordered by anything but its best hit shows a row for a weak match above a
  strong one.
- **Score is 4/3/2/1 (exact, prefix, contains, other) on the *name* that matched**, weighted by where it
  matched (object name > step/job name > column name > command > definition). Scoring the definition snippet
  would score an exact column name as a mere substring of a body.
- **Ties fall to object type then schema then name**, so a table beats a view beats a procedure — the order
  someone scans a result list in.
- **The ranking is client-side on purpose.** The SQLite definition pass and msdb return rows in their own
  order and cannot see the other databases; ranking there would need the term and the name in the same place
  for every source. This is the same reason `SearchTextMatcher` is the single definition of a match.

`SearchResultViewModel` takes a group now, so `ObjectName` is the object's name even on a column row (the
older per-hit model put the *column* in the name field for column matches). `RevealType` is the parent type
for a column row — what "Locate in Object Explorer" needs to pick a folder.

## SQL Search: Locate in Object Explorer from a result

The row menu calls the same walk as the editor command (`ObjectExplorerHelper.RevealAsync`) but starts from
the row's own connection string, not the active query window's: the result may come from a server no window
is on. The object is resolved on the server first (`SchemaQueryService.ResolveObject`) because the tree cannot
say which schema an unqualified name means, and `strictServer: true` is passed for the reason
`ObjectExplorer/LocateInObjectExplorerCommand.cs` gives — a same-named table on another server is a wrong
answer that looks right.

**A job step row has no object to reveal** and says so rather than guessing at the job's database. The job
properties dialog is the equivalent for those (see above).

## SQL Search: the preview scrolls to the match

The preview was highlighted but never scrolled, so the match sat below the fold in every procedure longer
than a screen: the pane showed the top of the script and the row claimed a hit. `RevealFirstMatchInPreview`
asks `SearchTextMatcher.IndexOf` for the offset (the same matcher the highlighter uses, so the caret cannot
land on one occurrence while another is highlighted), converts it with `Document.GetLineByOffset`, scrolls,
and selects the term — selection rather than colouring, because AvalonEdit's scroll-to-caret behaviour follows
the caret.

Both preview paths call it: the schema script after `PreviewEditor.Text = ...`, and the job step command after
the batch text is set.

## SQL Search: the window that would not open, and the dialog that could not say why

Clicking SQL Search put up one line — `SQLExtended for SSMS could not open the SQL Search window` — with
nothing under it that named anything. `SqlSearchCommand` quoted `ex.Message`, and the exception is a
`TargetInvocationException` (the shell builds every tool window's pane through `Activator.CreateInstance`)
whose own message is the fixed sentence "调用的目标发生了异常。" whatever the ctor actually threw.

The real one was `NullReferenceException`, raised from BAML during `InitializeComponent`:

- Each `ChkType*` box in `SqlSearchControl.xaml` carries `IsChecked="True"` **and**
  `Checked="TypeFilter_Changed"`. WPF attaches the handler in the same BAML pass that sets the property, so
  `Checked` fires while the other boxes of that group are still null fields — the XAML reader has not created
  them yet. `UpdateTypeSummary` counts the group through `CountChecked(params CheckBox[])`, and `box.IsChecked`
  on a null box is the NRE. It arrived with the three multi-select dropdowns; the `SearchIn_*` group is written
  the same way and stayed masked only because the type group is parsed first.
- **A ctor cannot show a dialog**, so it has to say what broke. The body is wrapped: the whole chain goes to
  `SQLExtendedLog.Error`, and it rethrows `InvalidOperationException("The SQL Search window could not be built:
  <innermost type>: <message>", ex)`. The command then logs `ex.ToString()` and shows `DescribeChain(ex)` —
  `Type: Message` per link — so the dialog, the session log and ActivityLog.xml each carry the real exception
  instead of the wrapper's one sentence. The dialog is still the thing shown; what changed is that it is now
  worth reading.
- **`_uiBuilt`** separates "a handler fired while the tree was being built" from "the user changed something":
  `DatabaseList_SelectionChanged`, `TypeFilter_Changed` and `SearchIn_Changed` do nothing until it is set after
  `InitializeComponent`, and `CountChecked` tolerates a null box. Nothing is lost by the guard —
  `ApplySearchDefaults` (from `Loaded`) re-runs all three summaries — and a later XAML edit that reorders those
  `IsChecked`s now degrades to a stale summary line instead of a window that never opens.
- **Ruled out while chasing it, worth not chasing again**: both `ICSharpCode.AvalonEdit.dll` and
  `System.Data.SQLite.dll` (with `x64\`/`x86\SQLite.Interop.dll`) are in `bin\Release\net48`;
  `Theme/DarkCombo.xaml`, the only `StaticResource` that edit added, resolves; `loc:Loc` falls back to the key
  rather than throwing on a missing string; and `TsqlHighlighting.Attach` swallows its own failures. The
  reproduction that settled it is a throwaway net48 WPF harness in `%TEMP%` that `Assembly.LoadFrom`s the built
  DLL, stubs `ThreadHelper` and calls `Activator.CreateInstance` on the window: a ctor-time XAML failure is
  identical inside and outside SSMS, so it can be diagnosed without one.

## SQL Search: a cleared search stays cleared

`_searchCts` is replaced by every run and was never cancelled by **Clear** or **Escape** - both emptied the list
and left the run in flight, so the rows arrived a minute later into a window the user had just cleared. The
preview had the same shape: `LoadSchemaPreview` posts the script back through `Dispatcher.BeginInvoke` with no
generation, so selecting a second row before the first script came back painted object A's script under
object B's heading. Both are now versioned (`_previewVersion`, bumped by Clear, Escape, an emptied box, a job
step preview and `ClearPreview`) and Clear/Escape cancel the run.

`LoadDatabasesForSelectedServer` had the same race one level up: the server combo stays live while the database
list is read, so switching servers mid-read painted the previous server's databases under the new server's
name. The callback now re-reads the selected server and does nothing when it has moved on.

`SearchTermHighlighter` and `RevealFirstMatchInPreview` matched with the literal rule while the search ran with
the wildcard one, so under Wildcard the hit was neither highlighted nor scrolled to. `SearchTextMatcher.TryFind`
returns the match's **length** as well as its index (a pattern's length is not the match's), and both callers use
it with the same `WholeWord`/`Wildcard` flags the search used.

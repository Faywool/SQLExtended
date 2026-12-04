# Schema cache

`SchemaCache` is a process-lifetime singleton over an in-memory map and a SQLite store
(`SchemaCacheSqliteStore`), initialised once from the package. `SystemCatalogCache` is the `sys.` half and
has its own notes in `IntelliSense/CLAUDE.md`.

## The four Schema Cache settings, and why each is where it is

`AutoRefreshIntervalMinutes`, `MaxCacheAgeDays`, `AutoLoadOnConnect` and `DetectDdlChanges` were persisted
and bound to their controls and **never read** — the refresh timer was hardcoded to five minutes, the purge
to seven days, and the other two to "always". The general case is recorded in `IntelliSense/CLAUDE.md`; what
is specific here is that all four are read on the UI thread and pushed down, never read where they are used:

- **`SQLExtendedSettings.Current` faults itself in on first touch and must not do that from a worker thread**
  (`Diagnostics/CLAUDE.md`), and every place these values are *needed* is one — the refresh timer's callback,
  the store's open, `DatabaseChangeMonitor`'s poll. So `Initialize` reads the settings object once and passes
  `MaxCacheAgeDays` into `_store.Initialize`, `ApplyRefreshSettings` copies `DetectDdlChanges` into a field
  for the timer thread, and the monitor reads `AutoLoadOnConnect` inside the `SwitchToMainThreadAsync` block
  it already had. Reading them in place would work on every machine where something else had already touched
  the settings first, which is most of them.
- **The refresh interval and DDL detection are re-applied on `SQLExtendedSettings.Changed`, not only at
  startup.** The dialog does not say "applies on the next start" for these two the way it does for
  `DatabaseChangePollSeconds` — it says "set to 0 to disable", and a disable that needs an SSMS restart is
  the same silence the dead setting was. `SchemaCache` unsubscribes in `Dispose`, as that event requires.
- **Interval 0 disposes the timer outright**; explicit refreshes and the connection-triggered load are
  untouched either way. `DetectDdlChanges` off returns from the tick instead, leaving the timer armed, so
  turning it back on needs no restart.
- **`DetectDdlChanges` *is* the incremental refresh.** "Detect DDL changes and auto-refresh affected objects"
  is exactly what `IncrementalRefreshAsync` does — `LoadModifiedSince` against `modify_date` — so with it off
  the periodic tick has nothing else to do.
- **`MaxCacheAgeDays <= 0` purges nothing.** A cache nobody asked to expire is not stale, it is cold, and
  dropping it costs a full reload of every database on the next completion.
- **`AutoLoadOnConnect` off still tracks the switch**, so the snippet placeholders and the next explicit load
  see the right database — only the fetch is skipped. The status bar says *why* nothing loaded
  ("not cached (auto-load off)") rather than going quiet, because an uncached database with a silent status
  bar reads as a broken cache.

## One connection, one lock - the schema store

`SchemaCacheSqliteStore` opens **one** `SQLiteConnection` for the session, and four different callers reach it:
`LoadDatabaseAsync` saves from a thread-pool task it fires and forgets, SQL Search reads from the background
task that ranks results, and the Schema Cache window's Clear runs on the UI thread. `System.Data.SQLite` is not
thread-safe, so every one of those is now inside `_gate`, held across the reader's lifetime because SQLite keeps
the statement open until the reader is disposed. This is the same shape, and the same lock lifetime, as
`History/HistoryStore.cs` - and for the same reason: the failure is an exception swallowed by a `catch` that
calls the write "non-critical", so what reaches the user is a search that returns fewer rows than exist, or a
cache that quietly stops persisting, with nothing on screen naming either.

## DDL refresh publishes a new list instead of editing the old one

`IncrementalRefreshAsync` runs on the timer thread while completion, hover and search enumerate
`DatabaseCacheData.Objects` from other threads. Replacing an element in place is a `List<T>` resize under a
reader (`InvalidOperationException: Collection was modified`), and it is invisible until the day it throws. The
refresh now copies the list, applies the replaces and adds to the copy, and stores the reference once. Readers
that already took the old reference keep enumerating a list nobody mutates.

## DDL detection had to look at columns

`LoadModifiedSince` reads `sys.objects`, and `sys.objects.modify_date` does not move for every
`ALTER TABLE ... ADD COLUMN` shape. The watermark advanced anyway, so the new column never arrived in completion
for the rest of the session and a dropped column kept being offered until a restart - the exact opposite of what
the setting promises. `SchemaCacheLoader.AnyColumnChangedSince` answers one question (`TOP (1) 1` over
`sys.columns` since the same watermark) and the refresh then takes the full-reload path instead of patching
objects. A column change is rare and the full load is the only answer that cannot be half right.

## Clear bumps a generation, so an in-flight save cannot resurrect the database

Clearing memory and disk while a `SaveDatabase` is already queued leaves the save landing after the clear: the
database reappears on the next start while the window says it is gone. `SchemaCache` keeps a per-database (and a
global, for Clear All) generation; a load captures it before it starts and `TryPublishDatabase` re-checks it
before it stamps memory, flips the state to Ready, fires `CacheRefreshed`, advances the watermark or queues the
save. The save task checks once more, because it can sit behind another save long enough for a Clear to land in
between. A discarded load logs one line and leaves the state as Clear left it.

## The search cap counts objects, not rows

`Search` emits one `SearchResult` per matching column, and the cap was tested against `results.Count` - so a
single wide table whose forty columns matched consumed a whole database's budget and every other table in it
disappeared, which after grouping reads as one row saying "+39 more". The cap now counts distinct
dictionary-keyed objects, still adds the columns of objects already in the set (that is what "+N more" is
counting), and caps one object's column hits at 25 so it cannot fill memory on its own. The definition pass
keeps its own budget rather than `MaxResults - results.Count`, which would starve it in exactly that case.
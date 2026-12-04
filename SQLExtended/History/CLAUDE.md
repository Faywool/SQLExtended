# History — the SQL History list

One row per revision of a query window, in `%APPDATA%\SQLExtended\SSMS\history.db`. Written by the 5 s poll and the
DocumentClosing hook in `TabHistoryTracker`, and by the `Query.Execute` hook in `ExecutionCapture`; read by
`SqlHistoryControl` through `HistoryService.Query`.

## What SSMS gives you for a name

- **A saved window** has a real file: `Document.FullName` is the path, and that path is both the identity (`P:<path>`)
  and the display name.
- **An unsaved window** has no file. SSMS parks it in `%TEMP%` as `~vsXXXX.sql` (other document types: `~$…`), and that
  scratch path is what `Name` and `FullName` return. It is an editor implementation detail — meaningless on screen, new
  per window, and re-created when the scratch file is. **It must never be shown, and never be stored as the name.**
- **The caption is the reliable name.** `SQLQuery1.sql - SERVER (login (spid)) (DB)`;
  `DocumentText.Caption` cuts it at the first ` - `, trims a trailing `*` (the modified marker) and caps it at
  `ScriptIdentity.MaxDisplayNameLength` (120) with `…`. A background tab has no `ActiveWindow`, so the captions of the
  document's own `document.Windows` are tried too. When nothing usable is left the result is the empty string, which
  the list renders as "Untitled query" (`History_UntitledQuery`) — never the scratch name.

## Why a temporary path is never the name

The name is decided in two places, deliberately:

- `ScriptIdentity.DisplayName`, at capture, is what `HistoryService` stores. `CleanTitle` refuses anything that looks
  temporary (`IsTemporaryPath`: a `~`-prefixed file name, or any directory under `Path.GetTempPath()` / `%TEMP%` /
  `%TMP%`), and the caller stores an empty title rather than a name — the list localises it later.
- `ScriptIdentity.StoredDisplayName`, at read time, is what `HistoryItemViewModel` shows. Same rule, plus a fallback to
  the last path segment for a saved file whose stored title is unusable. A row written by an older build that still
  carries `~vs8A3C.sql` therefore stops showing it the moment this build reads it.
- The rows are also repaired in place: `HistoryStore.MigrateSchema` ends with `BackfillDisplayNames()`, an idempotent
  pass over titles that are NULL, empty, or contain `~`. It derives the name with the same rule, so nothing new is
  invented; when nothing can be derived the title simply becomes empty.

Identity (`ScriptIdentity.Key`) is `P:<path>` for a saved file, `U:<SHA-256 of the uppercased scratch path>` while a
window is untitled, `T:<title>` when there is no path at all. Hashing the scratch path keeps the key stable while the
caption changes (the user renaming the tab), and keeps the temp path out of the key and the list.

## A tab that gets saved

`TabHistoryTracker` watches `DocumentEvents.DocumentSaved` and remembers the scratch path it last saw for that
`Document` (a `ConditionalWeakTable`, because the event only carries the new file name). On save it calls
`HistoryStore.MoveScript`, which offsets the scratch chain's revisions onto the target chain and rewrites
`script_key` / `document_path` / `document_title` in one transaction — so the revisions captured before the save stay
one script instead of splitting in two. The poll only knows a tab after one tick, so a save within the first seconds of
an untitled window has no scratch chain to adopt; that window starts at `P:<path>`, as it always did.

## Tests

`SQLExtended.Tests\History\ScriptIdentityTests.cs` pins the name and temp-path rules;
`SQLExtended.Tests\History\HistoryStoreTests.cs` pins the adoption and the backfill against a real SQLite file.
# Localization

SQLExtended ships in English and Simplified Chinese. This is how a string gets into the interface, how to
add one, and what is deliberately still English.

## Where the strings live

| What | File | How it is read |
|---|---|---|
| Every user-visible string in a window, dialog, menu or message | `SQLExtended/Localization/en.json` (and `zh-CN.json`) | `Loc.Instance[key]`, or `{loc:Loc Key}` in XAML |
| The command table (menu items, toolbar buttons, tooltips the shell renders) | `SQLExtended/SsmsSchemaViewerPackage.vsct` + `SsmsSchemaViewerPackage.zh-CN.vsct` | merged into a satellite resource assembly by the VSCT build |
| The VSIX manifest's display name and description | `source.extension.vsixmanifest` | the shell's own localisation (`.vsixlangpack`), not done yet |

`Loc` (`SQLExtended/Localization/Loc.cs`) is a singleton over the catalogue: `Loc.Instance[key]` looks in the
current language, then English, then returns the key itself — a missing key shows up on screen as
`L_Something_1a2b3c4d` rather than crashing or going blank, which is how the tests can assert that every key
used in code exists.

`LocExtension` (`{loc:Loc Key}`) is a `MarkupExtension` that returns a `Binding` to that indexer, so
`Loc.SetLanguage` re-reads every bound string at once. WPF **Attribute values cannot be bound** — `Title="…"`
on a `Window` takes the markup extension but `Window.Title = "…"` in code does not — so code-behind strings go
through `Loc.Instance` directly.

### Key naming

Keys for text swept in bulk are derived from the English text: `L_<slug of the text>_<SHA1(text)[:8]>`, with
the slug cut at 42 characters. Two rules follow from that and are load-bearing:

- **The same English sentence is the same key everywhere.** Reusing a sentence costs nothing, and the
  alternative — two keys with the same English — is how translations drift apart.
- **Do not edit the English text of an existing key to change its meaning.** The key would still be
  `L_Choose_a_left_and_a_right_source_first_13984454`, and every other place using it would change with it.
  Add a new key instead.

Screens converted by hand use a semantic prefix (`Menu_*`, `ToolWindow_*`, `Msg_*`, `MsgTitle_*`, `Search_*`,
`Connect_*`, `History_*`) because those keys are referenced in more than one place and read better in the
catalogue.

### Placeholders

`{0}`, `{1}` … in the value are `string.Format` arguments. **Both files must carry the same set of indices** —
Chinese reorders them (`"{1} 上的 [{0}]"` is normal and correct), so the test compares the *sets*, not the
order. Every value is a format string even when it has no placeholder, so a literal brace has to be written
`{{`.

## Adding or changing a string

1. Add the key to **both** `en.json` and `zh-CN.json` (the tests fail if the key sets differ, if a value is
   empty, or if a `{loc:Loc …}` in XAML or a `Loc.Instance[…]` in code names a key that is not in `en.json`).
2. XAML: `xmlns:loc="clr-namespace:SQLExtended.Localization"` must be on the element's document, then
   `Text="{loc:Loc The_key}"`. Code: `Loc.Instance["The_key"]`, or `Loc.Instance.Format("The_key", arg0, …)`.
3. Build and run `LocalizationTests`.

`SchemaCompare/` is a separate executable that links the extension's XAML and code. It links `Loc.cs`,
`LocExtension.cs` and both JSON files too (`SchemaCompare.csproj`), because a linked XAML file that uses
`{loc:Loc …}` will not compile without them. **Adding a localization file means adding it to both projects.**

## Why JSON and not `.resx`

A `.resx` catalogue is bound to one assembly's namespace and to the `ResourceManager`; SQLExtended's strings
are needed in the extension, in the standalone Schema Compare shell, and in tests, and the same string is
referenced from XAML and from C#. A JSON catalogue is read once by `Loc`, works in all three, and can be edited
without a rebuild when the files are deployed as content (the shipped VSIX embeds them, for a single file to
deploy).

**`SQLExtended/Localization/VSPackage.zh-CN.resx` is not a second catalogue and must stay empty of user
strings.** It exists because the VSCT build's `MergeWithCTO` accepts only a `.resx` as the carrier for a
culture's command table: the `.cto` produced from `SsmsSchemaViewerPackage.zh-CN.vsct` is merged into
`zh-CN/SQLExtended.resources.dll` through that empty `.resx`. Delete it and the JSON text still appears in
Chinese while every menu and toolbar item stays English.

## The language that is actually shown (decision)

Two mechanisms pick a language, and they are not the same one:

- **The catalogue** follows `SQLEXTENDED_LANG`, then `CurrentUICulture`, then `CurrentCulture`, then
  `InstalledUICulture`. `SQLEXTENDED_LANG=zh-CN` forces Chinese window text regardless of the shell.
- **The command table** follows the shell's UI culture. The satellite assembly is loaded by the VS shell for
  the culture SSMS is running in; there is no supported way for a `pkgdef`-deployed package to select a
  different satellite culture at runtime.

**Decision: the interface follows SSMS's UI language, and this is documented rather than worked around.**
Forcing Chinese menus onto an English SSMS would mean re-merging the command table at runtime through
`IVsShell`/`ProvideMenuResource` — the same mechanism that already costs every `.vsct` change a rebuild and a
`Ssms.exe /updateconfiguration` — for a case that the supported configuration (Chinese Windows) does not
produce. `SQLEXTENDED_LANG` therefore stays a debugging aid and a per-process override for the catalogue, not
a supported way to half-translate the shell.

The visible consequence, worth knowing before reporting it as a bug: **English SSMS + Chinese catalogue gives
Chinese window content with English menus.** Setting the SSMS UI language to Chinese resolves it, and that is
the configuration the translation targets.

## Adding another language

1. `SQLExtended/Localization/<culture>.json` with the same keys as `en.json`, added as an `EmbeddedResource`
   with `LogicalName` `SQLExtended.Localization.<culture>.json` in both `SQLExtended.csproj` and
   `SchemaCompare.csproj`.
2. `Loc.Normalise(...)`: map the culture name onto the file that exists (Chinese is folded to `zh-CN` because
   `zh-Hans`/`zh-SG` from Windows do not name a file).
3. `<culture>/`: a `VSPackage.<culture>.resx` carrier plus a `SsmsSchemaViewerPackage.<culture>.vsct`, both
   wired the way the `zh-CN` pair is.
4. Extend `LocalizationTests` (`Vsct_zh_cn_is_fully_translated` is written against the Chinese pair; a second
   culture needs the same test parameterised).

## What is deliberately not translated

- **SQL itself**: keywords, identifiers, bracket quoting, generated DDL, the temp-table tab's script.
- **Product and platform names**: SQLExtended, SSMS, SQL Server, Azure, Microsoft Entra, Excel, Windows.
- **Paths, URLs, registry keys, file filters** (`SQL script (*.sql)|*.sql` keeps its extension names).
- **Exception text** (`ex.Message`), server error messages and anything read back from the database.
- **Log file text** (`SQLExtendedLog`, `server-grouping.log`) and undo-context names
  (`dte.UndoContext.Open("Format SQL …")`): neither is interface text, and translating the latter would rename
  the undo step the user sees.
- **The `SQLExtended` message-box title**: the brand, not a sentence.

## What is still English

Recorded here so the next sweep starts from the truth rather than from "localised" in a commit message:

- **Schema Compare's engine messages**: progress lines and `SchemaSet.Warnings` are composed inside
  `SQLExtended/SchemaCompare/Engine/` and shown verbatim in the status line and the source tooltips. The view
  around them is localised; the messages are not.
- **The statistics parser** (`SQLExtended/Statistics/`, vendored from Brent Ozar's extension — do not edit) and
  its table headers.
- **VSIX manifest display name / description** (English in Add/Remove Programs and the VSIX installer).
- **Agent job step warnings read back from the server**, e.g. msdb's own error text.
- **Text composed outside the seven shapes below** — the sweep covered status lines, message boxes, tool
  windows, menus and the schema search window; a wider audit still finds English in object-type labels
  (`SchemaQueryService`, `CachedObject`, `SqlCompletionSource`), the cache status bar's own verbs
  (`CacheStatusBar`), the replication detail pane and diagnostics rows (`ReplMonitorControl.Detail.cs`,
  `ReplDiagnostics.cs`), compare counters (`SchemaCompareView`) and the formatter and settings dialogs.
  `SoluitionDocs/Roadmap.md` carries that as its own item with the numbers.

## Tests

`SQLExtended.Tests/LocalizationTests.cs` guards the catalogue: key sets match, no value is empty, every key
named in XAML (`{loc:Loc …}`) and in code (`Loc.Instance[…]` / `Loc.Instance.Format(…)`) exists, and the
Chinese command table carries the same number of text elements as the English one, none of them empty, none of
them still English except the product names that are meant to stay.

`No_user_visible_text_is_left_handed_in_code` is the other half: it fails on an English literal assigned or
passed to one of the members that put text on screen. Its shapes are deliberately the ones the sweep covered —
`SetStatus`/`SetStatusBar`/`SetStatusBarText`, `CacheStatusBar.SetText`, `ShowNotice`, `StatusText.Text =`,
`PreviewHeader.Text =`, `MessageBox.Show` and `VsShellUtilities.ShowMessageBox` (plain and interpolated).
**A literal outside those shapes is not caught**, which is why the gap above is written down rather than
assumed empty: widen the shape list and the test starts covering that surface.
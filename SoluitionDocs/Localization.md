# Localization

SQLExtended ships in English and Simplified Chinese, and the Chinese interface is complete — every window,
menu, status line, grid header and message, including the compare engine's warnings. This is how a string gets
into the interface, how to add one, and which text stays English because it is data rather than interface.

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

`LocExtension` (`{loc:Loc Key}`) is a `MarkupExtension` that returns the translated **string** at load time.
Code-behind strings go through `Loc.Instance` directly.

**It must not return a `Binding`.** That is how it was first written, on the assumption that a markup extension
could bind an attribute the way `{Binding}` does, and it took the settings dialog down on open:

```
Set property 'System.Windows.Window.Title' threw an exception.
  ---> System.ArgumentException: "System.Windows.Data.Binding" is not a valid value for property "Title".
```

Only the built-in `{Binding}` has its own BAML record; a custom extension that hands back a `Binding` object has
that object assigned to the property as a value, and a `Binding` is not a valid `Title`. Installing the binding
first (`BindingOperations.SetBinding`) and returning `DependencyProperty.UnsetValue` — the shape WPF uses
internally — does not work either: BAML has already emitted a property assignment, and the reader applies it, so
the `UnsetValue` clears the binding that was just installed.

The consequence has to be stated, because it is easy to assume otherwise: **text is resolved when the window is
loaded.** `Loc.SetLanguage` changes what later lookups return, not what an already-open window shows. Nothing
switches at runtime today (the culture comes from the OS, and there is no language picker), so this only matters
to whoever adds one: reopening the window is enough, live re-rendering is not supported.
`Loc_extension_hands_a_string_to_xaml` is the test that keeps a `Binding` from coming back.

### Key naming

Keys for text swept in bulk are derived from the English text: `L_<slug of the text>_<SHA1(text)[:8]>`, with
the slug cut at 42 characters. Two rules follow from that and are load-bearing:

- **The same English sentence is the same key everywhere.** Reusing a sentence costs nothing, and the
  alternative — two keys with the same English — is how translations drift apart.
- **Do not edit the English text of an existing key to change its meaning.** The key would still be
  `L_Ready_type_to_search_b14c5359`, and every other place using it would change with it.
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
Chinese, and the two runtime overrides below still translate the editor submenu and the toolbar, but every command
the command table itself renders (menu ScreenTips, Tools > Options > Keyboard, the Messages and grid menus) falls
back to English.

## The language that is actually shown (decision)

Two mechanisms pick a language, and they are not the same one:

- **The catalogue** follows `SQLEXTENDED_LANG`, then the **Interface language** setting (General tab: follow
  SSMS / English / 中文), then `CurrentUICulture`, `CurrentCulture`, `InstalledUICulture`. The setting is read
  once in `SsmsSchemaViewerPackage.InitializeAsync`, before any command builds its caption, because a window's
  XAML text is fixed when the window loads — so changing it takes effect at the next start of SSMS, which is
  what the label beside the combo says. `SQLEXTENDED_LANG` stays ahead of it, for tests and scratch runs.
- **The command table** still follows the shell's UI culture: the shell loads the satellite assembly for the
  culture SSMS runs in, and there is no supported way for a `pkgdef`-deployed package to select a different
  satellite culture at run time. What a package can do is change the text of **its own** merged commands after the
  merge, and the extension does, by two different routes:
  - every editor-context-menu command is registered as an `OleMenuCommand` and its button carries the
    `TextChanges` command flag, so the shell asks for the caption on each display and `OleMenuCommand.Text`
    supplies the setting's language (`Localization/LocalizedCommand.cs`).
  - the toolbar is not covered reliably by that route (the `TextChanges` flag is honoured for menus; toolbar
    controls have long been reported not to ask for it), so `Localization/CommandBarLocalizer.cs` patches the
    merged `SQLExtended` toolbar's `Caption`/`TooltipText` through DTE `CommandBars`; it matches a control by the
    caption the shell rendered, in either language, and writes only when that caption does not already speak the
    setting's language. The command table remains the source of the keyboard shortcuts, the menu ScreenTips and
    everything the overrides do not name (the top-level menu title, the Messages and grid context menus).
  - The toolbar caption override was verified on SSMS 22 (the label repaints immediately and Chinese survives the
    COM round-trip); the menu path is the documented `TextChanges`/QueryStatus channel and has no separate
    runtime check.

**Decision: the window text and the commands named above are a user choice; the rest of the shell stays in
SSMS's UI language.** Selecting a third culture's command table is not supported, so a language with no satellite
still gets the shell's table text everywhere the overrides do not reach. The `.vsct` change needs the
`Menus.ctmenu` version bump and the one-time shell re-merge described in `SQLExtended/CLAUDE.md`; replacing the DLL
alone leaves the old table — and the old captions — in place.

The visible consequence, worth knowing before reporting it as a bug: **English SSMS + Interface language 中文
gives Chinese window content, a Chinese editor right-click submenu and Chinese toolbar captions/ScreenTips**; the
top-level "SQLExtended" menu title is the shell's rendering, and menu item ScreenTips stay English until the shell
runs in a culture with a satellite. The toolbar ScreenTip is written through the same control property as the
caption; the caption's repaint was verified on SSMS 22, the ScreenTip itself was not (there was no installed
build to observe).

**The standalone Schema Compare shell follows the OS culture, not the setting.** It is a separate process with
no settings dialog of its own and does not load the extension's settings file, so it keeps the pre-setting
behaviour: Chinese on a Chinese Windows, English otherwise.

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

## The `zh-CN` command table is a parallel copy, and it drifts silently

`SsmsSchemaViewerPackage.zh-CN.vsct` is not a translation overlay: it is the whole command table again, compiled
to the same `Menus.ctmenu` resource name alongside the English one, so **a new command has to be added to both
files** — the `Button`, its `IDSymbol`, every `CommandPlacement`, every `KeyBinding`, and its icon.

`LocalizationTests.Vsct_zh_cn_is_fully_translated` compares the **text elements** only, in document order. A
forgotten `Button` shows up as a count difference (two texts short), which is how the 2026-12-10 merge caught
Execute Current Statement. **Nothing catches the rest**, because the Chinese table compiles either way — it
defines only what it references, so a missing icon, placement or shortcut is not a build error, just a command
that looks different in the Chinese UI. That merge repair found three such gaps accumulated over previous
merges: Insert Semicolons had no icon (the Chinese file had no `guidImages` bitmap strip at all — the sprite
lives in `Resources\icons\command-icons.png`), the SQL History toolbar placement was absent, and Execute Current
Statement was missing outright.

So after touching either `.vsct`, compare the structure, not just the test result: the counts of `Button`,
`Icon`, `CommandPlacement`, `KeyBinding` and `IDSymbol`, and the `(id, parent)` pairs of the placements, must
match between the two files.

## What is deliberately not translated

- **SQL itself**: keywords, identifiers, bracket quoting, generated DDL, the temp-table tab's script.
- **Product and platform names**: SQLExtended, SSMS, SQL Server, Azure, Microsoft Entra, Excel, Windows.
- **Paths, URLs, registry keys, file filters** (`SQL script (*.sql)|*.sql` keeps its extension names).
- **Exception text** (`ex.Message`), server error messages and anything read back from the database.
- **Log file text** (`SQLExtendedLog`, `server-grouping.log`) and undo-context names
  (`dte.UndoContext.Open("Format SQL …")`): neither is interface text, and translating the latter would rename
  the undo step the user sees.
- **The `SQLExtended` message-box title**: the brand, not a sentence.

## Text that is data, not interface

The whole interface is Chinese: every window, dialog, menu, tool window, status line, grid header, row text and
message box, including the compare engine's warnings and progress lines. What stays English below stays English
*because translating it would break something*, not because nobody got to it.

- **SQL and anything the server reads back**: keywords, identifiers, generated DDL, the temp-table script, the
  `--` comments inside a generated script (that script is meant to be pasted into a migration), `ex.Message`,
  msdb's own job-step error text, and the replication states the DMVs return (`NOT_JOINED`, `RESOLVING`,
  `SYNCHRONIZED`) — the dashboards translate the *labels around* those values, not the values.
- **Identity strings that code compares**: VS classification type names (`SQLExtended Comment (alert)`,
  `SQLExtended Rainbow Parenthesis 1`), MEF `[Name(...)]` and content-type names, the Object Explorer folder
  names matched against SSMS's tree (`System Databases`, `Stored Procedures`), `SchemaCache`'s `ObjectName`/
  `ColumnName` match locations, the replication diagnostics' `Area` values (sort key and test fixture), and the
  tab-colour marker comments written into a query file.
- **Data catalogues**: the SQL Server build list (`Monitoring/Performance/SqlBuildData.cs`), the
  `sys.configurations` option names and DMV column names shown in the performance cards, the SQL
  keyword/function/hint catalogues' syntax templates and argument names, and `sysjobsteps`-style identifiers.
- **The statistics parser** (`SQLExtended/Statistics/`, vendored — do not edit) and its table headers.
- **The VSIX manifest's display name and description** (Add/Remove Programs and the installer).
- **Logs and developer output**: `SQLExtendedLog`, `ActivityLog`, `Debug.WriteLine`, the server-grouping probe
  file, and the SchemaExporter console output.
- **Paths, URLs, file filters, registry keys, and the `Documents\SQLExtended\Cast Lists` folder** — the folder
  is on disk, so it keeps its English name even though every label around it says 转换列表.
- **Undo-context names** (`Format SQL (SQLExtended)`): translating them renames the undo step the user sees —
  and the Settings dialog's examples (`UPPER`, `lower`, `CREATE`, `ALTER`), which show what an option does.

### Traps found while doing it

Each of these was an English string used as an *identity*, where translating it would have silently changed
behaviour rather than appearance. They are why the sweep had to read the code, not just grep it.

- **Replication subscription health** compared `Status == "Inactive"` on a *display* string, so a translated
  label would have stopped the "inactive subscription" rule from ever firing. The row now carries a
  `ReplSubscriptionStatus StatusKind` enum: the enum drives the rule and the brush converter, `Status` is display
  text only, and `ReplMonitorControl.xaml` binds `StatusKind` for colour.
- **The completion list's Snippets filter** was found by `item.Filters[0].DisplayText == "Snippets"`, and a
  duplicate `CompletionFilter` instance gave one concept two filter buttons. The filter is now a singleton
  compared by `ReferenceEquals`, which is what the VS SDK documents.
- **Formatter presets**: a *saved* preset's name is data (persisted and compared by name), so it stays as typed;
  only the two built-in, never-saved defaults (`Casing only`, `Full format`) and the command menu entries are
  translated.
- **Schema Compare's object-type filter** excludes objects by `Type + ":" + DisplayName` using the enum name, so
  the type *label* (`TypeLabel`) was translated without touching the key.

### One term, one translation

`Cast List` (the file) is 转换列表; the `Cast` button is “执行”; `ScriptCast` (the feature) keeps its name, as do
SQLExtended, SSMS and SQL Server. `Snippets` is 代码片段, `Environment Tabs` is 选项卡颜色, `Qualify Columns` is
列名限定, `Align On` is 对齐. A product name inside a sentence is left alone: `SQLExtended → ScriptCast 会在…`.

## Tests

`SQLExtended.Tests/LocalizationTests.cs` guards the catalogue: key sets match, no value is empty, every key
named in XAML (`{loc:Loc …}`) and in code (`Loc.Instance[…]` / `Loc.Instance.Format(…)`) exists, and the
Chinese command table carries the same number of text elements as the English one, none of them empty, none of
them still English except the product names that are meant to stay.

Two sweeps keep the interface from drifting back to English, and they are written against *shapes*, so a new
feature that copies an existing one is caught:

- `No_user_visible_text_is_left_handed_in_code` fails on an English literal assigned or passed to
  `SetStatus`/`SetStatusBar`/`SetStatusBarText`, `CacheStatusBar.SetText`, `ShowNotice`, `StatusText.Text`,
  `PreviewHeader.Text`, `MessageBox.Show`, `VsShellUtilities.ShowMessageBox` (plain and interpolated), and on
  `Text`/`Caption`/`Header`/`ToolTip`/`Title`/`Content`/`Watermark`/`Label`/`Message` assignments in C#.
- `No_english_is_left_in_xaml_display_attributes` fails on an English sentence in `Text`/`Content`/`Header`/
  `ToolTip`/`Title`/`Watermark`/`Label` in any `.xaml`.

A shape neither test knows is still possible — `Detail`, `Area`, `Subject` or a `Verdict` property composed in a
model, for instance — so a new member that puts text on screen should get a shape here at the same time it gets
its strings. `SQLExtended.Tests/TestCulture.cs` pins the tests to `SQLEXTENDED_LANG=en`, so assertions written
against English output (the formatter, the compare engine, the diagnostics) do not depend on the machine's
culture.

# Command icons

`command-icons.png` is the sprite the VSCT command table points at for every toolbar button,
context-menu item and the Customize > Add Command list. `../icon.png` (128×128) is the VSIX
`<Icon>` and `product-icon-32.png` (32×32) is the small package mark.

The glyphs come from [Lucide](https://lucide.dev) 0.468.0 (ISC). The upstream SVGs are
vendored unmodified under `lucide/`, and the licence is reproduced in [LICENSE.md](LICENSE.md).

## Sprite layout

One row, 35 cells of **32×32 px**, transparent background, strokes `#6E7681`, effectively
1.5 px at the 16 px display size and 3 px at 32 px.

VSCT's `<Bitmap>` takes a single file, so the strip is rendered at 32 px cells rather than
16 px: the shell downscales it for a 100% toolbar (line icons survive a 2× box filter well)
and can use the native 32 px cells at 200% DPI, which a 16 px strip cannot provide. Cell *n*
starts at `(n - 1) * 32` px. The order below is the exact `usedList` order in
`SsmsSchemaViewerPackage.vsct`; changing it means regenerating the strip and updating both
the `usedList` and the `IDSymbol` values.

| Cell | Sprite id | Lucide icon | Commands (command id) |
|-----:|-----------|-------------|-----------------------|
| 1 | `bmpRefresh` | `refresh-cw` | Refresh Schema Cache (`RefreshCacheCommandId`), Refresh All Databases (`RefreshAllCacheCommandId`) |
| 2 | `bmpSearch` | `search` | SQL Search (`SqlSearchCommandId`), Find in Results (`GridFindCommandId`) |
| 3 | `bmpHistory` | `history` | SQL History (`SqlHistoryCommandId`) |
| 4 | `bmpSettings` | `settings` | SQLExtended Settings... (`SQLExtendedSettingsCommandId`) |
| 5 | `bmpTable` | `table` | View Schema (`SchemaViewerCommandId`) |
| 6 | `bmpDefinition` | `file-code-2` | Open Definition (`OpenDefinitionCommandId`) |
| 7 | `bmpLocate` | `locate-fixed` | Locate in Object Explorer (`LocateInObjectExplorerCommandId`) |
| 8 | `bmpFormat` | `align-left` | Format SQL (`FormatSqlCommandId`) |
| 9 | `bmpFormatSelection` | `text-select` | Format Selection (`FormatSelectionCommandId`) |
| 10 | `bmpFormatWith` | `layers` | Format With... (`FormatWithCommandId`) |
| 11 | `bmpFormatOptions` | `sliders-horizontal` | Formatter... (`FormatOptionsCommandId`) |
| 12 | `bmpUppercase` | `case-upper` | Uppercase Keywords (`UppercaseKeywordsCommandId`) |
| 13 | `bmpBracketsOff` | `brackets` + slash | Remove Brackets (`RemoveBracketsCommandId`) — Lucide has no "remove brackets" glyph, so the generator adds one diagonal stroke |
| 14 | `bmpSemicolons` | `separator-horizontal` | Insert Semicolons (`InsertSemicolonsCommandId`) — closest generic "statement separator" metaphor |
| 15 | `bmpQualify` | `braces` | Qualify Columns (`QualifyColumnsCommandId`) |
| 16 | `bmpAlign` | `align-vertical-justify-center` | Align On... (`AlignOnCommandId`) |
| 17 | `bmpDatabase` | `database` | Schema Cache... (`SchemaCacheCommandId`) |
| 18 | `bmpTrash` | `trash-2` | Clear Schema Cache (`ClearCacheCommandId`) |
| 19 | `bmpSnippets` | `code-xml` | Snippets... (`SnippetsCommandId`) |
| 20 | `bmpLibrary` | `library` | Script Library (`ScriptLibraryCommandId`) |
| 21 | `bmpValidate` | `shield-check` | Validate Schema References (`SchemaValidateCommandId`) |
| 22 | `bmpCompare` | `git-compare` | Schema Compare (`SchemaCompareCommandId`) |
| 23 | `bmpCast` | `cast` | ScriptCast (`ScriptCastCommandId`) |
| 24 | `bmpChart` | `chart-no-axes-column` | Parse Statistics (`StatisticsCommandId`) |
| 25 | `bmpColumns` | `columns-3` | Go to Column... (`GoToColumnCommandId`) |
| 26 | `bmpSigma` | `sigma` | Grid Aggregates (`GridAggregatesCommandId`) |
| 27 | `bmpFilter` | `filter` | Copy as IN Filter (`CopyAsInFilterCommandId`) |
| 28 | `bmpInsertScript` | `file-input` | Script Results as INSERT (`ScriptResultsInsertCommandId`) |
| 29 | `bmpExcel` | `file-spreadsheet` | Export to Excel... (`ExportToExcelCommandId`) |
| 30 | `bmpActivity` | `activity` | Performance Monitor (`PerfMonitorCommandId`) |
| 31 | `bmpJobs` | `list-checks` | Agent Jobs (`JobsMonitorCommandId`) |
| 32 | `bmpOn` | `split` | Always On Monitor (`AgMonitorCommandId`) |
| 33 | `bmpReplication` | `git-fork` | Replication Monitor (`ReplMonitorCommandId`) |
| 34 | `bmpUpdate` | `download` | Check for Updates... (`CheckForUpdatesCommandId`) |
| 35 | `bmpPalette` | `palette` | Environment Tabs... (`EnvTabsCommandId`) |

Format Preset 1–5 and the tab-highlight swatches are deliberately not in the sprite: they are
`CommandWellOnly` / colour commands that never appear on the toolbar or the Customize list.

## Regenerating

```powershell
# Pillow is required; any Python 3.10+ works
python SQLExtended/Resources/icons/make-icons.py
```

The script renders the SVGs itself (no Inkscape/cairosvg), writes `command-icons.png`, the
128×128 `../icon.png` and `product-icon-32.png`, and `python make-icons.py --check-vsct`
verifies that the sprite order and every `<Icon>` in the `.vsct` still agree.

## VSCT wiring

Each `<Button>` carries `<Icon guid="guidImages" id="..." />` immediately after its `<Parent>`;
the sprite is declared once in `<Bitmaps>`, and `guidImages` plus the 35 `IDSymbol`s live in
`<Symbols>`. That is all the Customize dialog needs — it reads the command table's bitmap. Any
change here still requires bumping `[ProvideMenuResource("Menus.ctmenu", N)]` in
`SsmsSchemaViewerPackage.cs`; it is currently **8**.

Two scopes are outside this sprite: the top-level SQLExtended menu is built at runtime by
`MainMenuService` as DTE command-bar buttons (`msoButtonCaption`, no `Picture`), so it never
reads a VSCT icon; and `SsmsSchemaViewerPackage.zh-CN.vsct` is a separate translated command
table that has not been given the `<Bitmaps>` block. Both still show text only.
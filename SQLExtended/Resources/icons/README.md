# Command icons

`command-icons.png` is the sprite the VSCT command table points at for every toolbar button,
context-menu item and the Customize > Add Command list. `../icon.png` (128×128) is the VSIX
`<Icon>` and `product-icon-32.png` (32×32) is the small package mark.

The glyphs come from [Lucide](https://lucide.dev) 0.468.0 (ISC). The upstream SVGs are
vendored unmodified under `lucide/`, and the licence is reproduced in [LICENSE.md](LICENSE.md).

## Sprite layout

One row, 35 cells of **16×16 px**, strokes `#808080` on a transparent background. Cell *n*
starts at `(n - 1) * 16` px.

A command bitmap is the one image the shell never rescales: Learn ("Add icons to menu
commands") requires a height of 16 px and a width that is a multiple of 16, one icon per
16 px cell, and `<Bitmap>` has no attribute to declare any other cell size. A 32 px cell
strip is therefore read 16 px at a time — every button showed the top-left quadrant of its
own glyph, which is the "giant curve" / "giant check" clipping this sprite shipped once.
Each glyph is a Lucide 24-unit drawing rendered with `stroke-width` 1.5 units, i.e. exactly
1 px once the 8× supersampled canvas is downsampled. (The first 32 px strip used 2.25
units — 1.5 px at 16 px, a fat line — and, worse, showed only a fragment of it.)

### Colour and transparency

A `<Bitmap>` command icon is a single fixed image, so it cannot follow the theme. The VS
image-manifest schema (`Xml\Schemas\ImageManifest.xsd` under the VS install) knows only
`<Image Guid ID AllowColorInversion>` and `<Source Uri Background …>`; there is no
monochrome/tint entry, and the legacy `<Bitmap>` route does not read a manifest at all. The
colour is therefore a compromise: neutral mid grey `#808080`, about 3.5:1 against the dark
toolbar (`#2D2D30`) and 3.6:1 against the light one (`#F5F5F5`), which keeps 1 px strokes
visible on both themes but matches neither's text colour. Text-coloured icons per theme
would need image monikers (`IconIsMoniker` plus a catalog `.imagemanifest`), which this
extension does not use.

The background is transparent, 32 bpp — the documented and preferred form, where the alpha
channel carries transparency. The fully transparent pixels still carry magenta `#FF00FF`,
the documented 8-bit key, so a consumer that keys a colour out instead of honouring alpha
sees the key and not a black box. Cells are downsampled premultiplied, so neither key bleeds
into the antialiased rim.

The price of 16 px cells is high DPI: at 200% the shell stretches each 16 px cell to 32 px
and the icons are soft there. That is the trade for correct 100% DPI rendering; a 16 px
strip cannot also carry a 32 px source.

The order below is the exact `usedList` order in `SsmsSchemaViewerPackage.vsct`; changing it
means regenerating the strip and updating both the `usedList` and the `IDSymbol` values.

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
`SsmsSchemaViewerPackage.cs`; it is currently **9** (the 16 px cells above are what 8 → 9
delivered).

Two scopes are outside this sprite: the top-level SQLExtended menu is built at runtime by
`MainMenuService` as DTE command-bar buttons (`msoButtonCaption`, no `Picture`), so it never
reads a VSCT icon; and `SsmsSchemaViewerPackage.zh-CN.vsct` is a separate translated command
table that has not been given the `<Bitmaps>` block. Both still show text only.
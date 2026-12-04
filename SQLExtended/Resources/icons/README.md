# Command icons

Almost every command icon is an **image moniker**: a name from the Visual Studio image catalog
(`Microsoft.VisualStudio.Imaging.KnownImageIds`) that the shell draws as a monochrome glyph and
recolours for the active theme, so the icons follow the toolbar/menu text colour instead of
sitting at a fixed grey. A moniker is not an image file of ours — it is a GUID plus an integer id
resolved against the catalog VS itself ships.

One command still uses a `<Bitmap>` sprite cell, because the catalog has no sensible glyph for
it:

| Command | Why it stayed a bitmap |
|---------|------------------------|
| Insert Semicolons (`InsertSemicolonsCommandId`) | `KnownImageIds` has no semicolon, punctuation or delimiter glyph (only `Comma`, `Quote`, `BalanceBrace`); the closest readable generic metaphor is Lucide `separator-horizontal` |

`command-icons.png` is therefore one 16×16 cell today. `../icon.png` (128×128) is still the VSIX
`<Icon>` and `product-icon-32.png` (32×32) the small package mark; neither is a command icon.

## Monikers

A moniker icon is two pieces in `SsmsSchemaViewerPackage.vsct`:

```xml
<Icon guid="guidVsImageCatalog" id="FormatDocument" />
<CommandFlag>IconIsMoniker</CommandFlag>
```

`guidVsImageCatalog` is the catalog's fixed GUID,
`{ae27a6b0-e345-4288-96df-5eaf394ee369}`, declared in `<Symbols>` with one `IDSymbol` per
moniker; the value is the decimal id `KnownImageIds` defines for that name. The image catalog is
`Microsoft.VisualStudio.ImageCatalog` (a compile-time reference is *not* needed — the .vsct only
needs the names and ids), and the same table is readable on a dev box from
`Common7\IDE\CommonExtensions\Platform\Shell\Microsoft.VisualStudio.ImageCatalog.imagemanifest`
and from `Microsoft.VisualStudio.ImageCatalog.dll` (`KnownImageIds` constants).

Why monikers and not coloured bitmaps: a `<Bitmap>` command icon is one fixed image, and the VS
image-manifest schema (`Xml\Schemas\ImageManifest.xsd` under the VS install) knows only
`<Image Guid ID AllowColorInversion>` — there is no monochrome/tint entry, so a bitmap strip can
never follow the theme. Monochrome catalog glyphs are recoloured by the shell per theme, which is
what makes them match the surrounding text. A bitmap cell is still fixed `#808080`, chosen (when
the sprite was larger) as about 3.5:1 against the dark toolbar `#2D2D30` and 3.6:1 against the
light one `#F5F5F5` — visible on both, matching neither.

### Command table

Every monochrome row is `<Icon guid="guidVsImageCatalog" id="…">` plus
`<CommandFlag>IconIsMoniker</CommandFlag>`; the last row is the one `<Bitmap>` cell. Names and
ids are what `make-icons.py` verifies.

| Command (command id) | Moniker | Catalog id |
|----------------------|---------|-----------:|
| View Schema (`SchemaViewerCommandId`) | `Table` | 3032 |
| Open Definition (`OpenDefinitionCommandId`) | `GoToDefinition` | 1421 |
| Locate in Object Explorer (`LocateInObjectExplorerCommandId`) | `SQLServerObjectExplorer` | 3650 |
| Format SQL (`FormatSqlCommandId`) | `FormatDocument` | 1318 |
| Format Selection (`FormatSelectionCommandId`) | `FormatSelection` | 1321 |
| Format With... (`FormatWithCommandId`) | `FormattingToolbar` | 1322 |
| Uppercase Keywords (`UppercaseKeywordsCommandId`) | `MatchCase` | 4005 |
| Remove Brackets (`RemoveBracketsCommandId`) | `BalanceBrace` | 260 |
| Qualify Columns (`QualifyColumnsCommandId`) | `ColumnLink` | 553 |
| Align On... (`AlignOnCommandId`) | `AlignLeft` | 147 |
| Formatter... (`FormatOptionsCommandId`) | `CommandUIOption` | 566 |
| Snippets... (`SnippetsCommandId`) | `Snippet` | 2852 |
| Refresh Schema Cache (`RefreshCacheCommandId`) | `Refresh` | 2527 |
| Refresh All Databases (`RefreshAllCacheCommandId`) | `DatabaseModelRefresh` | 841 |
| Clear Schema Cache (`ClearCacheCommandId`) | `Trash` | 4008 |
| Schema Cache... (`SchemaCacheCommandId`) | `Database` | 826 |
| SQL Search (`SqlSearchCommandId`) | `Search` | 2699 |
| Validate Schema References (`SchemaValidateCommandId`) | `ValidateDocument` | 3320 |
| Schema Compare (`SchemaCompareCommandId`) | `CompareSchemas` | 575 |
| ScriptCast (`ScriptCastCommandId`) | `RunAll` | 3974 |
| SQL History (`SqlHistoryCommandId`) | `History` | 1499 |
| Script Library (`ScriptLibraryCommandId`) | `Library` | 1697 |
| Parse Statistics (`StatisticsCommandId`) | `Statistics` | 2921 |
| Performance Monitor (`PerfMonitorCommandId`) | `ActivityMonitor` | 25 |
| Always On Monitor (`AgMonitorCommandId`) | `Cluster` | 514 |
| Agent Jobs (`JobsMonitorCommandId`) | `TaskList` | 3063 |
| Replication Monitor (`ReplMonitorCommandId`) | `SyncServer` | 3024 |
| SQLExtended Settings... (`SQLExtendedSettingsCommandId`) | `Settings` | 2767 |
| Environment Tabs... (`EnvTabsCommandId`) | `ColorPalette` | 539 |
| Check for Updates... (`CheckForUpdatesCommandId`) | `StatusUpdateAvailable` | 3970 |
| Script Results as INSERT (`ScriptResultsInsertCommandId`) | `ExportScript` | 1195 |
| Grid Aggregates (`GridAggregatesCommandId`) | `AutoSum` | 247 |
| Find in Results (`GridFindCommandId`) | `QuickFind` | 2477 |
| Go to Column... (`GoToColumnCommandId`) | `Column` | 543 |
| Copy as IN Filter (`CopyAsInFilterCommandId`) | `Filter` | 1242 |
| Export to Excel... (`ExportToExcelCommandId`) | `ExcelWorksheetView` | 1160 |
| **Insert Semicolons** (`InsertSemicolonsCommandId`) | **bitmap `bmpSemicolons`** | — |

Format Preset 1–5 and the tab-highlight swatches carry no icon at all: they are `CommandWellOnly`
/ colour commands that never appear on the toolbar or the Customize list.

## The bitmap cell

One row, one cell of **16×16 px**, stroke `#808080` on a transparent background. A command bitmap
is the one image the shell never rescales: Learn ("Add icons to menu commands") requires a height
of 16 px and a width that is a multiple of 16, one icon per 16 px cell, and `<Bitmap>` has no
attribute to declare any other cell size. A 32 px cell strip is read 16 px at a time — every
button showed the top-left quadrant of its own glyph, the "giant curve" / "giant check" clipping
this sprite shipped once. The glyph is a Lucide 24-unit drawing rendered with `stroke-width` 1.5
units, i.e. exactly 1 px once the 8× supersampled canvas is downsampled.

The background is transparent, 32 bpp — the documented and preferred form, where the alpha
channel carries transparency. The fully transparent pixels still carry magenta `#FF00FF`, the
documented 8-bit key, so a consumer that keys a colour out instead of honouring alpha sees the
key and not a black box. Cells are downsampled premultiplied, so neither key bleeds into the
antialiased rim.

At 200% DPI the shell stretches the 16 px cell to 32 px and that one icon is soft there; a 16 px
strip cannot carry a 32 px source. The monikers do not have that problem — the catalog serves the
theme- and DPI-appropriate variant itself.

The glyphs come from [Lucide](https://lucide.dev) 0.468.0 (ISC). The upstream SVGs are vendored
unmodified under `lucide/`, and the licence is reproduced in [LICENSE.md](LICENSE.md). The rest of
the vendored set is no longer drawn into the sprite (the commands moved to monikers); the files
stay as the source for the next bitmap cell.

## Regenerating

```powershell
# Pillow is required; any Python 3.10+ works
python SQLExtended/Resources/icons/make-icons.py
python SQLExtended/Resources/icons/make-icons.py --check-vsct
```

The script renders the SVGs itself (no Inkscape/cairosvg), writes `command-icons.png`, the
128×128 `../icon.png` and `product-icon-32.png`. `--check-vsct` fails when

* `usedList` differs from the sprite order in `ICONS` (currently `bmpSemicolons`),
* a command in `MONIKERS` lacks its `<Icon guid="guidVsImageCatalog">` or its `IconIsMoniker` flag,
* a catalog `IDSymbol` value differs from the id `MONIKERS` records for that name,
* the bitmap command lost `bmpSemicolons` or wrongly carries `IconIsMoniker`.

The moniker tables in `make-icons.py` and in the two `.vsct` files are kept in step by hand; the
check is what makes a drift loud.

## VSCT wiring

`guidImages` and one `IDSymbol` (`bmpSemicolons`, value 1) live in `<Symbols>`, the sprite is
declared once in `<Bitmaps>` with `usedList="bmpSemicolons"`, and `guidVsImageCatalog` holds the
36 moniker `IDSymbol`s. Any change here still requires bumping
`[ProvideMenuResource("Menus.ctmenu", N)]` in `SsmsSchemaViewerPackage.cs`; it is currently
**10** (9 → 10 delivered the monikers and the single-cell sprite).

`SsmsSchemaViewerPackage.zh-CN.vsct` carries the same monikers, so the Chinese command table now
shows the same theme-following icons; it has no `<Bitmaps>` block and therefore no icon on Insert
Semicolons (text-only, as every command was there before). Its `ButtonText`/`ToolTipText` element
counts are unchanged, which is what `LocalizationTests` checks.

Compile-check a `.vsct` without a full build (`VSCT.exe` ships in the
`Microsoft.VSSDK.BuildTools` package under `tools\vssdk\bin`, includes under `tools\vssdk\inc`):

```powershell
VSCT.exe SsmsSchemaViewerPackage.vsct out.cto -I<...>\tools\vssdk\inc
```

Two things are outside this sprite. The top-level SQLExtended menu is built at runtime by
`MainMenuService` as DTE command-bar buttons (`msoButtonCaption`, no `Picture`), so it reads no
VSCT icon — and because the shell appends a command's live binding to a toolbar button's
ScreenTip, that code sets `ShortcutText` only for a tooltip that does not already name the chord;
the `.vsct` `ToolTipText` therefore carries no hard-coded `(Ctrl+…)` suffix for a toolbar command.
#!/usr/bin/env python3
"""Generate SQLExtended's command sprite and product icon.

Almost every command icon is now an *image moniker*: a name from the Visual Studio image
catalog (``Microsoft.VisualStudio.Imaging.KnownImageIds``) that the shell draws as a monochrome
glyph and recolours for the active theme.  A moniker cannot be generated here; it is a
``<GuidSymbol name="guidVsImageCatalog">`` IDSymbol in the .vsct plus ``IconIsMoniker`` on the
button.  Only a command the catalog has no sensible glyph for keeps a ``<Bitmap>`` cell, and
today that is one command: Insert Semicolons (``bmpSemicolons``).

The sprite that remains is one row of 16x16 cells: a command bitmap is 16 px high and a
multiple of 16 px wide, with one icon per cell (Learn, "Add icons to menu commands"), so cell
*n* starts at ``(n - 1) * 16`` px and the shell never scales it at 100% DPI.  Each glyph is
drawn with a 1.5-unit stroke in Lucide's 24-unit viewBox, which is exactly 1 px once the 8x
supersampled canvas is downsampled to the 16 px cell.  The glyphs come from Lucide 0.468.0
(ISC, https://lucide.dev), vendored as SVG in ``Resources/icons/lucide``.  Run with Pillow
available::

    python make-icons.py                 # write command-icons.png, product-icon-32.png, ../icon.png
    python make-icons.py --check-vsct    # also verify moniker / bitmap / usedList wiring in the .vsct

The product mark is drawn in code below, not read from an SVG: it is the one asset a
contributor cannot regenerate from the vendored icon set.
"""

from __future__ import annotations

import argparse
import math
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
LUCIDE = HERE / "lucide"
VSCT = HERE.parent.parent / "SsmsSchemaViewerPackage.vsct"

CELL = 16           # a VS command bitmap is 16x16 per cell; VSCT <Bitmap> takes one file
SUPERSAMPLE = 8     # render at 8x and downsample, so no glyph is drawn with aliased edges
STROKE_UNITS = 1.5  # in Lucide's 24-unit viewBox -> exactly 1 px at the 16 px cell
COLOR = (0x80, 0x80, 0x80, 0xFF)  # neutral mid grey, legible on the dark and the light toolbar
# A command bitmap is a single fixed image, so this colour cannot follow the theme (the VS
# image-manifest schema has no monochrome/tint entry; <Image> only knows AllowColorInversion).
# That is why the icons are monikers now and this sprite is down to the one command the catalog
# cannot express.  Fully transparent pixels still carry the documented 8-bit colour key,
# magenta: a 32-bit consumer uses the alpha channel, and anything that keys a colour out gets
# magenta, not black.
TRANSPARENT = (0xFF, 0x00, 0xFF, 0x00)

# Sprite order.  This list is the single source of truth for both the strip and the VSCT
# usedList/IDSymbol order; --check-vsct fails if the command table drifts from it.
# (IDSymbol name, Lucide file stem, commands that use the cell)
ICONS = [
    ("bmpSemicolons", "separator-horizontal", "Insert Semicolons"),
]

# Commands on a theme-aware image moniker: VSCT command id -> (KnownImageIds name, catalog id).
# The id is the decimal <IDSymbol value> the .vsct must carry; --check-vsct compares the two,
# so a moniker renamed (or a picture swapped for a bitmap) fails the check instead of shipping.
MONIKERS = {
    "SchemaViewerCommandId": ("Table", 3032),
    "OpenDefinitionCommandId": ("GoToDefinition", 1421),
    "LocateInObjectExplorerCommandId": ("SQLServerObjectExplorer", 3650),
    "FormatSqlCommandId": ("FormatDocument", 1318),
    "FormatSelectionCommandId": ("FormatSelection", 1321),
    "FormatWithCommandId": ("FormattingToolbar", 1322),
    "UppercaseKeywordsCommandId": ("MatchCase", 4005),
    "RemoveBracketsCommandId": ("BalanceBrace", 260),
    "QualifyColumnsCommandId": ("ColumnLink", 553),
    "AlignOnCommandId": ("AlignLeft", 147),
    "FormatOptionsCommandId": ("CommandUIOption", 566),
    "SnippetsCommandId": ("Snippet", 2852),
    "RefreshCacheCommandId": ("Refresh", 2527),
    "RefreshAllCacheCommandId": ("DatabaseModelRefresh", 841),
    "ClearCacheCommandId": ("Trash", 4008),
    "SchemaCacheCommandId": ("Database", 826),
    "SqlSearchCommandId": ("Search", 2699),
    "SchemaValidateCommandId": ("ValidateDocument", 3320),
    "SchemaCompareCommandId": ("CompareSchemas", 575),
    "ScriptCastCommandId": ("RunAll", 3974),
    "SqlHistoryCommandId": ("History", 1499),
    "ScriptLibraryCommandId": ("Library", 1697),
    "StatisticsCommandId": ("Statistics", 2921),
    "PerfMonitorCommandId": ("ActivityMonitor", 25),
    "AgMonitorCommandId": ("Cluster", 514),
    "JobsMonitorCommandId": ("TaskList", 3063),
    "ReplMonitorCommandId": ("SyncServer", 3024),
    "SQLExtendedSettingsCommandId": ("Settings", 2767),
    "EnvTabsCommandId": ("ColorPalette", 539),
    "CheckForUpdatesCommandId": ("StatusUpdateAvailable", 3970),
    "ScriptResultsInsertCommandId": ("ExportScript", 1195),
    "GridAggregatesCommandId": ("AutoSum", 247),
    "GridFindCommandId": ("QuickFind", 2477),
    "GoToColumnCommandId": ("Column", 543),
    "CopyAsInFilterCommandId": ("Filter", 1242),
    "ExportToExcelCommandId": ("ExcelWorksheetView", 1160),
}

# The commands still on the sprite: VSCT command id -> sprite id.  Kept here so --check-vsct
# can prove the button kept its bitmap <Icon> and did not silently become a moniker.
BITMAP_ICONS = {
    "InsertSemicolonsCommandId": "bmpSemicolons",
}

# ---------------------------------------------------------------------------------------
# A small SVG subset renderer: Lucide files only use paths, circles, lines, polylines,
# polygons and plain rects, all in a 24x24 viewBox with round caps/joins.  Rendering them
# ourselves keeps the generator dependency-free beyond Pillow (no cairosvg/Inkscape).
# ---------------------------------------------------------------------------------------

_NUM = re.compile(r"[-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?")


class _Cursor:
    def __init__(self, text: str) -> None:
        self.text = text
        self.i = 0

    def _skip(self) -> None:
        while self.i < len(self.text) and self.text[self.i] in " \t\r\n,":
            self.i += 1

    def eof(self) -> bool:
        self._skip()
        return self.i >= len(self.text)

    def peek(self) -> str:
        self._skip()
        return self.text[self.i]

    def command(self) -> str:
        self._skip()
        c = self.text[self.i]
        self.i += 1
        return c

    def number(self) -> float:
        self._skip()
        m = _NUM.match(self.text, self.i)
        if not m:
            raise ValueError(f"bad number at {self.i}: {self.text[self.i:self.i + 20]!r}")
        self.i = m.end()
        return float(m.group())

    def flag(self) -> bool:
        self._skip()
        c = self.text[self.i]
        if c not in "01":
            raise ValueError(f"bad arc flag at {self.i}: {c!r}")
        self.i += 1
        return c == "1"


def _cubic(p0, p1, p2, p3, steps=32):
    out = []
    for i in range(1, steps + 1):
        t = i / steps
        u = 1.0 - t
        out.append((
            u * u * u * p0[0] + 3 * u * u * t * p1[0] + 3 * u * t * t * p2[0] + t * t * t * p3[0],
            u * u * u * p0[1] + 3 * u * u * t * p1[1] + 3 * u * t * t * p2[1] + t * t * t * p3[1],
        ))
    return out


def _quadratic(p0, p1, p2, steps=24):
    out = []
    for i in range(1, steps + 1):
        t = i / steps
        u = 1.0 - t
        out.append((
            u * u * p0[0] + 2 * u * t * p1[0] + t * t * p2[0],
            u * u * p0[1] + 2 * u * t * p1[1] + t * t * p2[1],
        ))
    return out


def _arc(p0, rx, ry, phi_deg, large, sweep, p1):
    """Endpoint-parameterised SVG arc -> polyline (excluding p0, including p1)."""
    if p0 == p1:
        return []
    rx, ry = abs(rx), abs(ry)
    if rx == 0 or ry == 0:
        return [p1]

    phi = math.radians(phi_deg)
    cos_phi, sin_phi = math.cos(phi), math.sin(phi)
    dx, dy = (p0[0] - p1[0]) / 2.0, (p0[1] - p1[1]) / 2.0
    x1p = cos_phi * dx + sin_phi * dy
    y1p = -sin_phi * dx + cos_phi * dy

    lam = (x1p * x1p) / (rx * rx) + (y1p * y1p) / (ry * ry)
    if lam > 1:
        rx *= math.sqrt(lam)
        ry *= math.sqrt(lam)

    denom = rx * rx * y1p * y1p + ry * ry * x1p * x1p
    numer = rx * rx * ry * ry - rx * rx * y1p * y1p - ry * ry * x1p * x1p
    coef = math.sqrt(max(0.0, numer / denom)) if denom else 0.0
    if large == sweep:
        coef = -coef
    cxp = coef * (rx * y1p / ry)
    cyp = coef * (-ry * x1p / rx)
    cx = cos_phi * cxp - sin_phi * cyp + (p0[0] + p1[0]) / 2.0
    cy = sin_phi * cxp + cos_phi * cyp + (p0[1] + p1[1]) / 2.0

    def angle(ux, uy, vx, vy):
        dot = ux * vx + uy * vy
        det = ux * vy - uy * vx
        return math.atan2(det, dot)

    ux, uy = (x1p - cxp) / rx, (y1p - cyp) / ry
    vx, vy = (-x1p - cxp) / rx, (-y1p - cyp) / ry
    theta1 = angle(1.0, 0.0, ux, uy)
    dtheta = angle(ux, uy, vx, vy)
    if not sweep and dtheta > 0:
        dtheta -= 2 * math.pi
    elif sweep and dtheta < 0:
        dtheta += 2 * math.pi

    steps = max(8, int(math.ceil(abs(dtheta) / (math.pi / 32))))
    out = []
    for i in range(1, steps + 1):
        t = theta1 + dtheta * i / steps
        out.append((
            cx + rx * cos_phi * math.cos(t) - ry * sin_phi * math.sin(t),
            cy + rx * sin_phi * math.cos(t) + ry * cos_phi * math.sin(t),
        ))
    out[-1] = p1
    return out


def _path_subpaths(d: str):
    cur = _Cursor(d)
    subpaths = []
    pts = []
    cx = cy = 0.0
    sx = sy = 0.0
    prev_cmd = ""
    prev_ctrl = None
    cmd = ""
    closed = False

    def flush():
        nonlocal pts, closed
        if len(pts) >= 2:
            subpaths.append((pts, closed))
        pts = []
        closed = False

    while not cur.eof():
        c = cur.peek()
        if c.isalpha():
            cmd = cur.command()
        elif not cmd:
            raise ValueError(f"path does not start with a command: {d!r}")
        elif cmd in "Mm":
            cmd = "L" if cmd == "M" else "l"
        rel = cmd.islower()
        C = cmd.upper()

        if C == "Z":
            if pts:
                pts.append((sx, sy))
                closed = True
                flush()
            cx, cy = sx, sy
            prev_cmd = "Z"
            prev_ctrl = None
            cmd = ""
            continue

        if C == "M":
            x, y = cur.number(), cur.number()
            if rel:
                x, y = cx + x, cy + y
            flush()
            cx, cy = sx, sy = x, y
            pts = [(x, y)]
            prev_cmd, prev_ctrl = "M", None
            continue

        if C == "L":
            x, y = cur.number(), cur.number()
            if rel:
                x, y = cx + x, cy + y
            pts.append((x, y))
            cx, cy = x, y
            prev_cmd, prev_ctrl = "L", None
        elif C == "H":
            x = cur.number()
            x = cx + x if rel else x
            pts.append((x, cy))
            cx = x
            prev_cmd, prev_ctrl = "L", None
        elif C == "V":
            y = cur.number()
            y = cy + y if rel else y
            pts.append((cx, y))
            cy = y
            prev_cmd, prev_ctrl = "L", None
        elif C == "C":
            x1, y1, x2, y2, x, y = (cur.number() for _ in range(6))
            if rel:
                x1, y1, x2, y2, x, y = cx + x1, cy + y1, cx + x2, cy + y2, cx + x, cy + y
            pts += _cubic((cx, cy), (x1, y1), (x2, y2), (x, y))
            prev_ctrl = (x2, y2)
            cx, cy = x, y
            prev_cmd = "C"
        elif C == "S":
            x2, y2, x, y = (cur.number() for _ in range(4))
            if rel:
                x2, y2, x, y = cx + x2, cy + y2, cx + x, cy + y
            if prev_cmd in ("C", "S") and prev_ctrl:
                x1, y1 = 2 * cx - prev_ctrl[0], 2 * cy - prev_ctrl[1]
            else:
                x1, y1 = cx, cy
            pts += _cubic((cx, cy), (x1, y1), (x2, y2), (x, y))
            prev_ctrl = (x2, y2)
            cx, cy = x, y
            prev_cmd = "S"
        elif C == "Q":
            x1, y1, x, y = (cur.number() for _ in range(4))
            if rel:
                x1, y1, x, y = cx + x1, cy + y1, cx + x, cy + y
            pts += _quadratic((cx, cy), (x1, y1), (x, y))
            prev_ctrl = (x1, y1)
            cx, cy = x, y
            prev_cmd = "Q"
        elif C == "T":
            x, y = cur.number(), cur.number()
            if rel:
                x, y = cx + x, cy + y
            if prev_cmd in ("Q", "T") and prev_ctrl:
                x1, y1 = 2 * cx - prev_ctrl[0], 2 * cy - prev_ctrl[1]
            else:
                x1, y1 = cx, cy
            pts += _quadratic((cx, cy), (x1, y1), (x, y))
            prev_ctrl = (x1, y1)
            cx, cy = x, y
            prev_cmd = "T"
        elif C == "A":
            rx, ry, rot = cur.number(), cur.number(), cur.number()
            large, sweep = cur.flag(), cur.flag()
            x, y = cur.number(), cur.number()
            if rel:
                x, y = cx + x, cy + y
            pts += _arc((cx, cy), rx, ry, rot, large, sweep, (x, y))
            cx, cy = x, y
            prev_cmd, prev_ctrl = "A", None
        else:
            raise ValueError(f"unsupported path command {cmd!r} in {d!r}")

    flush()
    return subpaths


def _circle_points(cx, cy, rx, ry, steps=72):
    return [(cx + rx * math.cos(2 * math.pi * i / steps),
             cy + ry * math.sin(2 * math.pi * i / steps)) for i in range(steps)]


def _rounded_rect_points(x, y, w, h, rx, ry, steps=8):
    rx = min(rx, w / 2)
    ry = min(ry, h / 2)
    if rx <= 0 or ry <= 0:
        return [(x, y), (x + w, y), (x + w, y + h), (x, y + h)]
    corners = [(x + w - rx, y + ry, -90, 0), (x + w - rx, y + h - ry, 0, 90),
               (x + rx, y + h - ry, 90, 180), (x + rx, y + ry, 180, 270)]
    pts = []
    for ccx, ccy, a0, a1 in corners:
        for i in range(steps + 1):
            a = math.radians(a0 + (a1 - a0) * i / steps)
            pts.append((ccx + rx * math.cos(a), ccy + ry * math.sin(a)))
    return pts


def _points_attr(text):
    nums = [float(n) for n in re.findall(r"[-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?", text)]
    return list(zip(nums[0::2], nums[1::2]))


def _shapes(node, inherited_fill="none"):
    """Yield (points, closed, fill) for the SVG subset used by Lucide."""
    tag = node.tag.rsplit("}", 1)[-1]
    fill = node.get("fill", inherited_fill)
    if tag in ("svg", "g"):
        for child in node:
            yield from _shapes(child, fill)
        return
    if tag == "path":
        for pts, closed in _path_subpaths(node.get("d", "")):
            yield pts, closed, fill
    elif tag == "circle":
        cx, cy, r = float(node.get("cx", 0)), float(node.get("cy", 0)), float(node.get("r", 0))
        yield _circle_points(cx, cy, r, r), True, fill
    elif tag == "ellipse":
        cx, cy = float(node.get("cx", 0)), float(node.get("cy", 0))
        rx, ry = float(node.get("rx", 0)), float(node.get("ry", 0))
        yield _circle_points(cx, cy, rx, ry), True, fill
    elif tag == "line":
        yield [(float(node.get("x1", 0)), float(node.get("y1", 0))),
               (float(node.get("x2", 0)), float(node.get("y2", 0)))], False, "none"
    elif tag == "polyline":
        yield _points_attr(node.get("points", "")), False, fill
    elif tag == "polygon":
        yield _points_attr(node.get("points", "")), True, fill
    elif tag == "rect":
        x, y = float(node.get("x", 0)), float(node.get("y", 0))
        w, h = float(node.get("width", 0)), float(node.get("height", 0))
        rx = float(node.get("rx", node.get("ry", 0)))
        ry = float(node.get("ry", rx))
        yield _rounded_rect_points(x, y, w, h, rx, ry), True, fill


def render_cell(name: str, cell: int = CELL, supersample: int = SUPERSAMPLE) -> Image.Image:
    svg = LUCIDE / f"{name}.svg"
    if not svg.exists():
        raise FileNotFoundError(f"missing vendored icon: {svg}")
    root = ET.parse(svg).getroot()
    view_box = root.get("viewBox", "0 0 24 24").replace(",", " ").split()
    vx, vy, vw, vh = (float(v) for v in view_box)

    size = cell * supersample
    scale = min(size / vw, size / vh)
    ox = (size - vw * scale) / 2 - vx * scale
    oy = (size - vh * scale) / 2 - vy * scale
    stroke = max(1, int(round(STROKE_UNITS * scale)))

    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    draw = ImageDraw.Draw(canvas)

    def pixel(p):
        return (p[0] * scale + ox, p[1] * scale + oy)

    for pts_raw, closed, fill in _shapes(root):
        pts = [pixel(p) for p in pts_raw]
        if len(pts) < 2:
            continue
        if closed and pts[0] != pts[-1]:
            pts.append(pts[0])
        if fill not in ("none", "transparent", None) and len(pts) >= 3:
            draw.polygon(pts, fill=COLOR)
        draw.line(pts, fill=COLOR, width=stroke, joint="curve")
        for p in (pts[0], pts[-1]):
            r = stroke / 2
            draw.ellipse([p[0] - r, p[1] - r, p[0] + r, p[1] + r], fill=COLOR)

    return _downsample(canvas, cell)


def _downsample(canvas: Image.Image, cell: int) -> Image.Image:
    """Shrink the supersampled canvas to one cell and repaint the transparency key.

    The resize runs premultiplied ("RGBa"): a plain RGBA resize averages the RGB of
    transparent pixels into the antialiased rim, which draws a dark or magenta fringe
    around every glyph.  Repainting the fully transparent pixels with magenta afterwards
    costs nothing on a 32-bit consumer (alpha 0) and gives a colour-keying consumer the
    documented ``#FF00FF`` instead of black.
    """
    small = canvas.convert("RGBa").resize((cell, cell), Image.Resampling.LANCZOS).convert("RGBA")
    pixels = small.load()
    for y in range(cell):
        for x in range(cell):
            if pixels[x, y][3] == 0:
                pixels[x, y] = TRANSPARENT
    return small


def build_sprite() -> Image.Image:
    strip = Image.new("RGBA", (CELL * len(ICONS), CELL), TRANSPARENT)
    for index, (_, lucide_name, _) in enumerate(ICONS):
        strip.paste(render_cell(lucide_name), (index * CELL, 0))
    return strip


# ---------------------------------------------------------------------------------------
# Product mark: rounded tile #1F242C, cyan database cylinder, amber extend chevron.
# ---------------------------------------------------------------------------------------

TILE = (0x1F, 0x24, 0x2C, 255)
CYAN = (0x4F, 0xC3, 0xF7, 255)
CYAN_TOP = (0x7F, 0xD8, 0xFF, 255)
AMBER = (0xFF, 0xB7, 0x4D, 255)


def build_product(size: int) -> Image.Image:
    ss = 8
    s = size * ss
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)

    def px(x, y):
        return (int(round(x * s)), int(round(y * s)))

    # Tile
    radius = int(round(0.22 * s))
    draw.rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=TILE)

    # Cylinder body: straight sides, bottom ellipse, flat top covered by the top face.
    cx, rx, top, bottom, ry = 0.385, 0.195, 0.25, 0.75, 0.065
    body = [px(cx - rx, top), px(cx - rx, bottom)]
    steps = 48
    for i in range(1, steps + 1):
        a = math.radians(180 - 180 * i / steps)
        body.append(px(cx + rx * math.cos(a), bottom + ry * math.sin(a)))
    body.append(px(cx + rx, top))
    draw.polygon(body, fill=CYAN)

    # Disk separators, in the tile colour so they read as grooves.
    groove = max(1, int(round(0.026 * s)))
    for gy in (0.405, 0.595):
        pts = []
        for i in range(steps + 1):
            a = math.radians(180 - 180 * i / steps)
            pts.append(px(cx + rx * math.cos(a), gy + ry * math.sin(a)))
        draw.line(pts, fill=TILE, width=groove, joint="curve")
        for p in (pts[0], pts[-1]):
            r = groove / 2
            draw.ellipse([p[0] - r, p[1] - r, p[0] + r, p[1] + r], fill=TILE)

    # Top face
    draw.ellipse([px(cx - rx, top - ry), px(cx + rx, top + ry)], fill=CYAN_TOP)

    # Extend arrow: a solid block arrow in the accent, with a tile-coloured halo so it
    # visibly breaks out of the cylinder at 32 px (a thin stroked chevron blurred away).
    def arrow(colour, grow):
        x0, x1 = 0.535 - grow, 0.675 + grow
        y0, y1 = 0.464 - grow, 0.536 + grow
        draw.rounded_rectangle([px(x0, y0), px(x1, y1)], radius=max(1, int(0.024 * s)), fill=colour)
        tri = [(0.665 - grow, 0.415 - grow), (0.800 + grow, 0.500), (0.665 - grow, 0.585 + grow)]
        draw.polygon([px(*p) for p in tri], fill=colour)

    arrow(TILE, 0.032)
    arrow(AMBER, 0.0)

    return img.resize((size, size), Image.Resampling.LANCZOS)


# ---------------------------------------------------------------------------------------


def check_vsct() -> list[str]:
    if not VSCT.exists():
        return [f"VSCT not found: {VSCT}"]
    text = VSCT.read_text(encoding="utf-8")
    problems = []

    def button(command: str) -> str | None:
        m = re.search(rf'<Button\b[^>]*\bid="{re.escape(command)}"[^>]*>(.*?)</Button>', text, re.S)
        if not m:
            problems.append(f"{command}: no <Button>")
            return None
        return m.group(1)

    m = re.search(r'<Bitmap\b[^>]*usedList="([^"]*)"', text)
    if not m:
        problems.append("no <Bitmap ... usedList=...> found")
    else:
        used = [part.strip() for part in m.group(1).split(",") if part.strip()]
        expected = [icon[0] for icon in ICONS]
        if used != expected:
            problems.append(f"usedList order differs:\n  vsct:     {used}\n  expected: {expected}")

    m = re.search(r'<GuidSymbol name="guidVsImageCatalog"[^>]*>(.*?)</GuidSymbol>', text, re.S)
    catalog = dict(re.findall(r'<IDSymbol name="([^"]+)" value="(\d+)"', m.group(1))) if m else {}
    if not catalog:
        problems.append('no <GuidSymbol name="guidVsImageCatalog"> with IDSymbols found')

    for command, (moniker, value) in MONIKERS.items():
        body = button(command)
        if body is None:
            continue
        if f'<Icon guid="guidVsImageCatalog" id="{moniker}" />' not in body:
            problems.append(f'{command}: missing <Icon guid="guidVsImageCatalog" id="{moniker}">')
        if "<CommandFlag>IconIsMoniker</CommandFlag>" not in body:
            problems.append(f"{command}: missing <CommandFlag>IconIsMoniker</CommandFlag>")
        if catalog.get(moniker) != str(value):
            problems.append(f'{moniker}: vsct IDSymbol value {catalog.get(moniker)!r}, expected "{value}"')

    for command, icon in BITMAP_ICONS.items():
        body = button(command)
        if body is None:
            continue
        if f'<Icon guid="guidImages" id="{icon}" />' not in body:
            problems.append(f'{command}: missing bitmap <Icon id="{icon}">')
        if "IconIsMoniker" in body:
            problems.append(f"{command}: a bitmap must not carry IconIsMoniker")

    return problems


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check-vsct", action="store_true", help="verify moniker, bitmap and usedList wiring")
    args = parser.parse_args()

    if args.check_vsct:
        problems = check_vsct()
        for problem in problems:
            print(f"VSCT: {problem}")
        if problems:
            return 1
        print(f"VSCT: {len(MONIKERS)} monikers and {len(BITMAP_ICONS)} bitmap cell(s) match make-icons.py")

    sprite = build_sprite()
    sprite.save(HERE / "command-icons.png", optimize=True)

    icon128 = build_product(128)
    icon32 = build_product(32)
    icon128.save(HERE.parent / "icon.png", optimize=True)
    icon32.save(HERE / "product-icon-32.png", optimize=True)

    print(f"command-icons.png: {sprite.width}x{sprite.height}, {len(ICONS)} cells of {CELL}px")
    print(f"product-icon-32.png: {icon32.width}x{icon32.height}")
    print(f"../icon.png (VSIX Icon): {icon128.width}x{icon128.height}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
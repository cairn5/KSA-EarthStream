"""Static ~1600x1000 PNG previews of every viewer layer, with title, scale bar and legend
burned in, for posting in chat.

    D:\\KSAData\\venv\\Scripts\\python.exe tools\\viewer\\render_previews.py
    ... render_previews.py --layers noaa,ndsm --views pads

Writes D:\\KSAData\\previews\\viewer\\<view>_<layer>.png. Layers whose files have not finished
downloading (or that have nothing in a view) are skipped with a note. Tiles go through the
same on-disk cache as serve.py, so a later server run reuses them.
"""

import argparse
import datetime
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import numpy as np  # noqa: E402
from PIL import Image, ImageDraw, ImageFont  # noqa: E402

from viewerlib import cube, osm, style, webmerc  # noqa: E402
from viewerlib.sources import Catalogue, log  # noqa: E402
from viewerlib.tiles import TileService  # noqa: E402

W, H = 1600, 1000
BACKGROUND = (32, 34, 38, 255)

VIEWS = {
    # name: (title, lon, lat, zoom)
    "starbase": ("Starbase: pads and build site", -97.1700, 25.9920, 15),
    "pads": ("Starbase launch pads", -97.1550, 25.9960, 17),
    "gulf": ("Gulf of Mexico (west)", -97.0, 26.0, 7),
}

# Which layers to render in which view; baked pyramids are added to each view they cover
# a useful part of (MIN_BAKED_COVER), so a Starbase bake is not posted as a speck on the Gulf.
PLAN = {
    "starbase": ["noaa", "naip", "dem", "msh", "ndsm", "copdem", "osm", "pages"],
    "pads": ["noaa", "naip", "msh", "ndsm", "osm"],
    "gulf": ["landsat", "night", "pages"],
}

MIN_BAKED_COVER = 0.05
MAX_BAKED_BLUR = 8.0         # skip a bake whose finest texel is this many view pixels wide

# Overlays are drawn on a dimmed, desaturated imagery base so they have context.
BASE_FOR_OVERLAY = ["noaa", "naip", "landsat"]
NIGHT_BG = (0, 0, 0, 255)


def font(size, bold=False):
    for name in (("segoeuib.ttf" if bold else "segoeui.ttf"), "arial.ttf"):
        try:
            return ImageFont.truetype(os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts", name), size)
        except OSError:
            continue
    return ImageFont.load_default()


def view_lonlat(view):
    """(west, south, east, north) of a view's W x H window."""
    _, lon, lat, z = VIEWS[view]
    cx, cy = webmerc.world_pixel(lon, lat, z)
    scale = webmerc.TILE * (1 << z) / (2 * webmerc.ORIGIN)
    mx = (np.array([float(cx) - W / 2, float(cx) + W / 2]) / scale) - webmerc.ORIGIN
    my = webmerc.ORIGIN - (np.array([float(cy) + H / 2, float(cy) - H / 2]) / scale)
    lons, lats = webmerc.merc_to_lonlat(mx, my)
    return float(lons[0]), float(lats[0]), float(lons[1]), float(lats[1])


def cover_fraction(bounds_ll, view):
    """Share of a view's area (in mercator, i.e. on screen) inside a lon/lat box."""
    if bounds_ll is None:
        return 0.0
    v = view_lonlat(view)
    vx0, vy0 = webmerc.lonlat_to_merc(v[0], v[1])
    vx1, vy1 = webmerc.lonlat_to_merc(v[2], v[3])
    bx0, by0 = webmerc.lonlat_to_merc(bounds_ll[0], bounds_ll[1])
    bx1, by1 = webmerc.lonlat_to_merc(bounds_ll[2], bounds_ll[3])
    w = max(0.0, float(min(vx1, bx1) - max(vx0, bx0)))
    h = max(0.0, float(min(vy1, by1) - max(vy0, by0)))
    return w * h / float((vx1 - vx0) * (vy1 - vy0))


def baked_skip_reason(layer, view):
    """Why a baked layer is not worth a preview in this view, or None if it is."""
    share = cover_fraction(layer.bounds(), view)
    if share < MIN_BAKED_COVER:
        return f"covers {share:.1%} of the view"
    _, _, lat, z = VIEWS[view]
    blur = cube.texel_size_m(layer.current().max_level) / webmerc.ground_res(z, lat)
    if blur > MAX_BAKED_BLUR:
        return f"finest texel is {blur:.0f} view pixels wide"
    return None


def solid(colour):
    out = np.zeros((H, W, 4), np.uint8)
    out[:] = colour
    return out


def dimmed_base(tiles, cat, view):
    """Grey, darkened imagery under overlays (or plain background if none is available)."""
    _, lon, lat, z = VIEWS[view]
    img = solid(BACKGROUND)
    for lid in BASE_FOR_OVERLAY:
        layer = cat.get(lid)
        if layer is None or not layer.available():
            continue
        m, _ = tiles.mosaic(lid, lon, lat, z, W, H)
        if m[..., 3].any():
            grey = m[..., :3].astype(np.float32).mean(axis=2, keepdims=True) * 0.45
            m = np.concatenate([np.repeat(grey, 3, axis=2).astype(np.uint8), m[..., 3:]], axis=2)
            return style.over(img, m)
    return img


def draw_osm(img, cat, view):
    """Outline OSM footprints onto the RGBA image; returns (image, feature count)."""
    if not os.path.exists(cat.ctx.osm_path):
        return img, 0
    _, lon, lat, z = VIEWS[view]
    cx, cy = webmerc.world_pixel(lon, lat, z)
    x0, y0 = float(cx) - W / 2, float(cy) - H / 2
    gj = osm.load(cat.ctx.osm_path)
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer, "RGBA")    # "RGBA" blends each shape instead of overwriting
    count = 0
    # Big areas first so small footprints on top of them stay visible.
    draw_order = ["water", "coastline", "launchpad", "building", "structure", "tank"]

    def px(ring):
        xs, ys = webmerc.world_pixel(np.array([p[0] for p in ring]), np.array([p[1] for p in ring]), z)
        return list(zip((xs - x0).tolist(), (ys - y0).tolist()))

    for f in sorted(gj["features"], key=lambda f: draw_order.index(f["properties"]["category"])):
        hexc = osm.CATEGORY_STYLE[f["properties"]["category"]]
        rgb = tuple(int(hexc[i:i + 2], 16) for i in (1, 3, 5))
        g = f["geometry"]
        polys = [g["coordinates"]] if g["type"] == "Polygon" else g["coordinates"] if g["type"] == "MultiPolygon" else []
        for poly in polys:
            pts = px(poly[0])
            if len(pts) >= 3:
                d.polygon(pts, fill=rgb + (50,), outline=rgb + (255,), width=2)
                count += 1
        if g["type"] == "LineString" and len(g["coordinates"]) >= 2:
            d.line(px(g["coordinates"]), fill=rgb + (255,), width=2)
            count += 1
    return style.over(img, np.asarray(layer)), count


def nice_length(metres):
    """Largest 1/2/5 x 10^n not above `metres`."""
    p = 10 ** math.floor(math.log10(metres))
    return max(m * p for m in (1, 2, 5) if m * p <= metres)


def annotate(img, title, subtitle, view, legend=None, osm_legend=False):
    """Burn in title bar, scale bar and optional ramp/OSM legend."""
    _, lon, lat, z = VIEWS[view]
    im = Image.fromarray(img[..., :3].copy() if img.shape[2] == 4 else img, "RGB")
    d = ImageDraw.Draw(im, "RGBA")
    d.rectangle([0, 0, W, 58], fill=(0, 0, 0, 170))
    d.text((14, 6), title, font=font(24, True), fill=(255, 255, 255))
    d.text((14, 35), subtitle, font=font(15), fill=(200, 210, 220))

    # Scale bar (bottom left), true ground metres at the view centre.
    res = webmerc.ground_res(z, lat)
    length = nice_length(res * 260)
    bar = length / res
    d.rectangle([10, H - 52, 30 + bar, H - 10], fill=(0, 0, 0, 170))
    d.rectangle([20, H - 26, 20 + bar, H - 20], fill=(255, 255, 255))
    label = f"{length / 1000:g} km" if length >= 1000 else f"{length:g} m"
    d.text((20, H - 48), f"{label}   ({res:.2f} m/px, z{z})", font=font(14), fill=(255, 255, 255))

    if legend:
        x1, x0 = W - 20, W - 340
        d.rectangle([x0 - 10, H - 70, W - 10, H - 10], fill=(0, 0, 0, 170))
        stops = style.ramp(np.linspace(0, 1, x1 - x0), 0, 1, legend["ramp"])
        for i, c in enumerate(stops):
            d.line([(x0 + i, H - 44), (x0 + i, H - 30)], fill=tuple(int(v) for v in c))
        d.text((x0, H - 66), f"{legend['unit']}" + ("  (sqrt scale)" if legend.get("sqrt") else ""),
               font=font(14), fill=(255, 255, 255))
        d.text((x0, H - 28), f"{legend['lo']:g}", font=font(13), fill=(220, 220, 220))
        hi = f"{legend['hi']:g}"
        d.text((x1 - 8 * len(hi), H - 28), hi, font=font(13), fill=(220, 220, 220))
    if osm_legend:
        x = W - 560
        d.rectangle([x - 10, H - 40, W - 10, H - 10], fill=(0, 0, 0, 170))
        for cat_name, hexc in osm.CATEGORY_STYLE.items():
            rgb = tuple(int(hexc[i:i + 2], 16) for i in (1, 3, 5))
            d.rectangle([x, H - 31, x + 12, H - 19], fill=rgb)
            d.text((x + 16, H - 35), cat_name, font=font(14), fill=(255, 255, 255))
            x += 26 + int(d.textlength(cat_name, font=font(14)))
    return im


def render_one(tiles, cat, view, lid):
    """Returns (PIL image, note) or (None, reason)."""
    vtitle, lon, lat, z = VIEWS[view]
    stamp = datetime.date.today().isoformat()
    if lid == "osm":
        img, n = draw_osm(dimmed_base(tiles, cat, view), cat, view)
        if n == 0:
            return None, "no OSM features in view"
        sub = f"OSM extract 2026-12-12, {n} features  |  (c) OpenStreetMap contributors, ODbL  |  {stamp}"
        return annotate(img, f"OSM footprints - {vtitle}", sub, view, osm_legend=True), f"{n} features"

    layer = cat.get(lid)
    if layer is None:
        return None, "unknown layer"
    if not layer.available():
        return None, "no files yet (still downloading?)"
    m, _ = tiles.mosaic(lid, lon, lat, z, W, H)
    if not m[..., 3].any():
        return None, "no coverage in this view"
    if lid == "night":
        bg = solid(NIGHT_BG)
    elif layer.overlay:
        bg = dimmed_base(tiles, cat, view)
    else:
        bg = solid(BACKGROUND)
    img = style.over(bg, m)
    legend = layer.legend_info()
    if legend and lid == "ndsm":
        legend = dict(legend, sqrt=True)
    sub = "  |  ".join(part for part in (layer.attribution, layer.status(), stamp) if part)
    return annotate(img, f"{layer.title} - {vtitle}", sub, view, legend), layer.status()


def main():
    ap = argparse.ArgumentParser(description="Render static viewer previews.")
    ap.add_argument("--data", default=os.environ.get("EARTHSTREAM_DATA", r"D:\KSAData"))
    ap.add_argument("--out", default=None, help="default <data>\\previews\\viewer")
    ap.add_argument("--views", default=",".join(VIEWS), help="comma list of " + ",".join(VIEWS))
    ap.add_argument("--layers", default="", help="comma list of layer ids (default: the plan)")
    ap.add_argument("--pyramids", action="append", default=[], metavar="DIR",
                    help="extra folder of baked layers besides <data>\\pyramid (repeatable)")
    a = ap.parse_args()

    out = a.out or os.path.join(a.data, "previews", "viewer")
    os.makedirs(out, exist_ok=True)
    cat = Catalogue(a.data, a.pyramids)
    tiles = TileService(cat)
    baked = [layer for layer in cat.layers() if layer.group == "baked"]
    only = set(filter(None, a.layers.split(",")))

    written = 0
    for view in filter(None, a.views.split(",")):
        if view not in VIEWS:
            log(f"unknown view {view}")
            continue
        lids = list(PLAN[view])
        for b in baked:
            why = baked_skip_reason(b, view)
            if why is None:
                lids.append(b.id)
            elif not only or b.id in only:
                log(f"{view}/{b.id}: skipped - {why}")
        for lid in lids:
            if only and lid not in only:
                continue
            try:
                im, note = render_one(tiles, cat, view, lid)
            except Exception as e:  # noqa: BLE001 - one broken source must not stop the rest
                log(f"{view}/{lid}: FAILED {e!r}")
                continue
            if im is None:
                log(f"{view}/{lid}: skipped - {note}")
                continue
            path = os.path.join(out, f"{view}_{lid}.png")
            im.save(path, optimize=True)
            written += 1
            log(f"{view}/{lid}: wrote {path} ({note})")
    log(f"{written} previews in {out}")


if __name__ == "__main__":
    main()

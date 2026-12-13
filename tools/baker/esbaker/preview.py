"""PNG previews of baked pyramids: per-page contact sheets and stitched level mosaics.

Pages are drawn as stored (row 0 at the top). On face 3 that puts north up and east right.
"""
from __future__ import annotations

import os

import numpy as np
from PIL import Image, ImageDraw

from . import pack
from .pages import GUTTER, PAGE_SIZE, PAYLOAD, Page, page_for_latlon

POI = {  # where to centre previews, per layer (lat, lon)
    "starbase_noaa2022": (25.996142, -97.154738),   # Tower 1 (OSM centroid)
    "starbase_naip2024": (25.99706, -97.15807),     # Tower 2 / Pad B
    "gulf_landsat202507": (25.9961, -97.1544),
    "night_gibs2016": (29.76, -95.37),              # Houston
}


def open_packs(out_dir: str) -> dict:
    """{(face, level): PackReader} for every pack in a layer directory."""
    readers = {}
    for face in range(6):
        d = os.path.join(out_dir, f"f{face}")
        if os.path.isdir(d):
            for fn in os.listdir(d):
                if fn.startswith("L") and fn.endswith(".pack"):
                    readers[(face, int(fn[1:-5]))] = pack.PackReader(os.path.join(d, fn))
    return readers


def checker_composite(rgba: np.ndarray, cell: int = 8) -> np.ndarray:
    """RGBA over a grey checkerboard, so transparent areas are visible."""
    h, w = rgba.shape[:2]
    yy, xx = np.mgrid[0:h, 0:w]
    bg = np.where(((yy // cell) + (xx // cell)) % 2 == 0, 200, 150).astype(np.float32)
    a = rgba[..., 3:4].astype(np.float32) / 255.0
    return (rgba[..., :3] * a + bg[..., None] * (1 - a)).astype(np.uint8)


def page_tile(rgba: np.ndarray, label: str) -> Image.Image:
    img = Image.fromarray(checker_composite(rgba))
    d = ImageDraw.Draw(img)
    g0, g1 = GUTTER - 0.5, GUTTER + PAYLOAD - 0.5
    d.rectangle([g0, g0, g1, g1], outline=(255, 40, 40))   # payload boundary
    d.rectangle([0, PAGE_SIZE - 14, PAGE_SIZE, PAGE_SIZE], fill=(0, 0, 0))
    d.text((3, PAGE_SIZE - 13), label, fill=(255, 255, 255))
    return img


def contact_sheet(layer, readers, max_cols: int = 4) -> Image.Image | None:
    """One tile per level: the page holding the layer's point of interest, else the page
    with the largest blob (usually the most detailed one)."""
    poi = POI.get(layer.name)
    tiles = []
    for (face, L), r in sorted(readers.items(), key=lambda kv: kv[0][1]):
        key = None
        if poi is not None:
            p = page_for_latlon(L, *poi)
            if p.face == face and p.key in r.by_key:
                key = p.key
        if key is None:
            key = max(r.entries, key=lambda e: e.length).key
        p = Page.from_key(key)
        e = r.by_key[key]
        tag = " const" if e.flags & pack.FLAG_CONSTANT else f" {e.length // 1024}KiB"
        tiles.append(page_tile(r.page(key), f"{p}{tag}"))
    if not tiles:
        return None
    cols = min(max_cols, len(tiles))
    rows = (len(tiles) + cols - 1) // cols
    pad = 6
    sheet = Image.new("RGB", (cols * (PAGE_SIZE + pad) + pad, rows * (PAGE_SIZE + pad) + pad + 18), (30, 30, 30))
    ImageDraw.Draw(sheet).text((pad, 3), f"{layer.name}: one page per level (red = payload edge)", fill=(255, 255, 255))
    for i, t in enumerate(tiles):
        sheet.paste(t, (pad + (i % cols) * (PAGE_SIZE + pad), 18 + pad + (i // cols) * (PAGE_SIZE + pad)))
    return sheet


def level_mosaic(reader, max_px: int = 4096, centre_page: Page | None = None, span: int | None = None):
    """Stitch payloads (gutters dropped) of one face/level into a single image.

    With centre_page and span, only a span x span block of pages around it is drawn at
    full resolution, for checking seams; otherwise the whole level, downscaled to max_px.
    """
    pages = [Page.from_key(k) for k in reader.keys()]
    if centre_page is not None and span:
        h = span // 2
        pages = [p for p in pages if abs(p.x - centre_page.x) <= h and abs(p.y - centre_page.y) <= h]
    if not pages:
        return None
    x0, x1 = min(p.x for p in pages), max(p.x for p in pages)
    y0, y1 = min(p.y for p in pages), max(p.y for p in pages)
    nx, ny = x1 - x0 + 1, y1 - y0 + 1
    step = max(1, int(np.ceil(max(nx, ny) * PAYLOAD / max_px)))
    tile = PAYLOAD // step
    canvas = np.zeros((ny * tile, nx * tile, 4), np.uint8)
    for p in pages:
        rgba = reader.page(p.key)[GUTTER:GUTTER + PAYLOAD, GUTTER:GUTTER + PAYLOAD]
        if step > 1:
            rgba = rgba[: tile * step, : tile * step].reshape(tile, step, tile, step, 4).mean(axis=(1, 3)).astype(np.uint8)
        canvas[(p.y - y0) * tile:(p.y - y0 + 1) * tile, (p.x - x0) * tile:(p.x - x0 + 1) * tile] = rgba
    return Image.fromarray(checker_composite(canvas, cell=16))


def layer_previews(layer) -> list[str]:
    out_dir = layer.paths["previews"]
    os.makedirs(out_dir, exist_ok=True)
    readers = open_packs(layer.out_dir)
    written = []
    try:
        sheet = contact_sheet(layer, readers)
        if sheet is not None:
            p = os.path.join(out_dir, f"{layer.name}_contact.png")
            sheet.save(p)
            written.append(p)
        # Whole-level mosaic at the finest level that fits in ~4k px, plus a full-resolution
        # 5 x 5 page block around the point of interest at the finest level.
        by_level = sorted(readers.items(), key=lambda kv: kv[0][1])
        fitting = [kv for kv in by_level if _extent(kv[1]) * PAYLOAD <= 4096]
        if fitting:
            (face, L), r = fitting[-1]
            img = level_mosaic(r)
            p = os.path.join(out_dir, f"{layer.name}_mosaic_f{face}_L{L}.png")
            img.save(p)
            written.append(p)
        if by_level and layer.name in POI:
            (face, L), r = by_level[-1]
            c = page_for_latlon(L, *POI[layer.name])
            img = level_mosaic(r, max_px=PAYLOAD * 5, centre_page=c, span=5)
            if img is not None:
                p = os.path.join(out_dir, f"{layer.name}_seams_f{face}_L{L}.png")
                img.save(p)
                written.append(p)
    finally:
        for r in readers.values():
            r.close()
    return written


def _extent(reader) -> int:
    pages = [Page.from_key(k) for k in reader.keys()]
    return max(max(p.x for p in pages) - min(p.x for p in pages), max(p.y for p in pages) - min(p.y for p in pages)) + 1


def layer_info(layer) -> dict:
    readers = open_packs(layer.out_dir)
    info = {"layer": layer.name, "packs": {}}
    total = 0
    try:
        for (face, L), r in sorted(readers.items()):
            size = os.path.getsize(r.path)
            total += size
            const = sum(1 for e in r.entries if e.flags & pack.FLAG_CONSTANT)
            info["packs"][f"f{face}/L{L}"] = {"pages": len(r.entries), "constant": const, "MB": round(size / 1e6, 2)}
    finally:
        for r in readers.values():
            r.close()
    info["totalMB"] = round(total / 1e6, 2)
    return info

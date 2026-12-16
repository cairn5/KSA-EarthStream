"""Validation and previews of the baked height layer (design 09, section 3.5), run by `bake_heights.py validate`.

Reports go to the log and to <work>/validation.json; images under paths.previews.
"""
from __future__ import annotations

import json
import os

import numpy as np
from PIL import Image

from . import cubemap, heightbuild, heightcodec, heights
from .heightbuild import log
from .pages import GUTTER, PAGE_SIZE, PAYLOAD, Page

PAD_LAT, PAD_LON = 25.996143841726674, -97.15441574026951     # OLM-A landmark (Astronomicals.xml)


def _maker(cfg):
    from bake_heights import make_maker
    return make_maker(cfg)


def false_land(cfg, maker) -> dict:
    """Stock false land: every 64 m cell where the stock base map is above 0 m, the real class is water and coverage is
    below 1. Target: none."""
    cg = json.load(open(heightbuild._p(cfg, "stack.json")))["coarse"]
    wf = np.load(heightbuild._p(cfg, "coarse_c64_wf.npy")).astype(np.float32) / 255.0
    H, W = wf.shape
    x = cg["x0"] + (np.arange(W) + 0.5) * 64.0
    y = cg["y0"] - (np.arange(H) + 0.5) * 64.0
    xx, yy = np.meshgrid(x, y)
    lon, lat = maker.georef.inverse(xx, yy)
    r = cfg["region"]
    inside = (lat >= r["lat_min"]) & (lat <= r["lat_max"]) & (lon >= r["lon_min"]) & (lon <= r["lon_max"])
    stock = heights.StockHeights().metres(lat, lon)
    cov = maker.plan.at(lat.ravel(), lon.ravel(), xx.ravel(), yy.ravel(), 11).reshape(lat.shape)
    water = wf >= 0.5
    bad = water & (stock > 0.0) & (cov < 0.999) & inside
    out = {"cells": int(bad.sum()), "area_km2": round(float(bad.sum()) * 0.064 ** 2, 3), "stock_false_land_cells_in_water": int((water & (stock > 0) & inside).sum())}
    if bad.any():
        rr, cc = np.nonzero(bad)
        out["bbox_latlon"] = [round(float(lat[bad].min()), 4), round(float(lat[bad].max()), 4), round(float(lon[bad].min()), 4), round(float(lon[bad].max()), 4)]
        out["min_coverage"] = round(float(cov[bad].min()), 3)
    img = np.zeros((H, W, 3), np.uint8)
    img[...] = (70, 80, 60)
    img[water] = (30, 60, 130)
    img[water & (stock > 0) & inside] = (240, 190, 40)       # stock false land under real water, covered
    img[bad] = (230, 30, 30)
    img[~inside] = (img[~inside] * 0.4).astype(np.uint8)
    os.makedirs(cfg["paths"]["previews"], exist_ok=True)
    p = os.path.join(cfg["paths"]["previews"], "validate_stock_false_land.png")
    Image.fromarray(img).save(p)
    out["image"] = p
    return out


def biome_control(cfg, maker, game_dir: str = r"C:\Program Files\Ahwoo\Games\Kitten Space Agency") -> dict:
    """The biome-control channel sum (Earth_Biome_Control.ktx2, R8G8B8A8, 1024 x 1024 x 6, level 0) over every 64 m cell where
    the layer's coverage is above 0. A zero sum skips our modifier entry on GPU and CPU (design risk 6). Target: never 0."""
    import struct
    path = os.path.join(game_dir, "Content", "Core", "Textures", "Earth_Biome_Control.ktx2")
    with open(path, "rb") as f:
        head = f.read(88)
    vk, _, w, h, _, _, faces, _, sc = struct.unpack("<9I", head[12:48])
    if vk != 37 or sc != 0 or faces != 6 or (w, h) != (1024, 1024):
        return {"status": f"skipped: unexpected format vk={vk} sc={sc} {w}x{h}"}
    offset = struct.unpack("<Q", head[80:88])[0]
    data = np.memmap(path, dtype=np.uint8, mode="r", offset=offset, shape=(6, 1024, 1024, 4))
    cg = json.load(open(heightbuild._p(cfg, "stack.json")))["coarse"]
    H, W = np.load(heightbuild._p(cfg, "coarse_c64_wf.npy"), mmap_mode="r").shape
    x = cg["x0"] + (np.arange(W) + 0.5) * 64.0
    y = cg["y0"] - (np.arange(H) + 0.5) * 64.0
    xx, yy = np.meshgrid(x, y)
    lon, lat = maker.georef.inverse(xx, yy)
    cov = maker.plan.at(lat.ravel(), lon.ravel(), xx.ravel(), yy.ravel(), 11)
    sel = cov > 0
    face, u, v = cubemap.latlon_to_face_uv(lat.ravel()[sel], lon.ravel()[sel])
    col = np.clip(np.floor(u * 1024).astype(int), 0, 1023)
    row = np.clip(np.floor(v * 1024).astype(int), 0, 1023)
    sums = np.asarray(data[face, row, col], np.int64).sum(axis=1)
    return {"cells_with_coverage": int(sel.sum()), "min_sum": int(sums.min()), "zero_cells": int((sums == 0).sum()), "max_sum": int(sums.max())}


def level_residual(cfg, reader) -> dict:
    """Along every edge where pages of a level above 11 stop: |fine sample - coarse sample| (design 3.3)."""
    out = {}
    for L in range(12, cfg["layer"]["max_level"] + 1):
        have = {(p.face, p.x, p.y) for p in reader.keys(L)}
        diffs, where = [], []
        for (face, px, py) in sorted(have):
            sides = [((1, 0), "e"), ((-1, 0), "w"), ((0, 1), "s"), ((0, -1), "n")]
            for (dx, dy), side in sides:
                if (face, px + dx, py + dy) in have:
                    continue
                page = reader.page(face, L, px, py)
                h, cov = heightcodec.decode(page)
                idx = np.arange(GUTTER, GUTTER + PAYLOAD)          # payload texels along the open side
                last = PAGE_SIZE - GUTTER - 1
                rows, cols = {"e": (idx, np.full(PAYLOAD, last)), "w": (idx, np.full(PAYLOAD, GUTTER)),
                              "s": (np.full(PAYLOAD, last), idx), "n": (np.full(PAYLOAD, GUTTER), idx)}[side]
                hf, cf = h[rows, cols], cov[rows, cols]
                gx = px * PAYLOAD + (cols - GUTTER) + 0.5
                gy = py * PAYLOAD + (rows - GUTTER) + 0.5
                hc, cc = reader.sample(face, L - 1, gx / 2.0, gy / 2.0)
                ok = (cf >= 1020) & (cc > 0.999) & np.isfinite(hc) & ((hf < 0) == (hc < 0))
                if ok.any():
                    d = np.abs(hf[ok] - hc[ok])
                    diffs.append(d)
                    k = int(np.argmax(d))
                    lat, lon = cubemap.face_uv_to_latlon(face, gx[ok][k] / (PAYLOAD * 2.0 ** L), gy[ok][k] / (PAYLOAD * 2.0 ** L))
                    where.append((float(d[k]), float(lat), float(lon)))
        if diffs:
            d = np.concatenate(diffs)
            w = max(where)
            out[L] = {"samples": int(d.size), "p99_m": round(float(np.percentile(d, 99)), 4), "max_m": round(float(d.max()), 4),
                      "worst_at": [round(w[1], 5), round(w[2], 5)]}
        else:
            out[L] = {"samples": 0}
    return out


def determinism(cfg, maker, reader) -> dict:
    """Pages baked alone equal the stored ones byte for byte; gutters equal the neighbour's payload texels."""
    face, L15 = 3, cfg["layer"]["max_level"]
    picks = []
    for L in (L15, 14, 13, 12, 11, 9):
        p = _page_of(L, PAD_LAT, PAD_LON)
        picks += [p, Page(p.face, L, p.x + 1, p.y), Page(p.face, L, p.x, p.y + 1)]
    mism, checked, gut_bad, gut_n = [], 0, [], 0
    for p in picks:
        stored = reader.page(p.face, p.level, p.x, p.y)
        if stored is None:
            continue
        fresh = maker.rgba(p)
        checked += 1
        if fresh is None or not np.array_equal(fresh, stored):
            mism.append(str(p))
    for p in picks:
        a = reader.page(p.face, p.level, p.x, p.y)
        for dx, dy in ((1, 0), (0, 1)):
            b = reader.page(p.face, p.level, p.x + dx, p.y + dy)
            if a is None or b is None:
                continue
            wa, wb = heightcodec.words(a), heightcodec.words(b)
            g = GUTTER
            if dx:
                ga, pb = wa[g:PAGE_SIZE - g, PAGE_SIZE - g:], wb[g:PAGE_SIZE - g, g:2 * g]
                gb, pa = wb[g:PAGE_SIZE - g, :g], wa[g:PAGE_SIZE - g, PAGE_SIZE - 2 * g:PAGE_SIZE - g]
            else:
                ga, pb = wa[PAGE_SIZE - g:, g:PAGE_SIZE - g], wb[g:2 * g, g:PAGE_SIZE - g]
                gb, pa = wb[:g, g:PAGE_SIZE - g], wa[PAGE_SIZE - 2 * g:PAGE_SIZE - g, g:PAGE_SIZE - g]
            gut_n += 2
            for name, x, y in (("a->b", ga, pb), ("b->a", gb, pa)):
                if not np.array_equal(x, y):
                    gut_bad.append(f"{p} {name} d=({dx},{dy})")
    return {"pages_rebaked": checked, "byte_mismatches": mism, "gutter_pairs": gut_n, "gutter_mismatches": gut_bad}


def _page_of(level, lat, lon) -> Page:
    from .pages import page_for_latlon
    return page_for_latlon(level, lat, lon)


def run_all(cfg, workers: int = 1) -> bool:
    maker = _maker(cfg)
    reader = heights.PyramidReader(os.path.join(cfg["paths"]["pyramid"], cfg["layer"]["name"]))
    res = {"stock_false_land": false_land(cfg, maker)}
    log(f"stock false land: {res['stock_false_land']}")
    res["level_residual"] = level_residual(cfg, reader)
    log(f"level residual: {res['level_residual']}")
    res["determinism"] = determinism(cfg, maker, reader)
    log(f"determinism: {res['determinism']}")
    res["biome_control"] = biome_control(cfg, maker)
    log(f"biome control: {res['biome_control']}")
    with open(os.path.join(cfg["paths"]["work"], "validation.json"), "w") as f:
        json.dump(res, f, indent=1)
    d = res["determinism"]
    ok = not d["byte_mismatches"] and not d["gutter_mismatches"]
    ok &= res["stock_false_land"]["cells"] == 0 and res["biome_control"].get("zero_cells", 0) == 0
    ok &= all(v.get("p99_m", 0.0) <= 0.05 for v in res["level_residual"].values())
    return bool(ok)


# ---- previews -----------------------------------------------------------------------------------------------

def hillshade(h: np.ndarray, cell_m: float, z: float = 1.0, az: float = 315.0, alt: float = 40.0) -> np.ndarray:
    gy, gx = np.gradient(h.astype(np.float64), cell_m)
    slope = np.arctan(z * np.hypot(gx, gy))
    aspect = np.arctan2(-gx, gy)
    azr, altr = np.radians(az), np.radians(alt)
    s = np.sin(altr) * np.cos(slope) + np.cos(altr) * np.sin(slope) * np.cos(azr - aspect)
    return np.clip(s, 0, 1)


def render(h: np.ndarray, cov: np.ndarray, cell_m: float, z: float) -> Image.Image:
    shade = hillshade(np.nan_to_num(h), cell_m, z)
    base = np.clip(0.35 + 0.65 * shade, 0, 1)[..., None] * np.array([205, 195, 170], np.float64)
    wat = np.isfinite(h) & (h < 0)
    depth = np.clip(-np.nan_to_num(h) / 6.0, 0, 1)
    blue = (np.array([70, 130, 190], np.float64) * (1 - depth[..., None]) + np.array([10, 40, 90], np.float64) * depth[..., None])
    out = np.where(wat[..., None], blue * (0.75 + 0.25 * shade[..., None]), base)
    out = np.where((cov < 0.5)[..., None], out * 0.35 + np.array([70, 0, 70]) * 0.65, out)     # no layer here
    out = np.where(np.isfinite(h)[..., None], out, 30.0)
    return Image.fromarray(np.clip(out, 0, 255).astype(np.uint8))


def _local_grid(lat0, lon0, half_m, step_m):
    n = int(2 * half_m / step_m)
    e = (np.arange(n) - n / 2 + 0.5) * step_m
    nn = -e
    ee, nn = np.meshgrid(e, nn)
    lat = lat0 + nn / heights.M_PER_DEG
    lon = lon0 + ee / (heights.M_PER_DEG * np.cos(np.radians(lat0)))
    return lat, lon


def previews(cfg) -> list[str]:
    reader = heights.PyramidReader(os.path.join(cfg["paths"]["pyramid"], cfg["layer"]["name"]))
    outdir = cfg["paths"]["previews"]
    os.makedirs(outdir, exist_ok=True)
    paths = []
    for name, half, step, level, z in (("pad_2km_L15", 1000.0, 1.4, 15, 1.0), ("starbase_8km_L13", 4000.0, 5.5, 13, 2.0)):
        lat, lon = _local_grid(PAD_LAT, PAD_LON, half, step)
        h, c = reader.height_at_latlon(level, lat, lon)
        p = os.path.join(outdir, f"hillshade_water_{name}.png")
        render(h, c, step, z).save(p)
        paths.append(p)
    r = cfg["region"]
    step = 100.0
    lat = np.arange(r["lat_max"], r["lat_min"], -step / heights.M_PER_DEG)
    lon = np.arange(r["lon_min"], r["lon_max"], step / (heights.M_PER_DEG * np.cos(np.radians(26.0))))
    lo, la = np.meshgrid(lon, lat)
    h, c = reader.height_at_latlon(9, la, lo)
    p = os.path.join(outdir, "hillshade_water_region_L9.png")
    render(h, c, step, 20.0).save(p)
    paths.append(p)
    return paths

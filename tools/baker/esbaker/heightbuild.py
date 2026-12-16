"""Builds the ground stack of the height layer from the lidar, GLO-30, the aerials and the water outline.

Order (bake_heights.py prepare): far field (GLO-30, whole region, 16 m) -> NDWI raster -> fine tiles (lidar box,
1 m, written as 1/2/4/8 m levels) -> coarse chain (16 m .. 1024 m) -> offshore coverage field. Every stage writes
under paths.work and can be rerun alone. See heights.py for how pages read the result.
"""
from __future__ import annotations

import glob
import json
import math
import os
import time
import tomllib
from concurrent.futures import ProcessPoolExecutor

import numpy as np
from affine import Affine
from numpy.lib.format import open_memmap
from scipy import ndimage

from . import fields, heights, waterclass as wc

FINE_TILE = 2048
FINE_MARGIN = 64          # divisible by 64: tile windows then align with every grid used below
LIDAR_NODATA = -999999.0
T0 = time.time()


def log(msg: str):
    print(f"[{time.time() - T0:7.0f}s] {msg}", flush=True)


def load_cfg(path: str) -> dict:
    with open(path, "rb") as f:
        return tomllib.load(f)


def stack_dir(cfg) -> str:
    return os.path.join(cfg["paths"]["work"], "stack")


def _p(cfg, *parts):
    return os.path.join(stack_dir(cfg), *parts)


def _save(cfg, name, arr):
    os.makedirs(stack_dir(cfg), exist_ok=True)
    np.save(_p(cfg, name), arr)


def _load(cfg, name, mmap=False):
    return np.load(_p(cfg, name + ".npy"), mmap_mode="r" if mmap else None)


# ---- geometry -------------------------------------------------------------------------------

def coarse_grid(cfg) -> dict:
    """Whole-region grid on 1024 m multiples, 16 m base cells, 3 km margin round the region."""
    r = cfg["region"]
    t = np.linspace(0.0, 1.0, 400)
    lat = np.concatenate([r["lat_min"] + t * (r["lat_max"] - r["lat_min"])] * 2 + [np.full(400, r["lat_min"]), np.full(400, r["lat_max"])])
    lon = np.concatenate([np.full(400, r["lon_min"]), np.full(400, r["lon_max"])] + [r["lon_min"] + t * (r["lon_max"] - r["lon_min"])] * 2)
    x, y = heights.ground_georef().forward(lon, lat)
    m = 3000.0
    x0 = math.floor((x.min() - m) / 1024) * 1024
    y0 = math.ceil((y.max() + m) / 1024) * 1024
    w = math.ceil((x.max() + m - x0) / 1024) * 64
    h = math.ceil((y0 - (y.min() - m)) / 1024) * 64
    return {"x0": float(x0), "y0": float(y0), "shape": [h, w]}     # shape at the 16 m base cell


def lidar_files(cfg):
    import rasterio
    out = []
    for p in sorted(glob.glob(os.path.join(cfg["paths"]["raw"], cfg["sources"]["lidar"]))):
        with rasterio.open(p) as ds:
            out.append({"path": p, "left": ds.bounds.left, "top": ds.bounds.top, "w": ds.width, "h": ds.height})
    return out


def fine_grid(files) -> dict:
    x0 = math.floor(min(f["left"] for f in files) / 1024) * 1024
    y0 = math.ceil(max(f["top"] for f in files) / 1024) * 1024
    xr = max(f["left"] + f["w"] for f in files)
    yb = min(f["top"] - f["h"] for f in files)
    return {"x0": float(x0), "y0": float(y0),
            "shape": [int(math.ceil((y0 - yb) / 1024) * 1024), int(math.ceil((xr - x0) / 1024) * 1024)]}


def read_lidar(files, x_left: float, y_top: float, w: int, h: int, nodata_to_nan: bool = True) -> np.ndarray:
    """Lidar heights (NAVD88) on the 1 m grid whose top-left corner is (x_left, y_top). NaN = no data."""
    import rasterio
    from rasterio.windows import Window
    out = np.full((h, w), np.nan, np.float32)
    for f in files:
        c = int(round(x_left - f["left"]))           # file column of our column 0
        r = int(round(f["top"] - y_top))
        c0, r0 = max(c, 0), max(r, 0)
        c1, r1 = min(c + w, f["w"]), min(r + h, f["h"])
        if c1 <= c0 or r1 <= r0:
            continue
        with rasterio.open(f["path"]) as ds:
            a = ds.read(1, window=Window(c0, r0, c1 - c0, r1 - r0)).astype(np.float32)
        a[(a <= LIDAR_NODATA + 1) | ~np.isfinite(a)] = np.nan
        dst = out[r0 - r:r1 - r, c0 - c:c1 - c]
        np.copyto(dst, a, where=np.isnan(dst))
    return out


# ---- far field (GLO-30) ------------------------------------------------------------------------

def _read_glo(cfg):
    import rasterio
    files = sorted(glob.glob(os.path.join(cfg["paths"]["raw"], cfg["sources"]["glo30"])))
    boxes = []
    for p in files:
        with rasterio.open(p) as ds:
            boxes.append((p, ds.bounds, ds.res[0]))
    res = boxes[0][2]
    left = min(b.left for _, b, _ in boxes)
    right = max(b.right for _, b, _ in boxes)
    top = max(b.top for _, b, _ in boxes)
    bottom = min(b.bottom for _, b, _ in boxes)
    W, H = int(round((right - left) / res)), int(round((top - bottom) / res))
    arr = np.full((H, W), np.nan, np.float32)
    for p, b, _ in boxes:
        with rasterio.open(p) as ds:
            a = ds.read(1).astype(np.float32)
        r0, c0 = int(round((top - b.top) / res)), int(round((b.left - left) / res))
        arr[r0:r0 + a.shape[0], c0:c0 + a.shape[1]] = a
    return arr, Affine(res, 0, left, 0, -res, top)


def _reproject(src, src_tf, dst_shape, dst_tf, fill):
    from rasterio.enums import Resampling
    from rasterio.warp import reproject
    dst = np.full(dst_shape, np.nan, np.float32)
    reproject(src.astype(np.float32), dst, src_transform=src_tf, src_crs="EPSG:4326", dst_transform=dst_tf,
              dst_crs=heights.GROUND_CRS, resampling=Resampling.bilinear, src_nodata=np.nan, dst_nodata=np.nan)
    return np.where(np.isfinite(dst), dst, np.float32(fill))


def _river_polygon_xy(cfg):
    import shapely
    with open(cfg["paths"]["osm"], encoding="utf-8") as f:
        els = json.load(f)["elements"]
    nodes = {e["id"]: (e["lat"], e["lon"]) for e in els if e["type"] == "node"}
    way = next(e for e in els if e["type"] == "way" and e["id"] == cfg["water"]["river_way_id"])
    ll = np.array([nodes[n] for n in way["nodes"] if n in nodes])
    x, y = heights.ground_georef().forward(ll[:, 1], ll[:, 0])
    return shapely.LineString(np.stack([x, y], 1)).buffer(cfg["water"]["river_buffer_m"])


def _sea_rings_xy(cfg):
    from . import water
    georef = heights.ground_georef()
    rings = []
    for poly in water.load_sea_polygons()["polygons"]:
        ll = np.array(poly["ring_lonlat"])
        x, y = georef.forward(ll[:, 0], ll[:, 1])
        rings.append(np.stack([x, y], 1))
    return rings


def build_far(cfg):
    """GLO-30 on the 16 m region grid: land height (carved, extended), water height, water fraction, plus the
    water kind weights (open Gulf, river) on a 64 m grid."""
    from . import water
    g = coarse_grid(cfg)
    H, W = g["shape"]
    tf16 = Affine(16, 0, g["x0"], 0, -16, g["y0"])
    log(f"far field: grid {H}x{W} at 16 m")
    glo, glo_tf = _read_glo(cfg)
    valid = np.isfinite(glo)
    zero = valid & (glo == 0.0)
    zero = ndimage.binary_opening(zero, structure=np.ones((3, 3), bool))
    land = np.where(valid & ~zero, glo, np.nan)
    land = wc.extend(np.nan_to_num(land), np.isfinite(land), 12, fill=0.15)
    cell_m = 28.0
    s = cfg["sources"]
    land = ndimage.grey_opening(land, size=(max(1, round(s["glo30_opening_m"] / cell_m)),) * 2)
    land = ndimage.gaussian_filter(land, s["glo30_gaussian_m"] / cell_m, mode="nearest")
    land += cfg["datum"]["offset_m"]
    # Missing GLO (east of -97 deg, past the tiles) is open Gulf.
    wf = _reproject(np.where(valid, zero.astype(np.float32), 1.0), glo_tf, (H, W), tf16, 1.0)
    hl = _reproject(land, glo_tf, (H, W), tf16, np.nan)
    del glo, land
    water16 = wf >= 0.5
    d_bank = wc.bank_distance(water16, 16.0)
    hl = np.where(np.isfinite(hl), hl, np.float32(0.15))
    hl = wc.carve_land(hl, np.where(water16, 0.0, d_bank))
    hl = wc.extend(hl, ~water16, 4, fill=wc.LAND_MIN_M)
    # Kind weights on a 64 m grid, then the depth.
    from rasterio import features
    tf64 = Affine(64, 0, g["x0"], 0, -64, g["y0"])
    h64, w64 = H // 4, W // 4
    shapes = [({"type": "Polygon", "coordinates": [list(map(tuple, r))]}, 1) for r in _sea_rings_xy(cfg)]
    sea = features.rasterize(shapes, out_shape=(h64, w64), transform=tf64, fill=0, dtype="uint8").astype(np.float32)
    river = features.rasterize([(_river_polygon_xy(cfg).__geo_interface__, 1)], out_shape=(h64, w64), transform=tf64,
                               fill=0, dtype="uint8").astype(np.float32)
    wf64 = wf.reshape(h64, 4, w64, 4).mean(axis=(1, 3))
    d_land64 = wc.bank_distance(wf64 >= 0.5, 64.0)
    lo, hi = cfg["water"]["gulf_offshore_m"]
    gk = np.maximum(ndimage.gaussian_filter(sea, 10, mode="nearest"), wc.smoothstep(lo, hi, np.where(wf64 >= 0.5, d_land64, 0.0)))
    rk = ndimage.gaussian_filter(river, 3, mode="nearest")
    rk = np.minimum(rk, 1.0 - gk).clip(0, 1)
    _save(cfg, "far_gk64", gk.astype(np.float32))
    _save(cfg, "far_rk64", rk.astype(np.float32))
    gk16 = ndimage.zoom(gk, 4, order=1, grid_mode=True, mode="nearest")
    rk16 = ndimage.zoom(rk, 4, order=1, grid_mode=True, mode="nearest")
    kn = cfg["water"]["kinds"]
    k_eff = gk16 * kn["gulf"]["k"] + rk16 * kn["river"]["k"] + (1 - gk16 - rk16) * kn["flat"]["k"]
    cap = gk16 * kn["gulf"]["cap"] + rk16 * kn["river"]["cap"] + (1 - gk16 - rk16) * kn["flat"]["cap"]
    hw = wc.depth_m(np.where(water16, d_bank, 0.0), k_eff, cap)
    hw = wc.extend(hw, water16, 4, fill=wc.WATER_MAX_M)
    _save(cfg, "far_hl16", hl.astype(np.float32))
    _save(cfg, "far_hw16", hw.astype(np.float32))
    _save(cfg, "far_wf16", wf.astype(np.float32))
    _save(cfg, "far_d16", np.where(water16, d_bank, 0.0).astype(np.float32))
    log("far field done")


# ---- NDWI -------------------------------------------------------------------------------------------

def build_ndwi(cfg):
    from . import layers, water
    conf = layers.load_config(os.path.join(layers.CONFIG_DIR, cfg["paths"]["imagery_config"]))
    srcs = layers.load_layer("starbase_noaa2022", conf, with_fields=False).sources
    xs0 = min(s.transform.c for s in srcs)
    ys1 = max(s.transform.f for s in srcs)
    xs1 = max(s.transform.c + s.transform.a * s.width for s in srcs)
    ys0 = min(s.transform.f + s.transform.e * s.height for s in srcs)
    x0, y0 = math.floor(xs0 / 1024) * 1024, math.ceil(ys1 / 1024) * 1024
    w, h = int(math.ceil((xs1 - x0) / 2)), int(math.ceil((y0 - ys0) / 2))
    tf = Affine(2, 0, x0, 0, -2, y0)
    bands, valid = water.read_bands_on_grid(srcs, [2, 4], tf, w, h)
    g, n = bands[0], bands[1]
    with np.errstate(divide="ignore", invalid="ignore"):
        ndwi = np.where(valid & (g + n > 0), (g - n) / (g + n), np.nan).astype(np.float32)
    tau = float(np.clip(water.otsu_threshold(ndwi[np.isfinite(ndwi)], -1.0, 1.0), 0.0, 0.35))
    _save(cfg, "ndwi2m", ndwi)
    with open(_p(cfg, "ndwi.json"), "w") as f:
        json.dump({"x0": float(x0), "y0": float(y0), "cell": 2, "shape": [h, w], "tau": tau}, f)
    log(f"ndwi raster {h}x{w}, tau {tau:.3f}")


# ---- fine tiles -----------------------------------------------------------------------------------------

def _zoom_window(arr, x_left, y_top, w, h, grid_x0, grid_y0, cell, factor):
    """Bilinear zoom of the part of `arr` (cell metres, anchored at grid_x0/grid_y0) under a fine window; the
    window is a whole number of cells, edge-replicated where it leaves the array."""
    c0 = int(round((x_left - grid_x0) / cell))
    r0 = int(round((grid_y0 - y_top) / cell))
    nc, nr = w // factor, h // factor
    rows = np.clip(np.arange(r0 - 1, r0 + nr + 1), 0, arr.shape[0] - 1)
    cols = np.clip(np.arange(c0 - 1, c0 + nc + 1), 0, arr.shape[1] - 1)
    a = np.asarray(arr[np.ix_(rows, cols)], np.float32)
    z = ndimage.zoom(a, factor, order=1, grid_mode=True, mode="nearest")
    return z[factor:factor + h, factor:factor + w]


def fine_window_job(args):
    cfg_path, tx, ty = args
    cfg = load_cfg(cfg_path)
    files = lidar_files(cfg)
    fg = json.load(open(_p(cfg, "stack.json")))["fine"]
    cg = json.load(open(_p(cfg, "stack.json")))["coarse"]
    H, W = fg["shape"]
    x_lo, y_lo = tx * FINE_TILE, ty * FINE_TILE
    tw, th = min(FINE_TILE, W - x_lo), min(FINE_TILE, H - y_lo)
    m = FINE_MARGIN
    wx, wy = fg["x0"] + x_lo - m, fg["y0"] - y_lo + m           # window top-left in metres
    ww, wh = tw + 2 * m, th + 2 * m
    lid = read_lidar(files, wx, wy, ww, wh)
    v = np.isfinite(lid)
    off = cfg["datum"]["offset_m"]
    # Far-field values on this window.
    zf = lambda name, cell, factor, grid: _zoom_window(_load(cfg, name, True), wx, wy, ww, wh, grid["x0"], grid["y0"], cell, factor)
    hl_glo = zf("far_hl16", 16, 16, cg)
    wf_glo = zf("far_wf16", 16, 16, cg)
    d_glo = zf("far_d16", 16, 16, cg)
    gk = zf("far_gk64", 64, 64, cg)
    rk = zf("far_rk64", 64, 64, cg)
    w_fe = zf("fine_w8", 8, 8, fg)
    # Water: the lidar's flats and the aerial's NDWI where there is lidar, the GLO-30 outline elsewhere.
    water = wc.flat_water(lid, cfg["water"]["flat_max_m"])
    nd = np.load(_p(cfg, "ndwi2m.npy"), mmap_mode="r")
    nj = json.load(open(_p(cfg, "ndwi.json")))
    c0 = int(round((wx - nj["x0"]) / 2))
    r0 = int(round((nj["y0"] - wy) / 2))
    nw = np.full((wh // 2, ww // 2), np.nan, np.float32)
    rr0, cc0 = max(r0, 0), max(c0, 0)
    rr1, cc1 = min(r0 + wh // 2, nd.shape[0]), min(c0 + ww // 2, nd.shape[1])
    if rr1 > rr0 and cc1 > cc0:
        nw[rr0 - r0:rr1 - r0, cc0 - c0:cc1 - c0] = nd[rr0:rr1, cc0:cc1]
    nw = np.repeat(np.repeat(nw, 2, 0), 2, 1)
    water |= wc.ndwi_water(np.nan_to_num(nw, nan=-1.0), lid, nj["tau"]) & v
    water |= v & (lid < wc.GROUND_WATER_BELOW_M)
    water = np.where(v, water, wf_glo >= 0.5)
    d_fine = wc.bank_distance(water, 1.0)
    t = wc.smoothstep(32.0, 64.0, d_fine)
    d_use = np.where(water, (1 - t) * d_fine + t * np.maximum(d_glo, 0.0), 0.0)
    d_land = np.where(water, 0.0, d_fine)
    kn = cfg["water"]["kinds"]
    fk = 1.0 - gk - rk
    k_eff = gk * kn["gulf"]["k"] + rk * kn["river"]["k"] + fk * kn["flat"]["k"]
    cap = gk * kn["gulf"]["cap"] + rk * kn["river"]["cap"] + fk * kn["flat"]["cap"]
    hw = wc.depth_m(d_use, k_eff, cap)
    hw = wc.extend(hw, water, 4, fill=wc.WATER_MAX_M)
    # Land: lidar blended into GLO-30 over the feather, bank-lifted, then spread into the water cells.
    known = v & ~water
    mix = w_fe * (lid + off) + (1.0 - w_fe) * hl_glo
    land = wc.carve_land(np.where(known, mix, 0.0), d_land)
    hl = wc.extend(land, known, 4, fill=hl_glo)
    wf = water.astype(np.float32)
    levels = {1: (hl, hw, wf)}
    for cell in (2, 4, 8):
        levels[cell] = wc.downsample2(*levels[cell // 2])
    for cell, (a, b, c) in levels.items():
        mm = m // cell
        sl = (slice(mm, a.shape[0] - mm), slice(mm, a.shape[1] - mm))
        r_lo, c_lo = y_lo // cell, x_lo // cell
        for name, arr, scale in (("hl", a, None), ("hw", b, None), ("wf", c, 255.0)):
            mmap = open_memmap(_p(cfg, f"fine_c{cell}_{name}.npy"), mode="r+")
            blk = arr[sl]
            mmap[r_lo:r_lo + blk.shape[0], c_lo:c_lo + blk.shape[1]] = (np.rint(np.clip(blk, 0, 1) * 255).astype(np.uint8) if scale else blk)
            mmap.flush()
            del mmap
    return tx, ty, float(water[m:-m, m:-m].mean())


def feather_weight(valid_fraction: np.ndarray, cell_m: float, feather_m: float) -> np.ndarray:
    """Weight of the fine source (lidar) against the next one: 0 outside its valid area (fraction above 0.5), rising with a
    smoothstep to 1 `feather_m` inside it. The edge of the array counts as an edge."""
    inside = np.pad(valid_fraction > 0.5, 1, constant_values=False)
    dist = ndimage.distance_transform_edt(inside, sampling=cell_m)[1:-1, 1:-1]
    return wc.smoothstep(0.0, feather_m, dist - 0.5 * cell_m).astype(np.float32)


def build_fine(cfg, cfg_path, workers):
    files = lidar_files(cfg)
    fg = fine_grid(files)
    cg = coarse_grid(cfg)
    H, W = fg["shape"]
    log(f"fine grid {H}x{W} at 1 m ({H * W / 1e6:.0f} Mpx), {len(files)} lidar files")
    # Lidar valid mask at 8 m -> feather weight (lidar into GLO-30) and the page-planning field.
    v8 = np.zeros((H // 8, W // 8), np.float32)
    for ty in range(0, H, FINE_TILE):
        for tx in range(0, W, FINE_TILE):
            th, tw = min(FINE_TILE, H - ty), min(FINE_TILE, W - tx)
            a = np.isfinite(read_lidar(files, fg["x0"] + tx, fg["y0"] - ty, tw, th))
            v8[ty // 8:(ty + th) // 8, tx // 8:(tx + tw) // 8] = a.reshape(th // 8, 8, tw // 8, 8).mean(axis=(1, 3))
    w8 = feather_weight(v8, 8.0, cfg["sources"]["feather_m"])
    meta = {"coarse": cg, "fine": fg}
    with open(_p(cfg, "stack.json"), "w") as f:
        json.dump(meta, f)
    _save(cfg, "fine_w8", w8)
    for cell in heights.FINE_CELLS:
        for name, dt in (("hl", np.float32), ("hw", np.float32), ("wf", np.uint8)):
            open_memmap(_p(cfg, f"fine_c{cell}_{name}.npy"), mode="w+", dtype=dt, shape=(H // cell, W // cell)).flush()
    jobs = [(os.path.abspath(cfg["_path"]), tx, ty) for ty in range(math.ceil(H / FINE_TILE)) for tx in range(math.ceil(W / FINE_TILE))]
    done = 0
    with ProcessPoolExecutor(max_workers=workers) as ex:
        for tx, ty, wfrac in ex.map(fine_window_job, jobs, chunksize=1):
            done += 1
            if done % 10 == 0 or done == len(jobs):
                log(f"fine tiles {done}/{len(jobs)} (last water fraction {wfrac:.2f})")


# ---- coarse chain and the offshore field -----------------------------------------------------------------

def build_coarse(cfg):
    meta = json.load(open(_p(cfg, "stack.json")))
    cg, fg = meta["coarse"], meta["fine"]
    hl, hw, wf = (_load(cfg, f"far_{n}16").copy() for n in ("hl", "hw", "wf"))
    # Replace the box by the lidar-derived 16 m cells.
    f8 = [np.asarray(_load(cfg, f"fine_c8_{n}", True)) for n in ("hl", "hw", "wf")]
    f8[2] = f8[2].astype(np.float32) / 255.0
    l16, w16, wf16 = wc.downsample2(*f8)
    c0 = int(round((fg["x0"] - cg["x0"]) / 16.0))
    r0 = int(round((cg["y0"] - fg["y0"]) / 16.0))
    sl = (slice(r0, r0 + l16.shape[0]), slice(c0, c0 + l16.shape[1]))
    hl[sl], hw[sl], wf[sl] = l16, w16, wf16
    for cell in heights.COARSE_CELLS:
        for name, arr in (("hl", hl), ("hw", hw), ("wf", np.rint(np.clip(wf, 0, 1) * 255).astype(np.uint8))):
            _save(cfg, f"coarse_c{cell}_{name}", arr)
        log(f"coarse level {cell} m: {hl.shape}")
        if cell < heights.COARSE_CELLS[-1]:
            hl, hw, wf = wc.downsample2(hl, hw, wf)


def build_sea_field(cfg):
    """Offshore coverage ramp and distance-to-land at 64 m: channel 0 = sea ramp (1 within sea_full_m of the real
    coast or of stock false land, to 0 over sea_ramp_m), channel 1 = metres from land over water."""
    cv = cfg["coverage"]
    meta = json.load(open(_p(cfg, "stack.json")))
    cg = meta["coarse"]
    wf = np.asarray(_load(cfg, "coarse_c64_wf")).astype(np.float32) / 255.0
    H, W = wf.shape
    tf = Affine(64, 0, cg["x0"], 0, -64, cg["y0"])
    georef = heights.ground_georef()
    water = wf >= 0.5
    d_land = np.where(water, wc.bank_distance(water, 64.0), 0.0).clip(0, None)   # d_land: water side only
    cols = cg["x0"] + (np.arange(W) + 0.5) * 64.0
    rows = cg["y0"] - (np.arange(H) + 0.5) * 64.0
    xx, yy = np.meshgrid(cols, rows)
    lon, lat = georef.inverse(xx, yy)
    stock = heights.StockHeights().metres(lat, lon).astype(np.float32)
    false_land = water & (stock > cv["stock_false_land_m"])
    near_false = ndimage.distance_transform_edt(~false_land, sampling=64.0) <= cv["stock_margin_m"] if false_land.any() else np.zeros_like(water)
    full = ~water | (d_land <= cv["sea_full_m"]) | near_false
    dist_f = ndimage.distance_transform_edt(~full, sampling=64.0).astype(np.float32)
    n = fields.ground_noise(xx, yy, cv["noise_wavelengths_m"], seed=11, gain=0.6)
    amp = cv["sea_noise_m"]
    d_eff = dist_f + amp * n * fields.smoothstep(0.0, amp, dist_f)
    ramp = 1.0 - fields.smoothstep(0.0, cv["sea_ramp_m"], d_eff)
    d_bank = wc.bank_distance(water, 64.0)
    signed = np.where(water, d_bank, -d_bank)
    arr = np.stack([ramp, d_land, signed], -1).astype(np.float32)
    gf = fields.GroundField("starbase_heights_offshore", arr, heights.GROUND_CRS, tf, heights.GROUND_SHIFT,
                            heights.GROUND_EPOCH, outside=np.array([1.0, 0.0, -1e4], np.float32),
                            meta={"channels": ["sea_ramp", "water_distance_to_land_m", "signed_distance_to_coast_m"], "cell_m": 64.0,
                                  "false_land_cells": int(false_land.sum())})
    gf.save(os.path.join(cfg["paths"]["work"], "offshore.npz"))
    log(f"offshore field {H}x{W}: false-land cells {int(false_land.sum())}, ramp>0 cells {int((ramp > 0).sum())}")


# ---- CUDEM bathymetry, patched into the finished stack ---------------------------------------------------

def _cudem_marker(cfg):
    return _p(cfg, "cudem.json")


def build_cudem(cfg):
    """Replace the invented water depth by NOAA CUDEM where it has data, feathered over sources.cudem_feather_m, in place
    in every `hw` array of the stack (far 16 m, fine 1-8 m, coarse 16-1024 m). Only water cells (wf >= 0.5) change; land
    is never read or written. Not repeatable on the same stack (the feather would compound): rerun far, fine, coarse
    first, which also removes the marker."""
    import rasterio
    from rasterio.enums import Resampling
    from rasterio.warp import reproject, transform_bounds
    s = cfg["sources"]
    if not s.get("cudem"):
        log("cudem: sources.cudem unset, invented depths kept")
        return
    if os.path.exists(_cudem_marker(cfg)):
        raise SystemExit("cudem already merged into this stack; rerun the far, fine and coarse stages first")
    files = sorted(glob.glob(os.path.join(cfg["paths"]["raw"], s["cudem"])))
    if not files:
        log("cudem: no files match, invented depths kept")
        return
    off, feather = cfg["datum"]["offset_m"], float(s.get("cudem_feather_m", 200.0))
    dss = [rasterio.open(p) for p in files]
    res, crs = dss[0].res[0], dss[0].crs
    left, right = min(d.bounds.left for d in dss), max(d.bounds.right for d in dss)
    top, bottom = max(d.bounds.top for d in dss), min(d.bounds.bottom for d in dss)
    W, H = int(round((right - left) / res)), int(round((top - bottom) / res))
    mos = np.full((H, W), np.nan, np.float32)
    for d in dss:
        a = d.read(1).astype(np.float32)
        nd = d.nodata if d.nodata is not None else LIDAR_NODATA
        a[(a == nd) | (a <= LIDAR_NODATA + 1) | ~np.isfinite(a)] = np.nan
        r0, c0 = int(round((top - d.bounds.top) / res)), int(round((d.bounds.left - left) / res))
        dst = mos[r0:r0 + a.shape[0], c0:c0 + a.shape[1]]
        np.copyto(dst, a, where=np.isnan(dst))
        d.close()
    stf = Affine(res, 0, left, 0, -res, top)
    ok = np.isfinite(mos)
    mos = np.minimum(mos, np.float32(wc.WATER_MAX_M - off))       # land and shoals count as the -0.3 m band edge when averaged
    mos[~ok] = np.nan
    log(f"cudem: {len(files)} tiles, {H}x{W} at {res:.3e} deg, {ok.mean():.2f} valid")
    gx0, gy0, gx1, gy1 = transform_bounds(crs, heights.GROUND_CRS, left, bottom, right, top)

    def sample(grid_x0, grid_y0, cell, r0, r1, c0, c1, src, method):
        dst = np.full((r1 - r0, c1 - c0), np.nan, np.float32)
        reproject(src, dst, src_transform=stf, src_crs=crs, dst_transform=Affine(cell, 0, grid_x0 + c0 * cell, 0, -cell, grid_y0 - r0 * cell),
                  dst_crs=heights.GROUND_CRS, resampling=method, src_nodata=np.nan, dst_nodata=np.nan)
        return dst

    meta = json.load(open(_p(cfg, "stack.json")))
    cg, fg = meta["coarse"], meta["fine"]
    # Feather weight on the 16 m coarse grid: 0 at the edge of CUDEM's valid area (or a hole), 1 `feather` metres inside.
    H16, W16 = cg["shape"]
    frac = np.zeros((H16, W16), np.float32)
    reproject(ok.astype(np.float32), frac, src_transform=stf, src_crs=crs, dst_transform=Affine(16, 0, cg["x0"], 0, -16, cg["y0"]),
              dst_crs=heights.GROUND_CRS, resampling=Resampling.average, src_nodata=None, dst_nodata=0.0)
    w16 = feather_weight(frac, 16.0, feather)
    jobs = [("far_hw16", "far_wf16", cg, 16)] + [(f"fine_c{c}_hw", f"fine_c{c}_wf", fg, c) for c in heights.FINE_CELLS] \
        + [(f"coarse_c{c}_hw", f"coarse_c{c}_wf", cg, c) for c in heights.COARSE_CELLS]
    changed = {}
    for hwn, wfn, g, cell in jobs:
        hw = np.load(_p(cfg, hwn + ".npy"), mmap_mode="r+")
        wfa = _load(cfg, wfn, True)
        r_lo = max(int(math.floor((g["y0"] - gy1) / cell)) - 2, 0)
        r_hi = min(int(math.ceil((g["y0"] - gy0) / cell)) + 2, hw.shape[0])
        c_lo = max(int(math.floor((gx0 - g["x0"]) / cell)) - 2, 0)
        c_hi = min(int(math.ceil((gx1 - g["x0"]) / cell)) + 2, hw.shape[1])
        method = Resampling.bilinear if cell <= 4 else Resampling.average
        n = 0
        step = max(256, int(2e7 // max(c_hi - c_lo, 1)))
        for r0 in range(r_lo, r_hi, step):
            r1 = min(r0 + step, r_hi)
            c = sample(g["x0"], g["y0"], cell, r0, r1, c_lo, c_hi, mos, method)
            if not np.isfinite(c).any():
                continue
            wsl = np.full(c.shape, np.nan, np.float32)
            reproject(w16, wsl, src_transform=Affine(16, 0, cg["x0"], 0, -16, cg["y0"]), src_crs=heights.GROUND_CRS,
                      dst_transform=Affine(cell, 0, g["x0"] + c_lo * cell, 0, -cell, g["y0"] - r0 * cell), dst_crs=heights.GROUND_CRS,
                      resampling=Resampling.bilinear, src_nodata=None, dst_nodata=0.0)
            sl = (slice(r0, r1), slice(c_lo, c_hi))
            water = np.asarray(wfa[sl]).astype(np.float32) >= (127.5 if wfa.dtype == np.uint8 else 0.5)
            old = np.array(hw[sl])
            new = wc.merge_cudem(old, water, c, wsl, off)
            hw[sl] = new
            n += int((new != old).sum())
        hw.flush()
        del hw
        changed[hwn] = n
        log(f"cudem: {hwn} {n} cells changed")
    with open(_cudem_marker(cfg), "w") as f:
        json.dump({"files": files, "feather_m": feather, "cells_changed": changed}, f)


# ---- site flatten (Pad A), patched into the finished stack -----------------------------------------------------------

def _flatten_marker(cfg):
    return _p(cfg, "flatten.json")


def flatten_land(hl, water, dist_m, level_m, blend_m):
    """Pure core of the flatten stage. `dist_m` is the signed distance in metres from the polygon (negative or 0 inside,
    positive outside). Land inside takes `level_m`; outside it blends back to `hl` by a smoothstep over `blend_m`.
    Cells where `water` is True are returned unchanged. Touched cells keep the land floor (+0.15 m).
    Not idempotent in the blend ring (it blends the already blended ground again): the stage guards with a marker."""
    w = 1.0 - wc.smoothstep(0.0, blend_m, dist_m)
    w = np.where(water, 0.0, w)
    new = hl + (level_m - hl) * w
    new = np.where(w > 0, np.maximum(new, wc.LAND_MIN_M), hl)
    return new.astype(hl.dtype)


def local_en_to_lonlat(lat0, lon0, east_m, north_m):
    """Site-frame metres (x east, y north, the game's 6371 km sphere) -> lon, lat."""
    lat = lat0 + np.asarray(north_m, np.float64) / heights.M_PER_DEG
    lon = lon0 + np.asarray(east_m, np.float64) / (heights.M_PER_DEG * math.cos(math.radians(lat0)))
    return lon, lat


def build_flatten(cfg):
    """Level the polygons of the [flatten] file in the land height `hl` of the ground stack, in place, on every cell
    size from 1 to 16 m (coarser cells cannot show a 140 m site). Refuses to run twice: rerun far, fine and coarse first."""
    from shapely import distance, contains_xy, points
    from shapely.geometry import Polygon
    f = cfg.get("flatten", {}).get("file")
    if not f:
        log("flatten: [flatten].file unset, nothing to do")
        return
    spec = json.load(open(os.path.join(os.path.dirname(cfg["_path"]), f), encoding="utf-8"))
    polys = [p for p in spec.get("polygons", []) if spec.get("enabled") and p.get("enabled") and p.get("ring_lonlat")]
    if not polys:
        log("flatten: disabled or no ring, nothing to do")
        return
    if os.path.exists(_flatten_marker(cfg)):
        raise SystemExit("flatten already applied to this stack; rerun the far, fine and coarse stages first")
    meta = json.load(open(_p(cfg, "stack.json")))
    georef, report = heights.ground_georef(), []
    for p in polys:
        ll = np.array(p["ring_lonlat"], np.float64)
        x, y = georef.forward(ll[:, 0], ll[:, 1])
        poly, level, blend = Polygon(np.stack([x, y], 1)), float(p["levelM_ksa"]), float(p["blendM"])
        for grid, cells in (("fine", heights.FINE_CELLS), ("coarse", (16,))):
            g = meta[grid]
            for cell in cells:
                hl = np.load(_p(cfg, f"{grid}_c{cell}_hl.npy"), mmap_mode="r+")
                wf = np.load(_p(cfg, f"{grid}_c{cell}_wf.npy"), mmap_mode="r")
                x0, y0, x1, y1 = poly.bounds
                pad = blend + 2 * cell
                c0 = max(int((x0 - pad - g["x0"]) // cell), 0)
                c1 = min(int((x1 + pad - g["x0"]) // cell) + 1, hl.shape[1])
                r0 = max(int((g["y0"] - (y1 + pad)) // cell), 0)
                r1 = min(int((g["y0"] - (y0 - pad)) // cell) + 1, hl.shape[0])
                if c1 <= c0 or r1 <= r0:
                    continue
                cx = g["x0"] + (np.arange(c0, c1) + 0.5) * cell
                cy = g["y0"] - (np.arange(r0, r1) + 0.5) * cell
                gx, gy = np.meshgrid(cx, cy)
                inside = contains_xy(poly, gx, gy)
                dist = np.where(inside, 0.0, distance(poly, points(gx, gy)))
                old = np.array(hl[r0:r1, c0:c1])
                water = np.array(wf[r0:r1, c0:c1]) >= 128
                new = flatten_land(old, water, dist, level, blend)
                hl[r0:r1, c0:c1] = new
                hl.flush()
                n_water = int((inside & water).sum())
                log(f"flatten {p['name']} {grid} c{cell}: {int(inside.sum())} cells inside ({n_water} water, skipped), "
                    f"{int((new != old).sum())} changed")
                report.append({"polygon": p["name"], "grid": grid, "cell": cell, "inside": int(inside.sum()),
                               "water_inside": n_water, "changed": int((new != old).sum())})
    with open(_flatten_marker(cfg), "w") as fh:
        json.dump(report, fh, indent=1)


def build_all(cfg, cfg_path, workers, stages):
    cfg["_path"] = cfg_path
    if {"far", "fine", "coarse"} & set(stages) and os.path.exists(_cudem_marker(cfg)):
        os.remove(_cudem_marker(cfg))
    if {"far", "fine", "coarse"} & set(stages) and os.path.exists(_flatten_marker(cfg)):
        os.remove(_flatten_marker(cfg))
    if "far" in stages:
        build_far(cfg)
    if "ndwi" in stages:
        build_ndwi(cfg)
    if "fine" in stages:
        build_fine(cfg, cfg_path, workers)
    if "coarse" in stages:
        build_coarse(cfg)
    if "cudem" in stages:
        build_cudem(cfg)
    if "flatten" in stages:
        build_flatten(cfg)
    if "sea" in stages:
        build_sea_field(cfg)

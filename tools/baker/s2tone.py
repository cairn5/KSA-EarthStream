"""Sentinel-2 tone fit and 120 m mosaic gain (design 10 section 10.7b).

    python tools/baker/s2tone.py gather            # fetch the samples (cached in D:/KSAData/work/s2tone)
    python tools/baker/s2tone.py fit               # fit the tone and the mosaic gain, print the numbers
    python tools/baker/s2tone.py preview           # contact sheets into D:/KSAData/previews/bake10_7b

What is fitted, and against what:
  - ONE global ReflectanceTone for Sentinel-2 (gain, black per band, exposure gamma; knee fixed at 0.55),
    so that WorldCover 2021 at Starbase looks like NOAA 2022-23 there *before* any local matching: the
    reference is NOAA's own display colour (pyramid_h1/starbase_noaa2022 L12 pages, decoded to linear),
    on 8 x 8 texel cells (about 100 m) of land (S2 NDWI < 0, both layers opaque).
  - The per-band gain that brings the Sentinel-2 L2A 120 m mosaic (July 2020) to WorldCover (2021
    median), from ~0.9 km cells of several 1 x 1 degree places (median of the per-cell log ratio).
  - A sanity check of the tone everywhere against the stock Earth_Diffuse colour map (mip 0, ~2.4 km):
    luminance ratio stock / toned S2 per place. Stock is blurry and darker than any satellite tone, so
    the check is that the ratio is roughly the same in every biome (no biome blown out or crushed), not 1.

Network: WorldCover RGBNIR overview /16 blocks (one block per 1 x 1 degree tile), the 120 m mosaic's
overview /2 windows, and level-0 WorldCover blocks under the six NOAA L12 pages. Cached as .npz.
"""
from __future__ import annotations

import argparse
import json
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import numpy as np  # noqa: E402

WORK = "D:/KSAData/work/s2tone"
PREVIEWS = "D:/KSAData/previews/bake10_7b"
NOAA_PYRAMID = "D:/KSAData/pyramid_h1/starbase_noaa2022"
WORK_ROOT = "D:/KSAData/work/baker"     # stock.stock_dir -> D:/KSAData/work/stock

LUMA = np.array([0.2126, 0.7152, 0.0722])

# (name, [(lat, lon) south-west corners of 1 x 1 degree WorldCover tiles], what it is)
PLACES = [
    ("starbase", [(25, -98), (26, -98)], "coastal scrub, lagoons, Brownsville"),
    ("frankfurt", [(49, 8), (50, 8)], "European farmland, forest, city"),
    ("alps", [(46, 7), (46, 8)], "snow, rock, lakes, Swiss plateau"),
    ("nile", [(26, 31), (26, 32)], "desert with the Nile's cultivated strip"),
    ("paris", [(48, 2)], "city and farmland"),
    ("manaus", [(-4, -61)], "rainforest and rivers (southern period)"),
]
CELL_PX = 6            # WorldCover /16 pixels per cell (1/125 degree, about 0.9 km)
WC_OVR = 3             # rasterio overview index 3 = /16


def _env():
    import rasterio
    return rasterio.Env(GDAL_DISABLE_READDIR_ON_OPEN="EMPTY_DIR", CPL_VSIL_CURL_ALLOWED_EXTENSIONS=".tif",
                        GDAL_HTTP_MERGE_CONSECUTIVE_RANGES="YES", GDAL_HTTP_USERAGENT="earthstream-baker/0.1")


def wc_url(lat: int, lon: int) -> str:
    ns, ew = ("N" if lat >= 0 else "S"), ("E" if lon >= 0 else "W")
    return (f"https://esa-worldcover-s2.s3.eu-central-1.amazonaws.com/rgbnir/2021/{ns}{abs(lat):02d}/"
            f"ESA_WorldCover_10m_2021_v200_{ns}{abs(lat):02d}{ew}{abs(lon):03d}_S2RGBNIR.tif")


# ---- gathering --------------------------------------------------------------------------------

def gather_tile(lat: int, lon: int) -> dict:
    """One 1 x 1 degree place tile on 125 x 125 cells: WorldCover RGBN, the mosaic RGB, stock RGB (linear)."""
    import rasterio
    from pyproj import Transformer
    from esbaker import twin
    from esbaker.stock import StockMap
    out = os.path.join(WORK, f"tile_{lat}_{lon}.npz")
    if os.path.exists(out):
        return dict(np.load(out))
    with _env():
        with rasterio.open("/vsicurl/" + wc_url(lat, lon), overview_level=WC_OVR) as ds:
            a = ds.read().astype(np.float32)        # (4, 750, 750)
    n = a.shape[1] // CELL_PX
    valid = (a != 0).all(axis=0)
    a = a * 1e-4
    blk = a.reshape(4, n, CELL_PX, n, CELL_PX)
    vb = valid.reshape(n, CELL_PX, n, CELL_PX)
    cnt = vb.sum(axis=(1, 3))
    wc = (blk * vb[None]).sum(axis=(2, 4)) / np.maximum(cnt, 1)[None]
    wc = wc.transpose(1, 2, 0)                      # (n, n, 4) rows from north
    wc_ok = cnt == CELL_PX * CELL_PX
    step = 1.0 / n
    lats = lat + 1 - (np.arange(n) + 0.5) * step
    lons = lon + (np.arange(n) + 0.5) * step
    LON, LAT = np.meshgrid(lons, lats)
    # 120 m mosaic: every grid cell under the tile, overview /2 (240 m), 4 x 4 bilinear sub-samples per cell.
    mos = np.zeros((n, n, 3), np.float64)
    mos_w = np.zeros((n, n), np.float64)
    from esbaker.pages import Page  # noqa: F401
    cells = set()
    for la in (lat, lat + 0.999):
        for lo in (lon, lon + 0.999):
            bi = twin.mgrs_band_index(la)
            band = twin.MGRS_BANDS[bi]
            z = int(math.floor((lo + 180) / 6)) % 60 + 1
            cells.add((twin.MOSAIC_NORTH_PERIOD if band >= "N" else twin.MOSAIC_SOUTH_PERIOD, f"{z:02d}{band}"))
    sub = (np.arange(4) + 0.5) / 4 - 0.5
    with _env():
        for period, cell in sorted(cells):
            chans = []
            for b in ("B04", "B03", "B02"):
                url = f"{twin.MOSAIC_BASE}/{period}/{cell}/{b}.tif"
                try:
                    with rasterio.open("/vsicurl/" + url) as ds0:
                        epsg, tf, w0, h0 = ds0.crs.to_epsg(), ds0.transform, ds0.width, ds0.height
                    with rasterio.open("/vsicurl/" + url, overview_level=0) as ds:
                        sx, sy = ds.width / w0, ds.height / h0
                        tr = Transformer.from_crs("EPSG:4326", f"EPSG:{epsg}", always_xy=True)
                        x, y = tr.transform(LON, LAT)
                        inv = ~tf
                        col = (inv.a * x + inv.b * y + inv.c) * sx
                        row = (inv.d * x + inv.e * y + inv.f) * sy
                        c0, c1 = int(max(col.min() - 4, 0)), int(min(col.max() + 5, ds.width))
                        r0, r1 = int(max(row.min() - 4, 0)), int(min(row.max() + 5, ds.height))
                        if c0 >= c1 or r0 >= r1:
                            chans = None
                            break
                        from rasterio.windows import Window
                        img = ds.read(1, window=Window(c0, r0, c1 - c0, r1 - r0)).astype(np.float32)
                        chans.append((img, col - c0, row - r0))
                except rasterio.errors.RasterioIOError:
                    chans = None
                    break
            if not chans:
                continue
            ppx = 1.0 / n * 111320 / 240.0          # cell size in /2 pixels (rough, for sub-sample spread)
            acc = np.zeros((n, n, 3))
            ok = np.ones((n, n), bool)
            for dy in sub:
                for dx in sub:
                    for ci, (img, cc, rr) in enumerate(chans):
                        v, good = _bilinear(img, cc + dx * ppx * math.cos(math.radians(lat + 0.5)), rr + dy * ppx)
                        acc[..., ci] += v
                        ok &= good
            acc /= len(sub) ** 2
            acc *= 1e-4
            mos[ok] += acc[ok]
            mos_w[ok] += 1
    mos_ok = mos_w > 0
    mos[mos_ok] /= mos_w[mos_ok][:, None]
    stock = StockMap(WORK_ROOT, 0).sample_linear(LAT, LON)
    d = {"wc": wc.astype(np.float32), "wc_ok": wc_ok, "mos": mos.astype(np.float32), "mos_ok": mos_ok,
         "stock": stock.astype(np.float32), "lat": LAT.astype(np.float32), "lon": LON.astype(np.float32)}
    os.makedirs(WORK, exist_ok=True)
    np.savez_compressed(out, **d)
    return d


def _bilinear(img, col, row):
    """Pixel-centre bilinear of a 2D image at (col, row) in pixel-corner coordinates; (values, all taps valid)."""
    x = col - 0.5
    y = row - 0.5
    x0 = np.floor(x).astype(int)
    y0 = np.floor(y).astype(int)
    fx, fy = x - x0, y - y0
    h, w = img.shape
    inside = (x0 >= 0) & (y0 >= 0) & (x0 + 1 < w) & (y0 + 1 < h)
    x0c, y0c = np.clip(x0, 0, w - 2), np.clip(y0, 0, h - 2)
    a, b = img[y0c, x0c], img[y0c, x0c + 1]
    c, d = img[y0c + 1, x0c], img[y0c + 1, x0c + 1]
    good = inside & (a > 0) & (b > 0) & (c > 0) & (d > 0)
    return (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy, good


def gather_starbase_fine() -> dict:
    """NOAA L12 pages and WorldCover reflectance (RGB and NIR) on the same texels, 8 x 8 texel cells."""
    from esbaker import colour, pack, twin
    from esbaker.pages import Page
    out = os.path.join(WORK, "starbase_l12.npz")
    if os.path.exists(out):
        return dict(np.load(out))
    pages = []
    with pack.PackReader(os.path.join(NOAA_PYRAMID, "f3", "L12.pack")) as pr:
        for k in pr.keys():
            pages.append((Page.from_key(k), pr.page(k)))
    rows = {"noaa": [], "noaa_a": [], "wc": [], "wc_a": [], "nir": [], "key": []}
    with _env():
        for page, noaa in pages:
            rgb_r = [r for r in twin.worldcover_rasters(page, twin.live_opener)]
            nir_r = [twin.CogRaster(r.name, r.paths, (2, 4, 4), "reflectance", 1e-4, 0.0, epsg=4326) for r in rgb_r]
            acc = np.zeros((256, 256, 4), np.float32)
            accn = np.zeros((256, 256, 4), np.float32)
            for r, rn in zip(rgb_r, nir_r):
                img, _ = twin.reproject_levels(page, r)
                if img is not None:
                    acc += img
                img, _ = twin.reproject_levels(page, rn)
                if img is not None:
                    accn += img
            a = acc[..., 3]
            wc = acc[..., :3] / np.maximum(a, 1e-6)[..., None]
            gn = accn[..., :2] / np.maximum(accn[..., 3], 1e-6)[..., None]
            rows["noaa"].append(colour.SRGB8_TO_LINEAR[noaa[..., :3]])
            rows["noaa_a"].append(noaa[..., 3] / 255.0)
            rows["wc"].append(wc)
            rows["wc_a"].append(a)
            rows["nir"].append(gn)
            rows["key"].append([page.face, page.level, page.x, page.y])
    d = {k: np.asarray(v) for k, v in rows.items()}
    os.makedirs(WORK, exist_ok=True)
    np.savez_compressed(out, **d)
    return d


# ---- fitting ----------------------------------------------------------------------------------

def tone(refl, gain, black, gamma, knee=0.8, band_gain=(1, 1, 1)):
    from esbaker.colour import reflectance_tone
    refl = np.asarray(refl, np.float32)
    out = np.empty_like(refl)
    for c in range(3):
        out[..., c] = reflectance_tone(refl[..., c] * band_gain[c], gain, black[c], knee, gamma)
    return out


def starbase_cells(d, cell=8):
    """Land cells of 8 x 8 payload texels where both layers are opaque: (S2 reflectance, NOAA linear)."""
    xs, ys = [], []
    for i in range(len(d["key"])):
        noaa, na = d["noaa"][i][8:248, 8:248], d["noaa_a"][i][8:248, 8:248]
        wc, wa = d["wc"][i][8:248, 8:248], d["wc_a"][i][8:248, 8:248]
        g, n = d["nir"][i][8:248, 8:248, 0], d["nir"][i][8:248, 8:248, 1]
        ndwi = (g - n) / np.maximum(g + n, 1e-6)
        ok = (na > 0.999) & (wa > 0.999) & (ndwi < 0.0)
        m = 240 // cell
        okb = ok.reshape(m, cell, m, cell).all(axis=(1, 3))
        nb = noaa.reshape(m, cell, m, cell, 3).mean(axis=(1, 3))
        wb = wc.reshape(m, cell, m, cell, 3).mean(axis=(1, 3))
        xs.append(wb[okb])
        ys.append(nb[okb])
    return np.concatenate(xs), np.concatenate(ys)


KNEE = 0.55            # soft shoulder from 0.55: bright desert keeps texture (Nile: 3 % of cells above 0.95, 25 % with 0.8)
BLACK_MAX = 0.02       # Starbase has no dense vegetation, so a free black offset (0.04) crushed forests elsewhere


def fit_tone(x, y, knee=KNEE, black_max=BLACK_MAX):
    """Quantile matching: tone(quantile_q(S2)) = quantile_q(NOAA) per channel for q = 5 %..95 %, in log.

    Not a per-cell regression: the two images are 1-2 years apart and 100 m cells still differ by
    registration and change, and noise in x flattens a regressed curve (that gave gain 1.28, black -0.04,
    visibly too little contrast). Matching the distributions is immune to that.
    """
    from scipy.optimize import least_squares
    qs = np.linspace(0.05, 0.95, 19)
    qy = np.log(np.quantile(y, qs, axis=0))
    qx = np.quantile(x, qs, axis=0)

    def res(p):
        gain, b0, b1, b2, gamma = p
        t = tone(qx, gain, (b0, b1, b2), gamma, knee)
        return (np.log(np.maximum(t, 1e-4)) - qy).ravel()

    r = least_squares(res, [3.0, 0.005, 0.005, 0.01, 0.9],
                      bounds=([0.5, 0, 0, 0, 0.5], [12, black_max, black_max, black_max + 0.01, 1.6]))
    return r.x, float(np.exp(np.abs(r.fun)).max())


def summary(name, t_rgb, ref_rgb):
    rl = np.median(ref_rgb @ LUMA) / max(np.median(t_rgb @ LUMA), 1e-9)
    ratio = np.median(ref_rgb, axis=0) / np.maximum(np.median(t_rgb, axis=0), 1e-9)
    return f"{name}: median ref/tone luminance {rl:.3f}, per channel {np.round(ratio, 3).tolist()}"


def fit(args):
    d = gather_starbase_fine()
    x, y = starbase_cells(d)
    print(f"Starbase: {len(x)} land cells of 100 m; S2 refl median {np.round(np.median(x, 0), 4).tolist()}, "
          f"NOAA linear median {np.round(np.median(y, 0), 4).tolist()}")
    landsat = dict(gain=3.2, black=(0.010, 0.012, 0.020), gamma=0.92)
    t_old = tone(x, landsat["gain"], landsat["black"], landsat["gamma"])
    print("  Landsat tone on S2  -> " + summary("NOAA / tone", t_old, y))
    p, worst = fit_tone(x, y)
    gain, b0, b1, b2, gamma = (float(v) for v in p)
    print(f"  fitted: gain {gain:.3f} black ({b0:.4f}, {b1:.4f}, {b2:.4f}) gamma {gamma:.3f} knee {KNEE} (worst quantile x{worst:.3f})")
    t_new = tone(x, gain, (b0, b1, b2), gamma, KNEE)
    print("  fitted tone on S2   -> " + summary("NOAA / tone", t_new, y))
    # Per-brightness check: median ratio in luminance quartiles of the reference.
    q = np.quantile(y @ LUMA, [0, 0.25, 0.5, 0.75, 1])
    for lo, hi in zip(q[:-1], q[1:]):
        m = (y @ LUMA >= lo) & (y @ LUMA <= hi)
        print(f"    NOAA luma {lo:.3f}..{hi:.3f}: ratio {np.round(np.median(y[m], 0) / np.median(t_new[m], 0), 3).tolist()}")
    res = {"tone": {"gain": round(gain, 3), "black": [round(b0, 4), round(b1, 4), round(b2, 4)], "exposure_gamma": round(gamma, 3),
                    "knee": KNEE}}
    # Mosaic gain and stock check per place.
    logs = []
    print("Places (0.9 km cells):")
    for name, tiles, what in PLACES:
        ts = [gather_tile(la, lo) for la, lo in tiles]
        wc = np.concatenate([t["wc"].reshape(-1, 4) for t in ts])
        ok = np.concatenate([t["wc_ok"].ravel() for t in ts])
        mos = np.concatenate([t["mos"].reshape(-1, 3) for t in ts])
        mok = np.concatenate([t["mos_ok"].ravel() for t in ts])
        st = np.concatenate([t["stock"].reshape(-1, 3) for t in ts])
        ndwi = (wc[:, 1] - wc[:, 3]) / np.maximum(wc[:, 1] + wc[:, 3], 1e-6)
        land = ok & (ndwi < 0.0)
        both = land & mok & (mos > 0).all(axis=1) & (wc[:, :3] > 0).all(axis=1)
        lr = np.log(wc[both, :3]) - np.log(mos[both])
        # Clouds and changes in the single-period mosaic: drop cells more than 3 MADs off in luminance ratio.
        ll = np.log(wc[both, :3] @ LUMA) - np.log(mos[both] @ LUMA)
        med = np.median(ll)
        mad = 1.4826 * np.median(np.abs(ll - med)) + 1e-9
        keep = np.abs(ll - med) < 3 * mad
        g = np.exp(np.median(lr[keep], axis=0))
        logs.append((name, int(keep.sum()), np.median(lr[keep], axis=0)))
        t = tone(wc[land, :3], gain, (b0, b1, b2), gamma, KNEE)
        tl = tone(wc[land, :3], landsat["gain"], landsat["black"], landsat["gamma"])
        stl = st[land]
        sl = np.median(stl @ LUMA)
        print(f"  {name:10s} ({what}): {int(land.sum())} land cells; mosaic->WC gain {np.round(g, 3).tolist()} on {int(keep.sum())} cells; "
              f"stock/tone luma {sl / np.median(t @ LUMA):.3f} (Landsat tone {sl / np.median(tl @ LUMA):.3f}); "
              f"toned sRGB median {np.round(255 * _srgb(np.median(t, 0)), 0).astype(int).tolist()}, "
              f"stock {np.round(255 * _srgb(np.median(stl, 0)), 0).astype(int).tolist()}, "
              f"p5 {np.round(255 * _srgb(np.quantile(t, 0.05, 0)), 0).astype(int).tolist()}, "
              f"above 0.95 {np.mean(t.max(1) > 0.95):.3f}")
    allg = np.exp(np.median(np.array([l[2] for l in logs]), axis=0))
    print(f"Mosaic -> WorldCover gain (median over places): {np.round(allg, 3).tolist()}")
    res["mosaic_gain"] = [round(float(v), 3) for v in allg]
    res["places"] = {n: {"cells": c, "gain": np.round(np.exp(l), 3).tolist()} for n, c, l in logs}
    os.makedirs(WORK, exist_ok=True)
    with open(os.path.join(WORK, "fit.json"), "w") as f:
        json.dump(res, f, indent=1)
    print(json.dumps(res["tone"]), res["mosaic_gain"])


def _srgb(x):
    from esbaker.colour import linear_to_srgb
    return linear_to_srgb(np.asarray(x))


def preview(args):
    """Starbase: NOAA | S2 with the Landsat tone | S2 with the fitted tone, on the six L12 pages."""
    from PIL import Image
    d = gather_starbase_fine()
    with open(os.path.join(WORK, "fit.json")) as f:
        res = json.load(f)
    tn = res["tone"]
    keys = d["key"]
    xs = sorted(set(k[2] for k in keys))
    ys = sorted(set(k[3] for k in keys))
    W, H = len(xs) * 240, len(ys) * 240
    panels = [np.zeros((H, W, 3), np.uint8) for _ in range(3)]
    for i, k in enumerate(keys):
        ox, oy = (k[2] - xs[0]) * 240, (k[3] - ys[0]) * 240
        noaa = d["noaa"][i][8:248, 8:248] * (d["noaa_a"][i][8:248, 8:248, None])
        wc = d["wc"][i][8:248, 8:248]
        old = tone(wc, 3.2, (0.010, 0.012, 0.020), 0.92)
        new = tone(wc, tn["gain"], tn["black"], tn["exposure_gamma"], tn["knee"])
        for p, img in zip(panels, (noaa, old, new)):
            p[oy:oy + 240, ox:ox + 240] = (255 * _srgb(img)).round().astype(np.uint8)
    sheet = np.concatenate([np.pad(p, ((0, 0), (0, 8), (0, 0))) for p in panels], axis=1)
    os.makedirs(PREVIEWS, exist_ok=True)
    Image.fromarray(sheet).save(os.path.join(PREVIEWS, "tone_starbase_L12_noaa_landsatTone_s2Tone.png"))
    print("wrote", os.path.join(PREVIEWS, "tone_starbase_L12_noaa_landsatTone_s2Tone.png"))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["gather", "fit", "preview"])
    args = ap.parse_args()
    if args.cmd == "gather":
        gather_starbase_fine()
        for _, tiles, _ in PLACES:
            for la, lo in tiles:
                gather_tile(la, lo)
                print("gathered", la, lo, flush=True)
    elif args.cmd == "fit":
        fit(args)
    else:
        preview(args)


if __name__ == "__main__":
    main()

"""Earth Index Imagery V7 tone (design 10 section 10.9): how its TCI compares with WorldCover 2021, per band.

    python tools/baker/eitone.py gather     # fetch Earth Index /8 overview windows (cached in D:/KSAData/work/eitone)
    python tools/baker/eitone.py fit        # per-place and median per-band gain EI -> WorldCover; saturation

Earth Index TCI is not display-encoded sRGB: on 14RPP against the same tile's B04/B03/B02 (uint16, L2A offset
+1000) it is clamp((DN - 1000) / 3000 * 255), i.e. linear reflectance / 0.3 (see EarthIndexSource in C#). So the C#
layer reads it as reflectance (scale 0.3 / 255) and applies the Sentinel-2 tone fitted on WorldCover
(ReflectanceTone.Sentinel2). What is left is a per-band gain, as for the 120 m mosaic: fitted here on the same six
places and the same 0.9 km cells as s2tone.py (its cached WorldCover cells, D:/KSAData/work/s2tone/tile_*.npz), on
a 0.25 x 0.25 degree window in the middle of each place tile (one Earth Index /8 overview window, 80 m pixels, about
1-3 MB each), land only (WorldCover NDWI < 0), median log ratio with 3-MAD rejection on luminance.
"""
from __future__ import annotations

import argparse
import json
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import numpy as np  # noqa: E402

import s2tone  # noqa: E402

WORK = "D:/KSAData/work/eitone"
EI = "https://data.source.coop/earthgenome/earthindeximagery-v7/{}_2025-08-16_2026-08-16/TCI.tif"
SCALE = 0.3 / 255.0
SUB = 0.25                 # degrees: the window inside each place tile
BANDS = "CDEFGHJKLMNPQRSTUVWX"
COLS = ["ABCDEFGH", "JKLMNPQR", "STUVWXYZ"]
ROWS = "ABCDEFGHJKLMNPQRSTUV"


def mgrs_id(lat: float, lon: float) -> tuple[str, int]:
    """Sentinel-2 tile id of the 100 km square holding (lat, lon) (no Norway/Svalbard exceptions), and its EPSG."""
    from pyproj import Transformer
    zone = int(math.floor((lon + 180) / 6)) % 60 + 1
    epsg = (32600 if lat >= 0 else 32700) + zone
    e, n = Transformer.from_crs("EPSG:4326", f"EPSG:{epsg}", always_xy=True).transform(lon, lat)
    col = COLS[(zone - 1) % 3][int(e // 100000) - 1]
    row = ROWS[(int(n // 100000) + (5 if zone % 2 == 0 else 0)) % 20]
    return f"{zone:02d}{BANDS[int((lat + 80) // 8)]}{col}{row}", epsg


def gather_place(lat: int, lon: int) -> dict:
    import rasterio
    from pyproj import Transformer
    from rasterio.windows import Window
    out = os.path.join(WORK, f"ei_{lat}_{lon}.npz")
    if os.path.exists(out):
        return dict(np.load(out))
    wc = s2tone.gather_tile(lat, lon)          # cached: 125 x 125 cells, rows from north
    n = wc["wc"].shape[0]
    c0 = int(round((0.5 - SUB / 2) * n))
    c1 = c0 + int(round(SUB * n))
    clat, clon = lat + 0.5, lon + 0.5
    tid, epsg = mgrs_id(clat, clon)
    tr = Transformer.from_crs("EPSG:4326", f"EPSG:{epsg}", always_xy=True)
    rows = []
    with s2tone._env():
        with rasterio.open("/vsicurl/" + EI.format(tid)) as ds0:
            tf, w0 = ds0.transform, ds0.width
        with rasterio.open("/vsicurl/" + EI.format(tid), overview_level=2) as ds:
            s = ds.width / w0
            inv = ~tf
            la = wc["lat"][c0:c1, c0:c1]
            lo = wc["lon"][c0:c1, c0:c1]
            step = 1.0 / n
            x, y = tr.transform(lo, la)
            col = (inv.a * x + inv.b * y + inv.c) * s
            row = (inv.d * x + inv.e * y + inv.f) * s
            half = step * 111320 / 80.0 / 2      # half a cell in /8 pixels (north-south)
            r0, r1 = int(max(row.min() - half - 2, 0)), int(min(row.max() + half + 3, ds.height))
            q0, q1 = int(max(col.min() - half - 2, 0)), int(min(col.max() + half + 3, ds.width))
            img = ds.read(window=Window(q0, r0, q1 - q0, r1 - r0)).astype(np.float32)   # (3, h, w)
    valid = (img > 0).any(axis=0)
    sat = float((img[:, valid] >= 255).mean()) if valid.any() else 0.0
    m = c1 - c0
    ei = np.zeros((m, m, 3), np.float32)
    ok = np.zeros((m, m), bool)
    hx = half * math.cos(math.radians(clat))
    for j in range(m):
        for i in range(m):
            a0, a1 = int(round(row[j, i] - half - r0)), int(round(row[j, i] + half - r0))
            b0, b1 = int(round(col[j, i] - hx - q0)), int(round(col[j, i] + hx - q0))
            if a0 < 0 or b0 < 0 or a1 > img.shape[1] or b1 > img.shape[2] or a1 <= a0 or b1 <= b0:
                continue
            v = valid[a0:a1, b0:b1]
            if v.mean() < 0.99:
                continue
            ei[j, i] = img[:, a0:a1, b0:b1][:, v].mean(axis=1) * SCALE
            ok[j, i] = True
    d = {"ei": ei, "ei_ok": ok, "wc": wc["wc"][c0:c1, c0:c1], "wc_ok": wc["wc_ok"][c0:c1, c0:c1], "tile": tid, "sat": sat}
    os.makedirs(WORK, exist_ok=True)
    np.savez_compressed(out, **d)
    return d


def fit(_args) -> None:
    logs = []
    for name, tiles, what in s2tone.PLACES:
        ps = [gather_place(la, lo) for la, lo in tiles]
        ei = np.concatenate([p["ei"].reshape(-1, 3) for p in ps])
        wc = np.concatenate([p["wc"].reshape(-1, 4) for p in ps])
        ok = np.concatenate([(p["ei_ok"] & p["wc_ok"]).ravel() for p in ps])
        ndwi = (wc[:, 1] - wc[:, 3]) / np.maximum(wc[:, 1] + wc[:, 3], 1e-6)
        both = ok & (ndwi < 0.0) & (ei > 0).all(1) & (wc[:, :3] > 0).all(1)
        lr = np.log(wc[both, :3]) - np.log(ei[both])
        ll = np.log(wc[both, :3] @ s2tone.LUMA) - np.log(ei[both] @ s2tone.LUMA)
        med = np.median(ll)
        mad = 1.4826 * np.median(np.abs(ll - med)) + 1e-9
        keep = np.abs(ll - med) < 3 * mad
        g = np.median(lr[keep], axis=0)
        logs.append((name, int(keep.sum()), g))
        sats = [float(p["sat"]) for p in ps]
        print(f"  {name:10s} tiles {[str(p['tile']) for p in ps]}: {int(keep.sum())} land cells; EI->WC gain {np.round(np.exp(g), 3).tolist()}; "
              f"EI refl median {np.round(np.median(ei[both], 0), 4).tolist()} WC {np.round(np.median(wc[both, :3], 0), 4).tolist()}; "
              f"/8 pixels at 255: {np.round(sats, 4).tolist()}")
    allg = np.exp(np.median(np.array([l[2] for l in logs]), axis=0))
    print(f"EI -> WorldCover gain (median over places): {np.round(allg, 3).tolist()}")
    res = {"gain": [round(float(v), 3) for v in allg], "places": {n: {"cells": c, "gain": np.round(np.exp(l), 3).tolist()} for n, c, l in logs}}
    with open(os.path.join(WORK, "fit.json"), "w") as f:
        json.dump(res, f, indent=1)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["gather", "fit"])
    a = ap.parse_args()
    if a.cmd == "gather":
        for _, tiles, _ in s2tone.PLACES:
            for la, lo in tiles:
                d = gather_place(la, lo)
                print(la, lo, str(d["tile"]), int(d["ei_ok"].sum()))
    else:
        fit(a)


if __name__ == "__main__":
    main()

"""Fixtures for the on-demand vegetation tests (VegetationTests). Run once by hand; the tests need no network.

    D:\\KSAData\\venv\\Scripts\\python.exe -I tests\\EarthStream.Bake.Tests\\Fixtures\\vegetation\\make_vegetation_fixtures.py [--refs-only]

1. Real crops of the Meta/WRI canopy height map (CC BY 4.0) round two launch pads, 2560 px square (about 2.7 km), read
   once from the live bucket (rasterio /vsicurl/, about 5 MB of rows each): `chm_<site>.gtif` with the live file's
   layout (BigTIFF, uint8, one row per strip, DEFLATE with predictor 2, EPSG:3857 with the crop's own transform) and
   `msk_<site>.gtif` (classic TIFF, no georeferencing, one-row strips, DEFLATE), the cloud mask on the same grid.
2. A synthetic crop on the same grid as the LC-39A crop (`chm_synth.gtif`, `msk_synth.gtif`): canopy 20 m in columns
   below 1280, 0 m from there; rows 300..599 are 2 m everywhere; the mask marks cloud (255) in rows 1700..1999,
   columns 1500..1899.
3. Strip-reader patterns: `pattern_p2.gtif` (BigTIFF, 600 x 500, one-row strips, DEFLATE, predictor 2) and
   `pattern_rps7.gtif` (classic, RowsPerStrip 7, LZW, no predictor), value (7 col + 13 row) mod 41.
4. A numpy twin of the page bake for the L13 page holding each pad (`ref_<site>.bin`: zlib of 256 x 256 x 2 bytes,
   R density and G coverage), with exact lat/lon per sample (esbaker.pages.texel_centre_uv, sub 4) where the C# bake
   interpolates a control grid every 4 texels. The sites and keys go to `vegetation_fixtures.json`.

`.gtif` because .gitignore ignores *.tif.
"""
from __future__ import annotations

import argparse
import json
import math
import os
import sys
import warnings
import zlib

import numpy as np
import rasterio
from rasterio.transform import Affine
from rasterio.windows import Window

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", "..", "..", ".."))
sys.path.insert(0, os.path.join(ROOT, "tools", "baker"))
from esbaker import cubemap, pages  # noqa: E402

warnings.filterwarnings("ignore", category=rasterio.errors.NotGeoreferencedWarning)

BASE = "/vsicurl/https://dataforgood-fb-data.s3.amazonaws.com/forests/v1/alsgedi_global_v6_float/"
HALF = 20037508.342789244
WORLD = float(1 << 25)
M = 2 * HALF / WORLD
SIZE = 2560
LEVEL = 13
SUB = 4
SITES = {
    "lc39a": (28.6083, -80.6041),
    "slc4e": (34.6321, -120.6106),
}


def quadkey(x: int, y: int, z: int = 9) -> str:
    return "".join(str(((x >> (i - 1)) & 1) + 2 * ((y >> (i - 1)) & 1)) for i in range(z, 0, -1))


def global_pixel(lat, lon):
    lat = np.radians(np.clip(lat, -85.05112877980659, 85.05112877980659))
    x = (np.asarray(lon) + 180.0) / 360.0 * WORLD
    y = (0.5 - np.log(np.tan(np.pi / 4 + lat / 2)) / (2 * np.pi)) * WORLD
    return x, y


def write_chm(path, data, transform, bigtiff=True, predictor=2, rows_per_strip=1, compress="deflate", crs="EPSG:3857"):
    profile = dict(driver="GTiff", width=data.shape[1], height=data.shape[0], count=1, dtype="uint8", tiled=False,
                   blockysize=rows_per_strip, compress=compress, BIGTIFF="YES" if bigtiff else "NO")
    if predictor != 1:
        profile["predictor"] = predictor
    if crs:
        profile.update(crs=crs, transform=transform)
    with rasterio.open(path, "w", **profile) as d:
        d.write(data, 1)


def write_mask(path, data):
    profile = dict(driver="GTiff", width=data.shape[1], height=data.shape[0], count=1, dtype="uint8", tiled=False,
                   blockysize=1, compress="deflate", BIGTIFF="NO")
    with rasterio.open(path, "w", **profile) as d:
        d.write(data, 1)


def crop_site(name, lat, lon):
    gx, gy = global_pixel(lat, lon)
    tx, ty = int(gx // 65536), int(gy // 65536)
    q = quadkey(tx, ty)
    c0 = int(gx - tx * 65536) - SIZE // 2
    r0 = int(gy - ty * 65536) - SIZE // 2
    w = Window(c0, r0, SIZE, SIZE)
    with rasterio.open(BASE + f"chm/{q}.tif") as d:
        chm = d.read(1, window=w)
        t = d.window_transform(w)
    with rasterio.open(BASE + f"msk/{q}.tif.msk") as m:
        msk = m.read(1, window=w)
    write_chm(os.path.join(HERE, f"chm_{name}.gtif"), chm, t)
    write_mask(os.path.join(HERE, f"msk_{name}.gtif"), msk)
    return {"tile": [tx, ty], "quadkey": q, "transform": [t.c, t.a, t.f, t.e]}


def synth(lc):
    chm = np.zeros((SIZE, SIZE), np.uint8)
    chm[:, :1280] = 20
    chm[300:600, :] = 2
    msk = np.zeros((SIZE, SIZE), np.uint8)
    msk[1700:2000, 1500:1900] = 255
    c, a, f, e = lc["transform"]
    write_chm(os.path.join(HERE, "chm_synth.gtif"), chm, Affine(a, 0, c, 0, e, f))
    write_mask(os.path.join(HERE, "msk_synth.gtif"), msk)


def patterns():
    cc, rr = np.meshgrid(np.arange(600), np.arange(500))
    p = ((7 * cc + 13 * rr) % 41).astype(np.uint8)
    write_chm(os.path.join(HERE, "pattern_p2.gtif"), p, Affine(1, 0, 0, 0, -1, 0), crs=None)
    write_chm(os.path.join(HERE, "pattern_rps7.gtif"), p, Affine(1, 0, 0, 0, -1, 0), bigtiff=False, predictor=1,
              rows_per_strip=7, compress="lzw", crs=None)


def reference(name, lat, lon, info):
    """The twin: exact lat/lon per sample, nearest crop pixel, the C# density rule."""
    face, u, v = cubemap.latlon_to_face_uv(lat, lon)
    n = 1 << LEVEL
    page = pages.Page(int(face), LEVEL, int(math.floor(float(u) * n)), int(math.floor(float(v) * n)))
    uu, vv = pages.texel_centre_uv(page, SUB)
    la, lo = cubemap.face_uv_to_latlon(page.face, uu, vv)
    gx, gy = global_pixel(la, lo)
    c, a, f, e = info["transform"]
    mx, my = gx * M - HALF, HALF - gy * M
    col = np.floor((mx - c) / a).astype(np.int64)
    row = np.floor((my - f) / e).astype(np.int64)
    with rasterio.open(os.path.join(HERE, f"chm_{name}.gtif")) as d:
        chm = d.read(1)
    with rasterio.open(os.path.join(HERE, f"msk_{name}.gtif")) as m:
        msk = m.read(1)
    inside = (col >= 0) & (col < SIZE) & (row >= 0) & (row < SIZE)
    cc, rr = np.clip(col, 0, SIZE - 1), np.clip(row, 0, SIZE - 1)
    h = chm[rr, cc].astype(np.float32)
    valid = inside & (msk[rr, cc] != 255)
    green = np.clip((h - 1) / 2, 0, 1) * valid
    tall = np.clip((h - 3) / 7, 0, 1) * valid

    def per_texel(x):
        return x.reshape(256, SUB, 256, SUB).sum(axis=(1, 3))

    nv = per_texel(valid.astype(np.float32))
    r = np.where(nv > 0, (0.6 * per_texel(green) + 0.4 * per_texel(tall)) / np.maximum(nv, 1), 0)
    g = nv / (SUB * SUB)
    rg = np.stack([np.round(r * 255), np.round(g * 255)], axis=-1).astype(np.uint8)
    with open(os.path.join(HERE, f"ref_{name}.bin"), "wb") as fh:
        fh.write(zlib.compress(rg.tobytes(), 9))
    pad = cubemap.latlon_to_face_uv(lat, lon)
    return {"key": [page.face, page.level, page.x, page.y], "padUv": [float(pad[1]), float(pad[2])],
            "meanR": float(r[g > 0.99].mean()), "coveredFraction": float((g > 0.99).mean())}


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--refs-only", action="store_true")
    args = ap.parse_args()
    meta_path = os.path.join(HERE, "vegetation_fixtures.json")
    if args.refs_only:
        with open(meta_path, encoding="utf-8") as fh:
            meta = json.load(fh)
    else:
        meta = {"sites": {}}
        for name, (lat, lon) in SITES.items():
            meta["sites"][name] = {"lat": lat, "lon": lon, **crop_site(name, lat, lon)}
        synth(meta["sites"]["lc39a"])
        patterns()
    for name, (lat, lon) in SITES.items():
        meta["sites"][name].update(reference(name, lat, lon, meta["sites"][name]))
    lc = meta["sites"]["lc39a"]
    meta["synth"] = {"tile": lc["tile"], "transform": lc["transform"], "treeColumns": 1280, "lowRows": [300, 600],
                     "cloudRows": [1700, 2000], "cloudColumns": [1500, 1900]}
    with open(meta_path, "w", encoding="utf-8", newline="\n") as fh:
        json.dump(meta, fh, indent=2)
    for f in sorted(os.listdir(HERE)):
        print(f"{f:28s} {os.path.getsize(os.path.join(HERE, f)):>10,d}")


if __name__ == "__main__":
    main()

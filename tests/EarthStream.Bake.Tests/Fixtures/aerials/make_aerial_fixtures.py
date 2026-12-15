"""Fixtures for the gap-aerials tests (tests/EarthStream.Bake.Tests/GapAerialTests.cs, docs/reviews/step2-gap-aerials.md).

    D:\\KSAData\\venv\\Scripts\\python.exe -I tests/EarthStream.Bake.Tests/Fixtures/aerials/make_aerial_fixtures.py

Needs the data venv (rasterio with GDAL's WebP, Pillow with libwebp, pyproj, scipy) and the network (a few MB of
windowed reads from s3://nz-imagery and s3://noaa-eri-pds, and PROJ's LINZ deformation grid). Writes next to this script:

  webp/*.webp + webp.json       WebP images made by Pillow (libwebp): lossless in several shapes, palettes and effort
                                settings; lossy at several qualities and methods, odd sizes, with ALPH alpha; with the
                                SHA-256 of Pillow's decoded RGBA, for the VP8L and VP8 decoders
  webp_rgba_cog.gtif, webp_rgb.gtif + tiffs.json
                                GDAL COGs with WebP tiles (RGBA and RGB; lossless full resolution, and lossy overviews,
                                as GDAL makes them and as LINZ's are), per level the SHA-256 of the pixel-interleaved
                                samples as rasterio reads them; the LINZ crop's levels too
  linz_mahia_crop.gtif          a 200 x 160 m crop round Mahia LC-1 of LINZ hawkes-bay_2025-2026_0.2m tile
                                BJ42_5000_0510, resampled to 0.25 m, NZTM2000, RGBA, WebP lossless COG
  eri_lc39a_crop.gtif           a crop round LC-39A of NOAA ERI tile 20241013dC0803645w283645n, resampled to 2.5e-6
                                degrees, WGS 84, RGBA, LZW COG
  pages.json + ref_*.rgba       per crop: the L17 page at the site and the reference page: every texel centre's
                                lat/lon (esbaker.cubemap) taken into the crop's CRS by pyproj (LINZ: ITRF2014 ->
                                NZGD2000 at 2026.0 through the deformation model, then NZTM; ERI: no shift) and sampled
                                bilinearly; RGBA8, alpha 0 outside the crop
  nz_geo.json                   NZTM2000 forward points (pyproj) and ITRF2014 -> NZGD2000 displacements (PROJ's
                                deformation model) at several epochs, for GeoProjectionTests / the table check
"""
from __future__ import annotations

import hashlib
import io
import json
import math
import os
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", "..", "..", ".."))
sys.path.insert(0, os.path.join(REPO, "tools", "baker"))

from esbaker import cubemap  # noqa: E402

LINZ_TILE = "https://nz-imagery.s3-ap-southeast-2.amazonaws.com/hawkes-bay/hawkes-bay_2025-2026_0.2m/rgb/2193/BJ42_5000_0510.tiff"
ERI_TILE = "https://noaa-eri-pds.s3.amazonaws.com/2024_Hurricane_Milton/20241013d_RGB/20241013dC0803645w283645n.tif"
LC1 = (-39.2615, 177.8649)
LC39A = (28.6083, -80.6041)
LINZ_EPOCH = 2026.0
LEVEL = 17
PAY, GUT = 240, 8


def sha(a: np.ndarray) -> str:
    return hashlib.sha256(np.ascontiguousarray(a).tobytes()).hexdigest()


# ---- WebP images (Pillow) -------------------------------------------------------------------------------------------

def chunks(data: bytes) -> str:
    out, pos = [], 12
    while pos + 8 <= len(data):
        size = int.from_bytes(data[pos + 4:pos + 8], "little")
        out.append(data[pos:pos + 4].decode("latin1"))
        pos += 8 + size + (size & 1)
    return "+".join(out)


def webp_images():
    from PIL import Image
    out = os.path.join(HERE, "webp")
    os.makedirs(out, exist_ok=True)
    rng = np.random.default_rng(7)
    cases = []
    yy, xx = np.mgrid[0:97, 0:131]
    grad = np.stack([(xx * 2) % 256, (yy * 3) % 256, (xx + yy) % 256, np.full_like(xx, 255)], -1).astype(np.uint8)
    cases.append(("gradient_rgba", grad, dict(method=4)))
    noise = rng.integers(0, 256, (64, 80, 4), dtype=np.uint8)
    cases.append(("noise_rgba", noise, dict(method=6)))
    alpha = grad.copy()
    alpha[20:50, 30:90, 3] = 0
    alpha[60:70, :, 3] = 128
    cases.append(("alpha_holes_exact", alpha, dict(method=6, exact=True)))
    for ncol, name in ((2, "palette2"), (4, "palette4"), (13, "palette13"), (200, "palette200")):
        pal = rng.integers(0, 256, (ncol, 4), dtype=np.uint8)
        pal[:, 3] = 255
        idx = (np.sin(xx / 7.0) * np.cos(yy / 5.0) * ncol).astype(int) % ncol
        cases.append((name, pal[idx], dict(method=5)))
    import rasterio
    with rasterio.open(os.path.join(HERE, "..", "layers", "noaa14632_684000e_2877000n_crop.gtif")) as d:
        rgb = np.transpose(d.read([1, 2, 3])[:, :250, :300], (1, 2, 0))
    photo = np.concatenate([rgb, np.full(rgb.shape[:2] + (1,), 255, np.uint8)], -1)
    for m in (0, 3, 6):
        cases.append((f"photo_m{m}", photo, dict(method=m)))
    cases.append(("one_pixel", np.array([[[10, 200, 30, 255]]], np.uint8), dict()))
    cases.append(("thin_row", np.tile(grad[:1, :, :], (1, 1, 1)), dict(method=6)))
    cases.append(("thin_column", np.ascontiguousarray(grad[:, :1, :]), dict(method=6)))
    big = np.tile(grad, (6, 4, 1))[:513, :517]
    big[..., 0] = (big[..., 0].astype(int) + (np.arange(517)[None, :] // 9)).astype(np.uint8)
    cases.append(("big_513x517", big, dict(method=4)))
    lossy = []
    for q in (5, 40, 75, 95, 100):
        lossy.append((f"lossy_photo_q{q}", photo[:, :, :3], dict(quality=q, method=4)))
    lossy.append(("lossy_photo_m0", photo[:, :, :3], dict(quality=80, method=0)))
    lossy.append(("lossy_photo_m6", photo[:, :, :3], dict(quality=60, method=6)))
    lossy.append(("lossy_odd_37x23", np.ascontiguousarray(photo[100:123, 50:87, :3]), dict(quality=70)))
    lossy.append(("lossy_odd_1x1", np.ascontiguousarray(photo[:1, :1, :3]), dict(quality=70)))
    lossy.append(("lossy_odd_2x17", np.ascontiguousarray(photo[:17, :2, :3]), dict(quality=70)))
    lossy.append(("lossy_noise_q50", noise[:, :, :3], dict(quality=50)))
    lossy.append(("lossy_gradient", grad[:, :, :3], dict(quality=90)))
    pa = photo.copy()
    pa[..., 3] = np.clip(np.hypot(*np.mgrid[0:250, 0:300] - np.array([125, 150])[:, None, None]) * 2, 0, 255).astype(np.uint8)
    pa[:40, :60, 3] = 0
    lossy.append(("lossy_alpha_q80", pa, dict(quality=80)))
    lossy.append(("lossy_alpha_aq50", pa, dict(quality=80, alpha_quality=50)))
    lossy.append(("lossy_alpha_m6", pa, dict(quality=30, method=6)))
    meta = {}
    for name, arr, opts in lossy:
        im = Image.fromarray(arr, "RGBA" if arr.shape[2] == 4 else "RGB")
        buf = io.BytesIO()
        im.save(buf, "WEBP", lossless=False, **opts)
        data = buf.getvalue()
        with open(os.path.join(out, name + ".webp"), "wb") as f:
            f.write(data)
        dec = np.asarray(Image.open(io.BytesIO(data)).convert("RGBA"))
        meta[name] = {"width": dec.shape[1], "height": dec.shape[0], "sha256": sha(dec), "bytes": len(data)}
        print(f"webp/{name}.webp {dec.shape[1]}x{dec.shape[0]} {len(data)} bytes, chunks {chunks(data)}")
    for name, arr, opts in cases:
        im = Image.fromarray(arr, "RGBA")
        buf = io.BytesIO()
        im.save(buf, "WEBP", lossless=True, quality=100, **opts)
        data = buf.getvalue()
        with open(os.path.join(out, name + ".webp"), "wb") as f:
            f.write(data)
        dec = np.asarray(Image.open(io.BytesIO(data)).convert("RGBA"))
        meta[name] = {"width": dec.shape[1], "height": dec.shape[0], "sha256": sha(dec), "bytes": len(data)}
        print(f"webp/{name}.webp {dec.shape[1]}x{dec.shape[0]} {len(data)} bytes")
    with open(os.path.join(HERE, "webp.json"), "w") as f:
        json.dump(meta, f, indent=1)


# ---- crops ------------------------------------------------------------------------------------------------------------

def read_crop(url, bounds, res, crs_epsg):
    """Window of a remote COG resampled (average) to `res` CRS units per pixel over `bounds` (x0, y0, x1, y1)."""
    import rasterio
    from rasterio.enums import Resampling
    from rasterio.windows import from_bounds
    with rasterio.Env(GDAL_DISABLE_READDIR_ON_OPEN="EMPTY_DIR"):
        with rasterio.open("/vsicurl/" + url) as d:
            assert d.crs.to_epsg() == crs_epsg, d.crs
            x0, y0, x1, y1 = bounds
            w, h = round((x1 - x0) / res), round((y1 - y0) / res)
            win = from_bounds(x0, y0, x1, y1, d.transform)
            arr = d.read(window=win, out_shape=(d.count, h, w), resampling=Resampling.average, boundless=False)
    return arr


def write_cog(path, arr, epsg, transform, compress, **extra):
    import rasterio
    import rasterio.shutil
    from rasterio.crs import CRS
    tmp = path + ".src.tif"
    bands, h, w = arr.shape
    prof = dict(driver="GTiff", width=w, height=h, count=bands, dtype="uint8", crs=CRS.from_epsg(epsg), transform=transform,
                photometric="RGB")
    if bands == 4:
        prof["alpha"] = "YES"
    with rasterio.open(tmp, "w", **prof) as d:
        d.write(arr)
    rasterio.shutil.copy(tmp, path, driver="COG", compress=compress, blocksize=256, overview_resampling="average", **extra)
    os.remove(tmp)


def level_hashes(path):
    import rasterio
    recs = []
    with rasterio.open(path) as d:
        n = len(d.overviews(1))
        info = {"compress": d.profile.get("compress"), "bands": d.count, "block": list(d.block_shapes[0])}
    for i in range(-1, n):
        with rasterio.open(path, **({} if i < 0 else {"overview_level": i})) as d:
            a = np.transpose(d.read(), (1, 2, 0))
            recs.append({"width": d.width, "height": d.height, "sha256": sha(a)})
    info["levels"] = recs
    return info


def page_key(lat, lon, level):
    face, u, v = cubemap.latlon_to_face_uv(np.array([lat]), np.array([lon]))
    n = 1 << level
    return int(face[0]), level, int(np.floor(u[0] * n)), int(np.floor(v[0] * n))


def page_latlon(face, level, x, y):
    n = 1 << level
    t = (np.arange(256) + 0.5 - GUT) / PAY
    u = (x + t) / n
    v = (y + t) / n
    uu, vv = np.meshgrid(u, v)  # row = v
    lat, lon = cubemap.face_uv_to_latlon(face, uu.ravel(), vv.ravel())
    return np.asarray(lat), np.asarray(lon)


def sample(arr, transform, x, y):
    """Bilinear sample of a (bands, h, w) array at CRS (x, y) (pixel centres at integer + 0.5); alpha 0 outside."""
    from scipy import ndimage
    inv = ~transform
    col, row = inv * (x, y)
    col, row = np.asarray(col) - 0.5, np.asarray(row) - 0.5
    h, w = arr.shape[1:]
    inside = (col >= 0) & (col <= w - 1) & (row >= 0) & (row <= h - 1)
    out = np.zeros((len(x), 4), np.uint8)
    for b in range(min(arr.shape[0], 4)):
        out[:, b] = np.clip(np.round(ndimage.map_coordinates(arr[b].astype(np.float64), [row, col], order=1, mode="nearest")), 0, 255)
    out[:, 3] = np.where(inside, 255, 0)
    return out.reshape(256, 256, 4)


def crops():
    import pyproj
    from pyproj.transformer import TransformerGroup
    from rasterio.transform import from_origin
    pyproj.network.set_network_enabled(True)
    pages = {}

    # LINZ, Mahia LC-1: 200 x 160 m at 0.25 m inside tile BJ42_5000_0510 (2017600..2020000 E, 5640000..5643600 N).
    to_nztm = pyproj.Transformer.from_crs(4326, 2193, always_xy=True)
    cx, cy = to_nztm.transform(LC1[1], LC1[0])
    x0, y1 = math.floor(cx - 120), math.floor(cy + 80)
    x0 = min(x0, 2020000 - 200)
    b = (x0, y1 - 160, x0 + 200, y1)
    arr = read_crop(LINZ_TILE, b, 0.25, 2193)
    tr = from_origin(b[0], b[3], 0.25, 0.25)
    write_cog(os.path.join(HERE, "linz_mahia_crop.gtif"), arr, 2193, tr, "WEBP", quality=100)
    key = page_key(*LC1, LEVEL)
    lat, lon = page_latlon(*key)
    itrf_nzgd = TransformerGroup("EPSG:7912", "EPSG:4959", always_xy=True).transformers[0]
    lo2, la2, _ = itrf_nzgd.transform(lon, lat, np.zeros_like(lat), np.full_like(lat, LINZ_EPOCH))[:3]
    proj = pyproj.Transformer.from_crs(4167, 2193, always_xy=True)
    px, py = proj.transform(np.asarray(lo2), np.asarray(la2))
    ref = sample(arr, tr, np.asarray(px), np.asarray(py))
    ref.tofile(os.path.join(HERE, "ref_linz_mahia.rgba"))
    # The same without the datum shift, so the test can show the shift is what it measures.
    px0, py0 = to_nztm.transform(lon, lat)
    shift_m = float(np.hypot(np.mean(np.asarray(px) - px0), np.mean(np.asarray(py) - py0)))
    pages["linz_mahia"] = {"face": key[0], "level": key[1], "x": key[2], "y": key[3], "url_suffix": "/BJ42_5000_0510.tiff",
                           "crop": "linz_mahia_crop.gtif", "ref": "ref_linz_mahia.rgba", "shift_m": shift_m}
    print(f"linz crop {b}, page {key}, datum shift on the page {shift_m:.3f} m")

    # ERI, LC-39A: 0.0021 x 0.0018 degrees at 2.5e-6 degrees inside tile 0803645w283645n (-80.6126..-80.5999, 28.5999..28.6126).
    res = 2.5e-6
    lo0 = round(LC39A[1] - 0.00105, 6)
    la1 = round(LC39A[0] + 0.0009, 6)
    b = (lo0, la1 - 720 * res, lo0 + 840 * res, la1)
    arr = read_crop(ERI_TILE, b, res, 4326)
    tr = from_origin(b[0], b[3], res, res)
    write_cog(os.path.join(HERE, "eri_lc39a_crop.gtif"), arr, 4326, tr, "LZW")
    key = page_key(*LC39A, LEVEL)
    lat, lon = page_latlon(*key)
    ref = sample(arr, tr, lon, lat)
    ref.tofile(os.path.join(HERE, "ref_eri_lc39a.rgba"))
    pages["eri_lc39a"] = {"face": key[0], "level": key[1], "x": key[2], "y": key[3], "url_suffix": "/20241013dC0803645w283645n.tif",
                          "crop": "eri_lc39a_crop.gtif", "ref": "ref_eri_lc39a.rgba", "shift_m": 0.0}
    print(f"eri crop {b}, page {key}")
    with open(os.path.join(HERE, "pages.json"), "w") as f:
        json.dump(pages, f, indent=1)


def webp_cogs():
    from rasterio.transform import from_origin
    yy, xx = np.mgrid[0:300, 0:420]
    rgba = np.stack([(xx * 3 + yy) % 256, (yy * 5) % 256, ((xx // 7) * 40 + yy) % 256, np.where((xx - 200) ** 2 + (yy - 150) ** 2 < 90 ** 2, 0, 255)]).astype(np.uint8)
    rng = np.random.default_rng(3)
    rgba[:3, 100:140, 50:300] = rng.integers(0, 256, (3, 40, 250), dtype=np.uint8)
    rgba[:3][:, rgba[3] == 0] = 0  # GDAL keeps RGB under alpha 0 only with exact; make it irrelevant
    tr = from_origin(2000000.0, 5600000.0, 0.5, 0.5)
    meta = {}
    write_cog(os.path.join(HERE, "webp_rgba_cog.gtif"), rgba, 2193, tr, "WEBP", quality=100)
    meta["webp_rgba_cog.gtif"] = level_hashes(os.path.join(HERE, "webp_rgba_cog.gtif"))
    write_cog(os.path.join(HERE, "webp_rgb.gtif"), rgba[:3], 2193, tr, "WEBP", quality=100)
    meta["webp_rgb.gtif"] = level_hashes(os.path.join(HERE, "webp_rgb.gtif"))
    # The LINZ crop (made by "crops", which runs after this on a first build: rerun "cogs" then) has lossy overviews too.
    if os.path.exists(os.path.join(HERE, "linz_mahia_crop.gtif")):
        meta["linz_mahia_crop.gtif"] = level_hashes(os.path.join(HERE, "linz_mahia_crop.gtif"))
    for k, v in meta.items():
        print(k, v["compress"], v["bands"], [(l["width"], l["height"]) for l in v["levels"]])
    with open(os.path.join(HERE, "tiffs.json"), "w") as f:
        json.dump(meta, f, indent=1)


def nz_geo():
    import pyproj
    from pyproj.transformer import TransformerGroup
    pyproj.network.set_network_enabled(True)
    rng = np.random.default_rng(11)
    lat = rng.uniform(-47.3, -34.4, 300)
    lon = rng.uniform(166.4, 178.6, 300)
    fwd = pyproj.Transformer.from_crs(4167, 2193, always_xy=True)
    x, y = fwd.transform(lon, lat)
    t = TransformerGroup("EPSG:7912", "EPSG:4959", always_xy=True).transformers[0]
    disp = []
    pts = [(-39.2615, 177.8649)] + list(zip(rng.uniform(-46.5, -35.0, 60), rng.uniform(167.0, 178.4, 60)))
    for epoch in (2018.0, 2023.5, 2026.0, 2031.0):
        la = np.array([p[0] for p in pts]); lo = np.array([p[1] for p in pts])
        lo2, la2, _ = t.transform(lo, la, np.zeros_like(la), np.full_like(la, epoch))[:3]
        for i in range(len(pts)):
            disp.append({"lat": float(la[i]), "lon": float(lo[i]), "epoch": epoch, "lat2": float(la2[i]), "lon2": float(lo2[i])})
    out = {"proj": pyproj.proj_version_str, "pyproj": pyproj.__version__,
           "nztm": [{"lat": float(a), "lon": float(o), "x": float(p), "y": float(q)} for a, o, p, q in zip(lat, lon, x, y)],
           "deformation": disp}
    with open(os.path.join(HERE, "nz_geo.json"), "w") as f:
        json.dump(out, f, indent=0)
    print(f"nz_geo.json: {len(out['nztm'])} NZTM points, {len(disp)} displacements")


if __name__ == "__main__":
    what = sys.argv[1:] or ["webp", "cogs", "crops", "geo", "cogs"]
    if "webp" in what:
        webp_images()
    if "cogs" in what:
        webp_cogs()
    if "crops" in what:
        crops()
    if "geo" in what:
        nz_geo()
    if what[-1] == "cogs" and what.count("cogs") > 1:
        webp_cogs()

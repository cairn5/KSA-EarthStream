"""Make the small GeoTIFF fixtures for the C# TIFF reader tests (tests/EarthStream.Bake.Tests/TiffTests.cs).

Run from anywhere with the data venv (rasterio + GDAL + numpy), isolated mode:

    D:\\KSAData\\venv\\Scripts\\python.exe -I tests/EarthStream.Bake.Tests/Fixtures/make_fixtures.py

Writes next to this script:
  tiff/*.gtif     small TIFFs, one per layout the reader must handle (the extension is .gtif, not .tif,
                  because the repository ignores *.tif as bulk data)
  tiff/expected.json  per file and per level: size, block size, dtype, bands, transform (rasterio / GDAL
                  convention: pixel corners), EPSG, AREA_OR_POINT, nodata, and the SHA-256 of the whole
                  level as pixel-interleaved little-endian samples, plus a few sample pixels
  real_files.json windows from the real local source files (only if they exist; the test skips otherwise)

Content is deterministic: gradients + sine structure + seeded noise, so a wrong predictor or byte order shows.
"""
import hashlib
import json
import os
import shutil
import sys

import numpy as np
import rasterio
import rasterio.shutil
from rasterio.crs import CRS
from rasterio.enums import Resampling
from rasterio.transform import Affine
from rasterio.windows import Window

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "tiff")
TMP = os.path.join(HERE, "_tmp")


def content(h, w, bands, dtype, seed, lo, hi):
    """Smooth gradients + sines + noise, scaled into [lo, hi] and cast to dtype."""
    rng = np.random.default_rng(seed)
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float64)
    out = np.empty((bands, h, w), dtype=np.float64)
    for b in range(bands):
        f = (xx / max(w - 1, 1)) * (0.5 + 0.1 * b) + (yy / max(h - 1, 1)) * (0.4 - 0.05 * b)
        f += 0.15 * np.sin(xx / (7.0 + 3 * b)) * np.cos(yy / (11.0 + 2 * b))
        f += rng.normal(0.0, 0.004, size=(h, w))
        f = (f - f.min()) / (f.max() - f.min())
        # half of the 24 px cells are posterised fields (runs that compress, like real imagery's flat areas)
        flat = ((xx // 24 + yy // 24) % 2) == 0
        f = np.where(flat, np.round(f * 6) / 6, f)
        out[b] = lo + f * (hi - lo)
    if np.issubdtype(np.dtype(dtype), np.integer):
        out = np.round(out)
    return out.astype(dtype)


def write_gtiff(path, data, crs, transform, nodata=None, area_or_point=None, overviews=(), mask=None, **opts):
    bands, h, w = data.shape
    prof = dict(driver="GTiff", width=w, height=h, count=bands, dtype=data.dtype, crs=crs, transform=transform,
                nodata=nodata, **opts)
    with rasterio.open(path, "w", **prof) as d:
        d.write(data)
        if area_or_point:
            d.update_tags(AREA_OR_POINT=area_or_point)
        if mask is not None:
            d.write_mask(mask)
    if overviews:
        with rasterio.Env(GDAL_TIFF_OVR_BLOCKSIZE=str(opts.get("blockxsize", 128))):
            with rasterio.open(path, "r+") as d:
                d.build_overviews(list(overviews), Resampling.average)


def write_cog(path, data, crs, transform, nodata=None, area_or_point=None, **cog_opts):
    """GTiff in a temp file, then GDAL's COG driver (ghost area, overviews after the data, like the real sources)."""
    os.makedirs(TMP, exist_ok=True)
    tmp = os.path.join(TMP, os.path.basename(path) + ".src.tif")
    write_gtiff(tmp, data, crs, transform, nodata=nodata, area_or_point=area_or_point)
    rasterio.shutil.copy(tmp, path, driver="COG", **cog_opts)
    os.remove(tmp)


def level_record(ds):
    arr = ds.read()  # (bands, h, w)
    inter = np.ascontiguousarray(np.transpose(arr, (1, 2, 0)))
    inter = inter.astype(inter.dtype.newbyteorder("<"), copy=False)
    h, w = ds.height, ds.width
    pts = [(0, 0), (w - 1, h - 1), (w // 2, h // 3), (min(w - 1, 37), min(h - 1, 129))]
    samples = []
    for x, y in pts:
        v = arr[:, y, x]
        samples.append({"x": x, "y": y, "v": [float(t) if np.issubdtype(arr.dtype, np.floating) else int(t) for t in v]})
    t = ds.transform
    return {
        "width": w, "height": h,
        "transform": [t.a, t.b, t.c, t.d, t.e, t.f],
        "sha256": hashlib.sha256(inter.tobytes()).hexdigest(),
        "samples": samples,
    }


def describe(path, extra):
    rec = dict(extra)
    with rasterio.open(path) as d:
        rec.update({
            "dtype": d.dtypes[0], "bands": d.count, "width": d.width, "height": d.height,
            "block": list(d.block_shapes[0]),  # (rows, cols)
            "epsg": d.crs.to_epsg() if d.crs else None,
            "area_or_point": d.tags().get("AREA_OR_POINT"),
            "nodata": None if d.nodata is None else (str(d.nodata) if np.isnan(d.nodata) else d.nodata),
            "interleave": d.profile.get("interleave"),
            "compress": d.profile.get("compress"),
        })
        n_ovr = len(d.overviews(1))
    levels = []
    with rasterio.open(path) as d:
        levels.append(level_record(d))
    for i in range(n_ovr):
        with rasterio.open(path, overview_level=i) as d:
            levels.append(level_record(d))
    rec["levels"] = levels
    return rec


def main():
    if os.path.isdir(OUT):
        shutil.rmtree(OUT)
    os.makedirs(OUT)
    files = {}

    def add(name, extra, maker):
        path = os.path.join(OUT, name)
        maker(path)
        files[name] = describe(path, extra)
        print(f"{name}: {os.path.getsize(path)} bytes, {len(files[name]['levels'])} levels")

    utm14 = CRS.from_epsg(6343)

    # 1. NOAA-like: uint8 RGBN pixel-interleaved, DEFLATE, no predictor, 256 blocks, COG with overviews.
    add("noaa_u8x4_deflate_p1.gtif", {"predictor": 1},
        lambda p: write_cog(p, content(300, 400, 4, "uint8", 1, 0, 255), utm14,
                            Affine(0.25, 0, 681000.0, 0, -0.25, 2877000.0),
                            COMPRESS="DEFLATE", PREDICTOR="NO", BLOCKSIZE=256, OVERVIEW_COUNT=2,
                            RESAMPLING="AVERAGE"))

    # 2. NAIP-like: uint8 RGBN, DEFLATE predictor 2, GTiff with an internal mask (mask IFDs must be skipped).
    def naip(p):
        data = content(300, 520, 4, "uint8", 2, 0, 255)
        mask = np.full((300, 520), 255, np.uint8)
        mask[:20, :50] = 0
        write_gtiff(p, data, CRS.from_epsg(26914), Affine(0.6, 0, 650000.0, 0, -0.6, 2880000.0),
                    overviews=(2, 4), mask=mask, tiled=True, blockxsize=128, blockysize=128,
                    compress="deflate", predictor=2, interleave="pixel")
    add("naip_u8x4_deflate_p2_mask.gtif", {"predictor": 2}, naip)

    # 3. WorldCover-like: uint16 4 bands EPSG:4326, DEFLATE predictor 2, overviews 2/4/8, nodata 0.
    def wc(p):
        data = content(300, 330, 4, "uint16", 3, 1, 9000)
        data[:, 270:, 300:] = 0
        write_cog(p, data, CRS.from_epsg(4326), Affine(1 / 330, 0, 0.0, 0, -1 / 300, 31.0), nodata=0,
                  COMPRESS="DEFLATE", PREDICTOR="YES", BLOCKSIZE=128, OVERVIEW_COUNT=3, RESAMPLING="AVERAGE")
    add("worldcover_u16x4_deflate_p2.gtif", {"predictor": 2}, wc)

    # 4. 120 m mosaic-like: uint16 1 band in UTM 32N, DEFLATE no predictor, overviews.
    add("s2mosaic_u16_deflate_p1_utm.gtif", {"predictor": 1},
        lambda p: write_cog(p, content(400, 600, 1, "uint16", 4, 0, 12000), CRS.from_epsg(32632),
                            Affine(120.0, 0, 300000.0, 0, -120.0, 5300040.0),
                            COMPRESS="DEFLATE", PREDICTOR="NO", BLOCKSIZE=256, OVERVIEW_COUNT=3,
                            RESAMPLING="AVERAGE"))

    # 5. Copernicus-DEM-like: float32 EPSG:4326, DEFLATE predictor 3, PixelIsPoint.
    add("copdem_f32_deflate_p3_point.gtif", {"predictor": 3},
        lambda p: write_cog(p, content(300, 300, 1, "float32", 5, -12.5, 431.75), CRS.from_epsg(4326),
                            Affine(1 / 300, 0, -98.0 - 0.5 / 300, 0, -1 / 300, 26.0 + 0.5 / 300),
                            area_or_point="Point", COMPRESS="DEFLATE", PREDICTOR="YES", BLOCKSIZE=128,
                            OVERVIEW_COUNT=2, RESAMPLING="AVERAGE"))

    # 6. 3DEP-like: float32 UTM, LZW predictor 3, nodata -999999 with a nodata patch.
    def dep(p):
        data = content(270, 330, 1, "float32", 6, -3.0, 27.0)
        data[0, 200:, 250:] = -999999.0
        write_gtiff(p, data, CRS.from_epsg(26914), Affine(1.0, 0, 670000.0, 0, -1.0, 2880000.0), nodata=-999999.0,
                    overviews=(2,), tiled=True, blockxsize=128, blockysize=128, compress="lzw", predictor=3)
    add("3dep_f32_lzw_p3_nodata.gtif", {"predictor": 3}, dep)

    # 7. BigTIFF, little-endian, uint16 3 bands, DEFLATE predictor 2.
    add("bigtiff_u16x3_deflate_p2.gtif", {"predictor": 2},
        lambda p: write_gtiff(p, content(200, 260, 3, "uint16", 7, 0, 65535), CRS.from_epsg(32614),
                              Affine(10.0, 0, 500000.0, 0, -10.0, 3000000.0), overviews=(2,), tiled=True,
                              blockxsize=128, blockysize=128, compress="deflate", predictor=2, BIGTIFF="YES"))

    # 8. Big-endian classic TIFF, uint16 2 bands, DEFLATE predictor 2.
    add("bigendian_u16x2_deflate_p2.gtif", {"predictor": 2},
        lambda p: write_gtiff(p, content(150, 170, 2, "uint16", 8, 100, 60000), CRS.from_epsg(4326),
                              Affine(0.001, 0, 10.0, 0, -0.001, 50.0), overviews=(2,), tiled=True, blockxsize=64,
                              blockysize=64, compress="deflate", predictor=2, ENDIANNESS="BIG"))

    # 9. Big-endian BigTIFF, float32, LZW predictor 3, PixelIsPoint.
    add("bigendian_bigtiff_f32_lzw_p3.gtif", {"predictor": 3},
        lambda p: write_gtiff(p, content(140, 150, 1, "float32", 9, -500.0, 8848.0), CRS.from_epsg(4326),
                              Affine(0.01, 0, 86.0, 0, -0.01, 28.5), area_or_point="Point", overviews=(2,),
                              tiled=True, blockxsize=64, blockysize=64, compress="lzw", predictor=3,
                              ENDIANNESS="BIG", BIGTIFF="YES"))

    # 10. Band-separate (planar configuration 2), uint8 3 bands, LZW predictor 2.
    add("planar_u8x3_lzw_p2.gtif", {"predictor": 2},
        lambda p: write_gtiff(p, content(180, 190, 3, "uint8", 10, 0, 255), CRS.from_epsg(32614),
                              Affine(2.0, 0, 400000.0, 0, -2.0, 2900000.0), overviews=(2,), tiled=True,
                              blockxsize=64, blockysize=64, compress="lzw", predictor=2, interleave="band"))

    # 11. int32 and int16 with predictor 2, float64 with predictor 3 (and NaN nodata), uncompressed int16.
    add("int32_deflate_p2.gtif", {"predictor": 2},
        lambda p: write_gtiff(p, content(100, 130, 2, "int32", 11, -2_000_000, 2_000_000), CRS.from_epsg(4326),
                              Affine(0.01, 0, 0.0, 0, -0.01, 1.0), tiled=True, blockxsize=64, blockysize=64,
                              compress="deflate", predictor=2))
    add("int16_lzw_p2.gtif", {"predictor": 2},
        lambda p: write_gtiff(p, content(90, 110, 1, "int16", 12, -3000, 3000), CRS.from_epsg(4326),
                              Affine(0.01, 0, 0.0, 0, -0.01, 1.0), tiled=True, blockxsize=64, blockysize=64,
                              compress="lzw", predictor=2))

    def f64(p):
        data = content(100, 120, 1, "float64", 13, -1e5, 1e5)
        data[0, 10:20, 10:30] = np.nan
        write_gtiff(p, data, CRS.from_epsg(4326), Affine(0.01, 0, 0.0, 0, -0.01, 1.0), nodata=float("nan"),
                    tiled=True, blockxsize=64, blockysize=64, compress="deflate", predictor=3)
    add("float64_deflate_p3_nan.gtif", {"predictor": 3}, f64)
    add("int16_none.gtif", {"predictor": 1},
        lambda p: write_gtiff(p, content(70, 90, 1, "int16", 14, -300, 300), CRS.from_epsg(4326),
                              Affine(0.01, 0, 0.0, 0, -0.01, 1.0), tiled=True, blockxsize=32, blockysize=32,
                              compress="none"))

    # 12. Strips instead of tiles (last strip short), DEFLATE predictor 2.
    add("strips_u16_deflate_p2.gtif", {"predictor": 2},
        lambda p: write_gtiff(p, content(53, 77, 1, "uint16", 15, 0, 4000), CRS.from_epsg(4326),
                              Affine(0.01, 0, 0.0, 0, -0.01, 1.0), tiled=False, blockysize=10,
                              compress="deflate", predictor=2))

    # 13. Rotated geotransform (written as ModelTransformation), uncompressed.
    add("rotated_u8_none.gtif", {"predictor": 1},
        lambda p: write_gtiff(p, content(40, 50, 1, "uint8", 16, 0, 255), CRS.from_epsg(32614),
                              Affine(2.0, 0.5, 400000.0, 0.3, -2.0, 2900000.0), tiled=True, blockxsize=32,
                              blockysize=32))

    # 14. Unsupported compression (ZSTD) for the error test.
    add("unsupported_zstd.gtif", {"predictor": 1},
        lambda p: write_gtiff(p, content(64, 64, 1, "uint8", 17, 0, 255), CRS.from_epsg(4326),
                              Affine(0.01, 0, 0.0, 0, -0.01, 1.0), tiled=True, blockxsize=32, blockysize=32,
                              compress="zstd"))

    if os.path.isdir(TMP):
        shutil.rmtree(TMP)
    with open(os.path.join(OUT, "expected.json"), "w") as f:
        json.dump(files, f, indent=1)

    real_files()
    total = sum(os.path.getsize(os.path.join(dp, n)) for dp, _, ns in os.walk(HERE) for n in ns)
    print(f"Fixtures folder: {total} bytes")


REAL = [
    (r"D:\KSAData\raw\imagery\noaa_14632\2022_681000e_2877000n_orthomosaic.tif", [(0, 3000, 5000, 300, 200), (0, 11900, 11900, 100, 100), (3, 700, 400, 260, 300), (6, 0, 0, 188, 188)]),
    (r"D:\KSAData\raw\imagery\naip_2024\m_2509707_ne_14_060_20241014.tif", [(0, 5000, 6000, 600, 520), (0, 11000, 12100, 260, 260), (2, 1000, 1000, 300, 300)]),
    (r"D:\KSAData\raw\elevation\copdem_glo30\Copernicus_DSM_COG_10_N25_00_W098_00_DEM.tif", [(0, 1000, 1500, 1100, 300), (0, 3500, 3500, 100, 100), (2, 0, 0, 450, 450)]),
    (r"D:\KSAData\raw\elevation\usgs_1m\USGS_1M_14_x67y287_TX_LowerRioGrande_D22.tif", [(0, 4000, 4000, 600, 600), (0, 9900, 9900, 112, 112), (1, 2000, 2000, 300, 300)]),
]


def real_files():
    out = {}
    for path, wins in REAL:
        if not os.path.exists(path):
            continue
        rec = {"windows": []}
        with rasterio.open(path) as d:
            rec["epsg"] = d.crs.to_epsg()
            rec["area_or_point"] = d.tags().get("AREA_OR_POINT")
            rec["levels"] = [[d.width, d.height, list(d.transform)[:6]]]
            n_ovr = len(d.overviews(1))
        for i in range(n_ovr):
            with rasterio.open(path, overview_level=i) as d:
                rec["levels"].append([d.width, d.height, list(d.transform)[:6]])
        for lvl, x, y, w, h in wins:
            kw = {} if lvl == 0 else {"overview_level": lvl - 1}
            with rasterio.open(path, **kw) as d:
                arr = d.read(window=Window(x, y, w, h))
            inter = np.ascontiguousarray(np.transpose(arr, (1, 2, 0)))
            inter = inter.astype(inter.dtype.newbyteorder("<"), copy=False)
            first = arr[:, 0, 0]
            rec["windows"].append({"level": lvl, "x": x, "y": y, "w": w, "h": h,
                                   "sha256": hashlib.sha256(inter.tobytes()).hexdigest(),
                                   "first": [float(v) for v in first]})
        out[path] = rec
    with open(os.path.join(HERE, "real_files.json"), "w") as f:
        json.dump(out, f, indent=1)
    print(f"real files: {len(out)}")


if __name__ == "__main__":
    sys.exit(main())

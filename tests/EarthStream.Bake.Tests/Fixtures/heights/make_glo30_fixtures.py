"""Fixtures and reference pages for the GLO-30 height bake tests (design 10, section 10.8). Run once by hand.

    D:\\KSAData\\venv\\Scripts\\python.exe -I tests\\EarthStream.Bake.Tests\\Fixtures\\heights\\make_glo30_fixtures.py [--refs-only]

For each test page this plans, as the C# Glo30PageBaker does, which Copernicus DEM GLO-30 tiles, levels and windows
the bake reads (control-grid mapping of esbaker.resample.PageMapping, the on-demand filter rule of
esbaker.twin.choose_filter_coarse / plan_raster). Those windows, rounded out to 128 px fixture tiles, are copied from
the tiles into *sparse* fixture GeoTIFFs with the same size, levels and pixel grid as the live file: float32, DEFLATE
with the floating-point predictor (3) as the live files, PixelIsPoint. The two Starbase tiles are read from the local
copies on D:; the others once from the live bucket (rasterio, /vsicurl/). `.gtif` because .gitignore ignores *.tif.

Then an independent numpy reference renders each page from the fixtures and stores it as an rgba8-deflate blob
(esbaker.pack.encode_page) for BakeGlo30Tests: per tile, S x S bilinear sub-samples of (height x land, land, data),
data = a finite pixel of the file, land = data and not exactly 0; tiles summed; texel land when land/data >= 0.5,
height = max(sum(height x land) / sum(land), 0.15), else water at -0.3; coverage = data (the "full" coverage rule);
then esbaker.heightcodec.encode. Tiles that have no fixture are absent (all sea, a 404 in the live bucket).

--refs-only re-renders the references from the existing fixtures (no network, no D: tiles).
"""
from __future__ import annotations

import argparse
import json
import math
import os
import struct
import sys
import zlib

import numpy as np
import rasterio
from rasterio.windows import Window

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.abspath(os.path.join(HERE, "..", "..", "..", "..", "tools", "baker")))

from esbaker import heightcodec, pack, resample, twin  # noqa: E402
from esbaker.pages import PAGE_SIZE, Page, page_for_latlon, page_latlon_bounds  # noqa: E402

TILE = 128
URL_ROOT = "https://copernicus-dem-30m.s3.amazonaws.com/"
LOCAL = "D:/KSAData/raw/elevation/copdem_glo30"
GDAL_ENV = dict(GDAL_DISABLE_READDIR_ON_OPEN="EMPTY_DIR", CPL_VSIL_CURL_ALLOWED_EXTENSIONS=".tif",
                GDAL_HTTP_USERAGENT="earthstream-fixtures/0.1")
MAX_SUB = 4
WATER_MAX_M = np.float32(-0.3)
LAND_MIN_M = np.float32(0.15)

# (name, level, lat, lon, why). Tiles a page needs that are not in LIVE_OK are absent (sea) for the test.
PAGES = [
    ("glo_olma_L11", 11, 25.9967, -97.1544, "OLM-A, straddles N25W098 and N26W098; full resolution, beach and lagoon"),
    ("glo_coast_L9", 9, 25.99, -97.25, "Boca Chica coast and South Bay; overview /2, 2 x 2 sub-samples"),
    ("glo_gulf_L9", 9, 25.99, -97.10, "the Gulf off Boca Chica; the W097 tiles do not exist (all sea), so part of the page has no data"),
    ("glo_valley_L7", 7, 26.2, -98.3, "Rio Grande valley; overview /8, four tiles"),
    ("glo_alps_L10", 10, 45.9763, 7.6586, "Matterhorn, 4478 m; overview /2, steep relief"),
    ("glo_norway_L11", 11, 61.6364, 8.3125, "Galdhopiggen at 61.6 N, where tiles are 1800 px wide (2 arcsec longitude)"),
    ("glo_baltic_L5", 5, 60.13, 18.0, "the Baltic, a page ten degrees wide: in each tile's pixels it is far bigger than the tile"),
]
# Pages over so many tiles that only these get a fixture; the page's other tiles are absent.
ONLY = {"glo_baltic_L5": [(59, 18), (60, 17)]}


def page_tiles(name: str, page: Page):
    return [t for t in tiles_for(page) if name not in ONLY or t in ONLY[name]]



def tile_name(lat: int, lon: int) -> str:
    lon = ((lon + 180) % 360 + 360) % 360 - 180
    ns, ew = ("N" if lat >= 0 else "S"), ("E" if lon >= 0 else "W")
    return f"Copernicus_DSM_COG_10_{ns}{abs(lat):02d}_00_{ew}{abs(lon):03d}_00_DEM"


def tile_url(lat: int, lon: int) -> str:
    n = tile_name(lat, lon)
    return f"{URL_ROOT}{n}/{n}.tif"


def tiles_for(page: Page):
    lat_min, lat_max, lon_min, lon_max = page_latlon_bounds(page)
    lat0, lat1 = math.floor(max(lat_min, -90.0)), math.floor(min(lat_max, 89.999999))
    lon0, lon1 = math.floor(lon_min), math.floor(lon_max)
    if lon1 - lon0 >= 360:
        lon0, lon1 = -180, 179
    return [(la, lo) for la in range(lat0, lat1 + 1) for lo in range(lon0, lon1 + 1)]


class GloRaster:
    """One GLO-30 tile (a live URL, a local file or a fixture), with what twin.plan_raster asks of a raster."""

    def __init__(self, path: str, lat: int, lon: int):
        self.path, self.lat, self.lon = path, lat, lon
        self.name = tile_name(lat, lon)
        with rasterio.open(path) as ds:
            self.transform = ds.transform
            self.width, self.height = ds.width, ds.height
            n_ovr = len(ds.overviews(1))
            assert ds.dtypes[0] == "float32" and ds.count == 1
        self.level_shapes = [(self.height, self.width)]
        for k in range(n_ovr):
            with rasterio.open(path, overview_level=k) as o:
                self.level_shapes.append((o.height, o.width))

    def lonlat_to_pixel(self, lon, lat):
        centre = self.lon + 0.5
        lon = (np.asarray(lon, np.float64) - centre + 180.0) % 360.0 - 180.0 + centre
        inv = ~self.transform
        return inv.a * lon + inv.b * lat + inv.c, inv.d * lon + inv.e * lat + inv.f

    def level_scale(self, lvl):
        h, w = self.level_shapes[lvl]
        return w / self.width, h / self.height

    def level_for_mip(self, mip):
        best = 0
        for lvl, (h, w) in enumerate(self.level_shapes):
            if round(math.log2(self.width / w)) <= mip:
                best = lvl
        return best

    def read_raw(self, lvl, r0, r1, c0, c1):
        """float32 rows [r0, r1) x cols [c0, c1) of level lvl and a mask of pixels inside the image."""
        h, w = self.level_shapes[lvl]
        out = np.zeros((r1 - r0, c1 - c0), np.float32)
        inside = np.zeros(out.shape, bool)
        rr0, rr1, cc0, cc1 = max(r0, 0), min(r1, h), max(c0, 0), min(c1, w)
        if rr0 < rr1 and cc0 < cc1:
            kw = {} if lvl == 0 else {"overview_level": lvl - 1}
            with rasterio.open(self.path, **kw) as ds:
                out[rr0 - r0:rr1 - r0, cc0 - c0:cc1 - c0] = ds.read(1, window=Window(cc0, rr0, cc1 - cc0, rr1 - rr0))
            inside[rr0 - r0:rr1 - r0, cc0 - c0:cc1 - c0] = True
        return out, inside


def channels(raw, inside):
    data = inside & np.isfinite(raw) & (raw >= -1000.0)
    land = data & (raw != 0.0)
    img = np.zeros(raw.shape + (3,), np.float32)
    img[..., 0] = np.where(land, raw, 0.0)
    img[..., 1] = land
    img[..., 2] = data
    return img


def tile_contribution(page: Page, r: GloRaster):
    mp, pl = twin.plan_raster(page, r, MAX_SUB)
    if pl is None:
        return None, None
    raw, inside = r.read_raw(pl.level, pl.r_lo, pl.r_hi, pl.c_lo, pl.c_hi)
    img = channels(raw, inside)
    if not img[..., 2].any():
        return None, pl
    sx, sy = r.level_scale(pl.level)
    sub = pl.sub
    out = np.empty((PAGE_SIZE, PAGE_SIZE, 3), np.float32)
    for r0 in range(0, PAGE_SIZE, resample.ROW_BLOCK):
        rows = slice(r0 * sub, (r0 + resample.ROW_BLOCK) * sub)
        col, row = mp.sample_points(sub, rows)
        vals = resample.sample(img, col * sx - pl.c_lo, row * sy - pl.r_lo, "linear")   # always bilinear
        if sub > 1:
            hh = vals.shape[0] // sub
            vals = vals.reshape(hh, sub, PAGE_SIZE, sub, 3).mean(axis=(1, 3))
        out[r0:r0 + resample.ROW_BLOCK] = vals
    return out, pl


def render(name: str, page: Page, rasters: dict):
    acc = None
    plans = []
    for la, lo in page_tiles(name, page):
        r = rasters.get((la, lo))
        if r is None:
            plans.append((tile_name(la, lo), None))
            continue
        vals, pl = tile_contribution(page, r)
        plans.append((r.name, pl))
        if vals is None:
            continue
        acc = vals if acc is None else acc + vals
    if acc is None:
        return None, plans
    hl, l, d = acc[..., 0], acc[..., 1], acc[..., 2]
    ok = d > np.float32(1e-6)
    with np.errstate(divide="ignore", invalid="ignore"):
        land = ok & (l / d >= np.float32(0.5))
        h = np.where(land, np.maximum(hl / l, LAND_MIN_M), WATER_MAX_M).astype(np.float32)
    h = np.where(ok, h, np.float32(0.0))
    c = np.where(ok, np.clip(d, 0.0, 1.0), np.float32(0.0)).astype(np.float32)
    return heightcodec.encode(h.astype(np.float64), c.astype(np.float64)), plans


# ---- sparse float32 GeoTIFF writer (predictor 3) ---------------------------------------------

SHORT, LONG, ASCII, DOUBLE = 3, 4, 2, 12
_TFMT = {SHORT: "H", LONG: "I", DOUBLE: "d"}


def _entry(tag, typ, values):
    if typ == ASCII:
        data = values.encode("ascii") + b"\0"
        return tag, typ, len(data), data
    return tag, typ, len(values), struct.pack("<" + _TFMT[typ] * len(values), *values)


def _predict3(tile: np.ndarray) -> bytes:
    """TIFF floating-point predictor (Technical Note 3): per row, bytes split into planes, most significant first, then
    byte-wise horizontal differencing."""
    rows = []
    le = np.ascontiguousarray(tile.astype("<f4")).view(np.uint8).reshape(tile.shape[0], tile.shape[1], 4)
    for y in range(tile.shape[0]):
        planes = np.concatenate([le[y, :, 3], le[y, :, 2], le[y, :, 1], le[y, :, 0]])
        d = planes.copy()
        d[1:] = planes[1:] - planes[:-1]   # uint8 wraps
        rows.append(d.tobytes())
    return b"".join(rows)


def write_sparse_geotiff(path, shapes, tiles, transform):
    """shapes: [(h, w)] per level; tiles: {level: {(tx, ty): float32 (TILE, TILE)}}; transform: rasterio's (area) transform."""
    blobs = []
    for lvl, (h, w) in enumerate(shapes):
        across = (w + TILE - 1) // TILE
        for (tx, ty), arr in sorted(tiles.get(lvl, {}).items()):
            blobs.append((lvl, ty * across + tx, zlib.compress(_predict3(arr), 9)))
    ifds = []
    for lvl, (h, w) in enumerate(shapes):
        n = ((w + TILE - 1) // TILE) * ((h + TILE - 1) // TILE)
        e = [
            _entry(254, LONG, [0 if lvl == 0 else 1]),
            _entry(256, LONG, [w]), _entry(257, LONG, [h]),
            _entry(258, SHORT, [32]), _entry(259, SHORT, [8]),
            _entry(262, SHORT, [1]), _entry(277, SHORT, [1]), _entry(284, SHORT, [1]),
            _entry(317, SHORT, [3]), _entry(322, LONG, [TILE]), _entry(323, LONG, [TILE]),
            _entry(324, LONG, [0] * n), _entry(325, LONG, [0] * n), _entry(339, SHORT, [3]),
        ]
        if lvl == 0:
            a, b, c, d, ee, f = transform.a, transform.b, transform.c, transform.d, transform.e, transform.f
            assert b == 0 and d == 0
            e.append(_entry(33550, DOUBLE, [a, -ee, 0.0]))
            # PixelIsPoint: the tie point names the centre of pixel (0, 0).
            e.append(_entry(33922, DOUBLE, [0.0, 0.0, 0.0, c + a / 2, f + ee / 2, 0.0]))
            e.append(_entry(34735, SHORT, [1, 1, 0, 3, 1024, 0, 1, 2, 1025, 0, 1, 2, 2048, 0, 1, 4326]))
        ifds.append(sorted(e, key=lambda t: t[0]))

    def ifd_size(entries):
        return 2 + 12 * len(entries) + 4 + sum((len(d) + 1) & ~1 for _, _, _, d in entries if len(d) > 4)

    pos = 8
    ifd_pos = []
    for entries in ifds:
        ifd_pos.append(pos)
        pos += ifd_size(entries)
    offsets = [dict() for _ in shapes]
    for lvl, chunk, data in blobs:
        offsets[lvl][chunk] = (pos, len(data))
        pos += len(data)
    out = bytearray(b"II" + struct.pack("<HI", 42, ifd_pos[0]))
    for i, entries in enumerate(ifds):
        fixed = []
        for tag, typ, count, data in entries:
            if tag in (324, 325):
                vals = [0] * count
                for chunk, (off, ln) in offsets[i].items():
                    vals[chunk] = off if tag == 324 else ln
                data = struct.pack("<" + "I" * count, *vals)
            fixed.append((tag, typ, count, data))
        extra_pos = ifd_pos[i] + 2 + 12 * len(fixed) + 4
        body = bytearray(struct.pack("<H", len(fixed)))
        extra = bytearray()
        for tag, typ, count, data in fixed:
            if len(data) <= 4:
                body += struct.pack("<HHI", tag, typ, count) + data.ljust(4, b"\0")
            else:
                body += struct.pack("<HHII", tag, typ, count, extra_pos + len(extra))
                extra += data
                if len(extra) % 2:
                    extra += b"\0"
        body += struct.pack("<I", ifd_pos[i + 1] if i + 1 < len(ifds) else 0)
        assert len(out) == ifd_pos[i]
        out += body + extra
    for lvl, chunk, data in blobs:
        assert len(out) == offsets[lvl][chunk][0]
        out += data
    with open(path, "wb") as f:
        f.write(out)


# ---- making the fixtures ---------------------------------------------------------------------

def source_path(lat, lon):
    local = os.path.join(LOCAL, tile_name(lat, lon) + ".tif")
    return local if os.path.exists(local) else "/vsicurl/" + tile_url(lat, lon)


def make_fixtures():
    files = {}
    windows = {}   # (lat, lon) -> {level: set of (tx, ty)}
    rasters = {}
    with rasterio.Env(**GDAL_ENV):
        for name, level, lat, lon, why in PAGES:
            page = page_for_latlon(level, lat, lon)
            for la, lo in page_tiles(name, page):
                if (la, lo) not in rasters:
                    try:
                        rasters[(la, lo)] = GloRaster(source_path(la, lo), la, lo)
                    except rasterio.errors.RasterioIOError:
                        rasters[(la, lo)] = None   # 404: all sea
                        print(f"  {tile_name(la, lo)}: absent")
                        continue
                r = rasters[(la, lo)]
                if r is None:
                    continue
                _, pl = twin.plan_raster(page, r, MAX_SUB)
                if pl is None:
                    continue
                h, w = r.level_shapes[pl.level]
                need = windows.setdefault((la, lo), {}).setdefault(pl.level, set())
                for ty in range(max(pl.r_lo - 1, 0) // TILE, min(pl.r_hi + 1, h - 1) // TILE + 1):
                    for tx in range(max(pl.c_lo - 1, 0) // TILE, min(pl.c_hi + 1, w - 1) // TILE + 1):
                        need.add((tx, ty))
        for (la, lo), levels in sorted(windows.items()):
            r = rasters[(la, lo)]
            tiles = {}
            for lvl, keys in levels.items():
                h, w = r.level_shapes[lvl]
                kw = {} if lvl == 0 else {"overview_level": lvl - 1}
                with rasterio.open(r.path, **kw) as ds:
                    for tx, ty in sorted(keys):
                        arr = np.zeros((TILE, TILE), np.float32)
                        c0, r0 = tx * TILE, ty * TILE
                        cw, rh = min(TILE, w - c0), min(TILE, h - r0)
                        arr[:rh, :cw] = ds.read(1, window=Window(c0, r0, cw, rh))
                        tiles.setdefault(lvl, {})[(tx, ty)] = arr
            fn = f"{tile_name(la, lo)}.gtif"
            write_sparse_geotiff(os.path.join(HERE, fn), r.level_shapes, tiles, r.transform)
            files[tile_url(la, lo)] = fn
            # The fixture must read back as the source does where it was copied.
            f = GloRaster(os.path.join(HERE, fn), la, lo)
            assert f.level_shapes == r.level_shapes and all(abs(x - y) < 1e-12 for x, y in zip(f.transform, r.transform)), fn
            for lvl, keys in levels.items():
                tx, ty = sorted(keys)[0]
                a, _ = f.read_raw(lvl, ty * TILE, ty * TILE + 16, tx * TILE, tx * TILE + 16)
                b, _ = r.read_raw(lvl, ty * TILE, ty * TILE + 16, tx * TILE, tx * TILE + 16)
                assert np.array_equal(a, b), f"{fn} level {lvl} reads back differently"
            print(f"  {fn}: {sum(len(k) for k in levels.values())} tiles, {os.path.getsize(os.path.join(HERE, fn)) / 1e6:.2f} MB")
    return files


def render_refs(files):
    rasters = {}
    for url, fn in files.items():
        name = url.rsplit("/", 1)[1][:-4]
        ns, ew = name.split("_")[4], name.split("_")[6]
        lat = int(ns[1:]) * (1 if ns[0] == "N" else -1)
        lon = int(ew[1:]) * (1 if ew[0] == "E" else -1)
        rasters[(lat, lon)] = GloRaster(os.path.join(HERE, fn), lat, lon)
    out = []
    for name, level, lat, lon, why in PAGES:
        page = page_for_latlon(level, lat, lon)
        rgba, plans = render(name, page, rasters)
        assert rgba is not None, name
        blob, flags = pack.encode_page(rgba)
        fn = f"ref_{name}.espg"
        with open(os.path.join(HERE, fn), "wb") as f:
            f.write(blob)
        h, cov = heightcodec.decode(rgba)
        out.append({"name": name, "key": str(page), "face": page.face, "level": page.level, "x": page.x, "y": page.y, "why": why,
                    "ref": fn, "constant": bool(flags & pack.FLAG_CONSTANT),
                    "plans": [{"tile": t, **({} if pl is None else {"level": pl.level, "sub": pl.sub, "window": [pl.c_lo, pl.r_lo, pl.c_hi, pl.r_hi]})}
                              for t, pl in plans]})
        print(f"  {name} {page}: height {h[cov > 0].min():.2f}..{h[cov > 0].max():.2f} m, coverage>0 {np.mean(cov > 0):.3f}, "
              f"land {np.mean((cov > 0) & (h > 0)):.3f}, plans {[(t[-22:-4], pl and (pl.level, pl.sub)) for t, pl in plans]}")
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--refs-only", action="store_true")
    args = ap.parse_args()
    manifest = os.path.join(HERE, "glo30_fixtures.json")
    if args.refs_only:
        with open(manifest) as f:
            files = json.load(f)["files"]
    else:
        files = make_fixtures()
    pages = render_refs(files)
    with open(manifest, "w") as f:
        json.dump({"note": "made by make_glo30_fixtures.py; see its docstring", "tile": TILE, "files": files, "pages": pages}, f, indent=1)
    total = sum(os.path.getsize(os.path.join(HERE, fn)) for fn in os.listdir(HERE) if fn.endswith((".gtif", ".espg")))
    print(f"fixtures: {total / 1e6:.1f} MB")


if __name__ == "__main__":
    main()

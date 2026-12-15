"""Fixtures for the offline page-bake tests (design 10, section 10.4). Run once by hand; it reads the network.

    D:\\KSAData\\venv\\Scripts\\python.exe -I tests\\EarthStream.Bake.Tests\\Fixtures\\bake\\make_bake_fixtures.py [--reuse | --refs-only | --retile N]

For each test page, the Python twin (tools/baker/esbaker/twin.py) plans which live files, levels and
windows the bake reads. Those windows (rounded out to the fixture's tiles) are read from the live
WorldCover and 120 m mosaic COGs with rasterio and written into *sparse* fixture GeoTIFFs: the same
size, levels, CRS and pixel grid as the live file at every level, with only the tiles the pages read
present (DEFLATE, predictor 2, 128 px tiles; the rest are sparse, so they read as nodata 0), and inside
those tiles only the pixels of the windows the pages read (the rest are written as 0). WorldCover's
fourth band (B08, near-infrared, unused by the bake) is written as zeros to keep the folder small.
`.gtif` because .gitignore ignores *.tif.

Then the twin renders every page from the fixtures (and, to prove the fixtures hold everything the
page reads, from the live files too; the two must be identical), and stores the RGBA8 page as an
rgba8-deflate blob (esbaker.pack.encode_page) for the C# tests. The NOAA page reads the local file on
D: (skipped when it is absent).

--reuse takes the windows of pages already in bake_fixtures.json from the existing fixtures and reads
the network only for new pages (and the files' headers).
--refs-only re-renders the reference pages from the existing fixtures without touching the network.
--retile N rewrites the existing fixtures with N px tiles (no network): the tiles fetched before are
regrouped; parts of a bigger tile that were never fetched are zero. The pages then render identically.
"""
from __future__ import annotations

import argparse
import json
import logging
import math
import os
import re
import struct
import sys
import time
import zlib

import numpy as np
import rasterio
from rasterio.windows import Window

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.abspath(os.path.join(HERE, "..", "..", "..", "..", "tools", "baker")))

from esbaker import pack, twin  # noqa: E402
from esbaker.pages import Page  # noqa: E402

TILE = 128   # fixture tile size: smaller tiles waste less padding but need bigger offset tables
GDAL_ENV = dict(GDAL_DISABLE_READDIR_ON_OPEN="EMPTY_DIR", CPL_VSIL_CURL_ALLOWED_EXTENSIONS=".tif",
                GDAL_HTTP_USERAGENT="earthstream-fixtures/0.1", CPL_DEBUG="ON")

NOAA_PATH = "D:/KSAData/raw/imagery/noaa_14632/2022_684000e_2877000n_orthomosaic.tif"

# (name, source, page key, why)
PAGES = [
    ("wc_starbase_L12", "worldcover", "f3/L12/1790_1041", "OLM-A; straddles tiles N25W098 and N26W098; mip 0, 2x2 sub-samples"),
    ("wc_starbase_L10", "worldcover", "f3/L10/448_261", "coast south-east of Starbase; overview level 2, 2x2 sub-samples (on-demand coarse rule)"),
    ("wc_jorat_L11", "worldcover", "f4/L11/1987_910", "farmland and forest north of Lake Geneva, 46.55 N (4326 longitude stretch 1.45); overview level 1, 2x2"),
    ("s2m_starbase_L8", "s2mosaic", "f3/L8/111_65", "Starbase, zone 14R, three band files"),
    ("s2m_geneva_L8", "s2mosaic", "f4/L8/250_115", "straddles UTM zones 31T and 32T at 6 E"),
]
NOAA_PAGE = ("noaa_olma_L16", "cog", None, "NOAA 14632 tile 684000e 2877000n at OLM-A, EPSG:6343 with the ITRF2014 -> NAD83(2011) shift at 2023.0")


# ---- a minimal sparse GeoTIFF writer ---------------------------------------------------------

SHORT, LONG, ASCII, DOUBLE = 3, 4, 2, 12
_TSIZE = {SHORT: 2, LONG: 4, ASCII: 1, DOUBLE: 8}
_TFMT = {SHORT: "H", LONG: "I", DOUBLE: "d"}


def _entry(tag, typ, values):
    if typ == ASCII:
        data = values.encode("ascii") + b"\0"
        return tag, typ, len(data), data
    data = struct.pack("<" + _TFMT[typ] * len(values), *values)
    return tag, typ, len(values), data


def _predict2(tile: np.ndarray) -> np.ndarray:
    d = tile.copy()
    d[:, 1:, :] = tile[:, 1:, :] - tile[:, :-1, :]   # wraps in the unsigned type, as TIFF predictor 2
    return d


def write_sparse_geotiff(path, shapes, dtype, spp, tiles, transform, epsg, nodata, metadata_xml=None):
    """shapes: [(h, w)] per level; tiles: {level: {(tx, ty): array (TILE, TILE, spp)}}."""
    blobs = []        # (level, chunk index, bytes)
    for lvl, (h, w) in enumerate(shapes):
        across = (w + TILE - 1) // TILE
        for (tx, ty), arr in sorted(tiles.get(lvl, {}).items()):
            raw = np.ascontiguousarray(_predict2(arr.astype(dtype))).astype("<" + np.dtype(dtype).str[1:]).tobytes()
            blobs.append((lvl, ty * across + tx, zlib.compress(raw, 9)))
    bits = np.dtype(dtype).itemsize * 8
    ifds = []
    for lvl, (h, w) in enumerate(shapes):
        n = ((w + TILE - 1) // TILE) * ((h + TILE - 1) // TILE)
        e = [
            _entry(254, LONG, [0 if lvl == 0 else 1]),
            _entry(256, LONG, [w]), _entry(257, LONG, [h]),
            _entry(258, SHORT, [bits] * spp), _entry(259, SHORT, [8]),
            _entry(262, SHORT, [1]), _entry(277, SHORT, [spp]), _entry(284, SHORT, [1]),
            _entry(317, SHORT, [2]), _entry(322, LONG, [TILE]), _entry(323, LONG, [TILE]),
            _entry(324, LONG, [0] * n), _entry(325, LONG, [0] * n),
        ]
        if spp > 1:
            e.append(_entry(338, SHORT, [0] * (spp - 1)))
        e.append(_entry(339, SHORT, [1] * spp))
        if lvl == 0:
            a, b, c, d, ee, f = transform.a, transform.b, transform.c, transform.d, transform.e, transform.f
            assert b == 0 and d == 0, "north-up only"
            e.append(_entry(33550, DOUBLE, [a, -ee, 0.0]))
            e.append(_entry(33922, DOUBLE, [0.0, 0.0, 0.0, c, f, 0.0]))
            if epsg == 4326:
                keys = [1, 1, 0, 3, 1024, 0, 1, 2, 1025, 0, 1, 1, 2048, 0, 1, 4326]
            else:
                keys = [1, 1, 0, 3, 1024, 0, 1, 1, 1025, 0, 1, 1, 3072, 0, 1, epsg]
            e.append(_entry(34735, SHORT, keys))
            if metadata_xml:
                e.append(_entry(42112, ASCII, metadata_xml))
        e.append(_entry(42113, ASCII, f"{nodata:g}"))
        ifds.append(sorted(e, key=lambda t: t[0]))

    def ifd_size(entries):
        extra = sum((len(d) + 1) & ~1 for _, _, _, d in entries if len(d) > 4)
        return 2 + 12 * len(entries) + 4 + extra

    pos = 8
    ifd_pos = []
    for entries in ifds:
        ifd_pos.append(pos)
        pos += ifd_size(entries)
    # Tile data after the IFDs; fill in offsets and counts.
    offsets = [dict() for _ in shapes]
    for lvl, chunk, data in blobs:
        offsets[lvl][chunk] = (pos, len(data))
        pos += len(data)
    out = bytearray(b"II" + struct.pack("<HI", 42, ifd_pos[0]))
    for i, entries in enumerate(ifds):
        n = len(entries)
        fixed = []
        for tag, typ, count, data in entries:
            if tag in (324, 325):
                vals = [0] * count
                for chunk, (off, ln) in offsets[i].items():
                    vals[chunk] = off if tag == 324 else ln
                data = struct.pack("<" + "I" * count, *vals)
            fixed.append((tag, typ, count, data))
        extra_pos = ifd_pos[i] + 2 + 12 * n + 4
        body = bytearray(struct.pack("<H", n))
        extra = bytearray()
        for tag, typ, count, data in fixed:
            if len(data) <= 4:
                body += struct.pack("<HHI", tag, typ, count) + data.ljust(4, b"\0")
            else:
                body += struct.pack("<HHII", tag, typ, count, extra_pos + len(extra))
                extra += data
                if len(extra) % 2:
                    extra += b"\0"
        nxt = ifd_pos[i + 1] if i + 1 < len(ifds) else 0
        body += struct.pack("<I", nxt)
        assert len(out) == ifd_pos[i]
        out += body + extra
    for lvl, chunk, data in blobs:
        assert len(out) == offsets[lvl][chunk][0]
        out += data
    with open(path, "wb") as f:
        f.write(out)


# ---- planning and fetching -------------------------------------------------------------------

def fixture_name(url: str) -> str:
    m = re.search(r"_(\w\d\d\w\d\d\d)_S2RGBNIR\.tif$", url)
    if m:
        return f"wc_{m.group(1)}.gtif"
    m = re.search(r"mosaic-120\.s3\.amazonaws\.com/(\d+)/(\d+)/(\d+)/(\w+)/(B\d\d)\.tif$", url)
    if m:
        return f"s2m_{m.group(1)}_{m.group(2)}_{m.group(3)}_{m.group(4)}_{m.group(5)}.gtif"
    raise ValueError(url)


def rasters_for(source, page, opener):
    return twin.worldcover_rasters(page, opener) if source == "worldcover" else twin.mosaic_rasters(page, opener)


class ByteCounter(logging.Handler):
    """Sums the byte ranges GDAL's /vsicurl/ reports it downloads (CPL_DEBUG=ON)."""
    def __init__(self):
        super().__init__(logging.DEBUG)
        self.bytes = 0
        self.requests = 0

    def emit(self, record):
        msg = record.getMessage()
        for a, b in re.findall(r"Downloading (\d+)-(\d+)", msg):
            self.bytes += int(b) - int(a) + 1
            self.requests += 1


def fetch(pages, reuse: frozenset = frozenset()):
    """-> ({url: fixture info}, transfer stats, names of pages that read the network).

    Pages named in `reuse` (pages of the existing manifest) take their windows from the existing fixture files,
    which were written from exactly those windows; every other page reads the live files."""
    counter = ByteCounter()
    lg = logging.getLogger("rasterio")
    lg.setLevel(logging.DEBUG)
    lg.addHandler(counter)
    files = {}
    existing = {}
    fetched_pages = set()
    with rasterio.Env(**GDAL_ENV):
        for name, source, key, _ in pages:
            page = twin.parse_key(key)
            for r in rasters_for(source, page, twin.live_opener):
                _, pl = twin.plan_raster(page, r)
                if pl is None:
                    continue
                urls = [r.name] if source == "worldcover" else twin.mosaic_urls(*_period_cell(r.name))
                for ci, url in enumerate(urls):
                    info = files.setdefault(url, {"shapes": r.level_shapes, "transform": r.transform, "epsg": r.epsg,
                                                  "spp": 4 if source == "worldcover" else 1, "tiles": {}, "windows": []})
                    h, w = r.level_shapes[pl.level]
                    info["windows"].append((pl.level, pl.r_lo, pl.r_hi, pl.c_lo, pl.c_hi))
                    c0, c1 = max(pl.c_lo, 0) // TILE * TILE, min(-(-min(pl.c_hi, w) // TILE) * TILE, w)
                    r0, r1 = max(pl.r_lo, 0) // TILE * TILE, min(-(-min(pl.r_hi, h) // TILE) * TILE, h)
                    if c0 >= c1 or r0 >= r1:
                        continue
                    tiles = info["tiles"].setdefault(pl.level, {})
                    need = [(tx, ty) for ty in range(r0 // TILE, -(-r1 // TILE)) for tx in range(c0 // TILE, -(-c1 // TILE))]
                    fpath = os.path.join(HERE, fixture_name(url))
                    if name in reuse and os.path.exists(fpath):
                        if url not in existing:
                            existing[url] = read_sparse_tiles(fpath)
                        old_tile, old_levels = existing[url]
                        assert old_tile == TILE, "retile first"
                        have = old_levels.get(pl.level, {})
                        for k in need:     # absent tiles were all nodata (sparse)
                            if k in have:
                                old = tiles.get(k)
                                tiles[k] = have[k] if old is None else np.where(have[k] != 0, have[k], old)
                        continue
                    fetched_pages.add(name)
                    kw = {} if pl.level == 0 else {"overview_level": pl.level - 1}
                    with rasterio.open("/vsicurl/" + url, **kw) as ds:
                        bands = [1, 2, 3] if source == "worldcover" else [1]
                        data = ds.read(bands, window=Window(c0, r0, c1 - c0, r1 - r0))   # (b, h, w)
                    arr = np.zeros((r1 - r0, c1 - c0, info["spp"]), np.uint16)
                    arr[..., :len(bands)] = np.moveaxis(data, 0, -1)
                    for ty in range(r0 // TILE, -(-r1 // TILE)):
                        for tx in range(c0 // TILE, -(-c1 // TILE)):
                            t = np.zeros((TILE, TILE, info["spp"]), np.uint16)
                            ys, xs = ty * TILE - r0, tx * TILE - c0
                            part = arr[ys:ys + TILE, xs:xs + TILE]
                            t[:part.shape[0], :part.shape[1]] = part
                            if t.any():
                                old = tiles.get((tx, ty))
                                tiles[(tx, ty)] = t if old is None else np.where(t != 0, t, old)
    lg.removeHandler(counter)
    return files, {"bytes": counter.bytes, "requests": counter.requests}, fetched_pages



def _period_cell(name: str):
    m = re.search(r"amazonaws\.com/(\d+/\d+/\d+)/(\w+)$", name)
    return m.group(1), m.group(2)


def keep_windows_only(info):
    """Zero every pixel outside the exact windows the pages read (they compress to almost nothing)."""
    for lvl, tiles in info["tiles"].items():
        wins = [w for w in info["windows"] if w[0] == lvl]
        for (tx, ty), t in list(tiles.items()):
            keep = np.zeros(t.shape[:2], bool)
            for _, r0, r1, c0, c1 in wins:
                ys0, ys1 = max(r0 - ty * TILE, 0), min(r1 - ty * TILE, TILE)
                xs0, xs1 = max(c0 - tx * TILE, 0), min(c1 - tx * TILE, TILE)
                if ys0 < ys1 and xs0 < xs1:
                    keep[ys0:ys1, xs0:xs1] = True
            t = np.where(keep[..., None], t, 0).astype(t.dtype)
            if t.any():
                tiles[(tx, ty)] = t
            else:
                del tiles[(tx, ty)]


def write_fixtures(files):
    mapping = {}
    for url, info in files.items():
        keep_windows_only(info)
        fn = fixture_name(url)
        md = None
        if info["spp"] == 4:
            md = ("<GDALMetadata>" + "".join(f'<Item name="SCALE" sample="{b}" role="scale">0.0001</Item>' for b in range(4))
                  + '<Item name="fixture">sparse copy of the live file: only the tiles the page-bake tests read; band 4 zeroed</Item>'
                  + "</GDALMetadata>")
        write_sparse_geotiff(os.path.join(HERE, fn), info["shapes"], np.uint16, info["spp"], info["tiles"],
                             info["transform"], info["epsg"], 0, md)
        mapping[url] = fn
        # Check the fixture reads back as written, every stored tile, at every level.
        for lvl, tiles in info["tiles"].items():
            kw = {} if lvl == 0 else {"overview_level": lvl - 1}
            with rasterio.open(os.path.join(HERE, fn), **kw) as ds:
                assert (ds.height, ds.width) == tuple(info["shapes"][lvl])
                if lvl == 0:
                    assert ds.crs.to_epsg() == info["epsg"] and np.allclose(tuple(ds.transform), tuple(info["transform"]), rtol=0, atol=1e-12)
                for (tx, ty), t in tiles.items():
                    hh = min(TILE, ds.height - ty * TILE)
                    ww = min(TILE, ds.width - tx * TILE)
                    got = np.moveaxis(ds.read(window=Window(tx * TILE, ty * TILE, ww, hh)), 0, -1)
                    assert np.array_equal(got, t[:hh, :ww]), (fn, lvl, tx, ty)
    return mapping


def read_sparse_tiles(path):
    """Tiles present in a fixture written by write_sparse_geotiff -> (tile size, {level: {(tx, ty): array}})."""
    with open(path, "rb") as f:
        buf = f.read()
    assert buf[:4] == b"II*\0"
    (pos,) = struct.unpack_from("<I", buf, 4)
    out, lvl, tile = {}, 0, None
    while pos:
        (n,) = struct.unpack_from("<H", buf, pos)
        tags = {}
        for i in range(n):
            tag, typ, count, val = struct.unpack_from("<HHII", buf, pos + 2 + 12 * i)
            size = _TSIZE[typ] * count
            raw = buf[pos + 2 + 12 * i + 8:pos + 2 + 12 * i + 12] if size <= 4 else buf[val:val + size]
            tags[tag] = struct.unpack_from("<" + {SHORT: "H", LONG: "I", ASCII: "B", DOUBLE: "d"}[typ] * count, raw)
        w, h, spp, tile = tags[256][0], tags[257][0], tags[277][0], tags[322][0]
        across = (w + tile - 1) // tile
        tiles = {}
        for chunk, (off, cnt) in enumerate(zip(tags[324], tags[325])):
            if cnt:
                d = np.frombuffer(zlib.decompress(buf[off:off + cnt]), "<u2").reshape(tile, tile, spp)
                tiles[(chunk % across, chunk // across)] = np.cumsum(d, axis=1, dtype=np.uint16)
        out[lvl] = tiles
        lvl += 1
        (pos,) = struct.unpack_from("<I", buf, pos + 2 + 12 * n)
    return tile, out


def retile(mapping, new_tile):
    """Rewrites every fixture with new_tile px tiles from the tiles already in it."""
    global TILE
    for url, fn in mapping.items():
        path = os.path.join(HERE, fn)
        old_tile, levels = read_sparse_tiles(path)
        with rasterio.open(path) as ds:
            shapes = [(ds.height, ds.width)]
            for k in range(len(ds.overviews(1))):
                with rasterio.open(path, overview_level=k) as o:
                    shapes.append((o.height, o.width))
            transform, epsg, spp = ds.transform, ds.crs.to_epsg(), ds.count
        new = {}
        for lvl, tiles in levels.items():
            dst = new.setdefault(lvl, {})
            for (tx, ty), t in tiles.items():
                x0, y0 = tx * old_tile, ty * old_tile
                key = (x0 // new_tile, y0 // new_tile)
                nt = dst.setdefault(key, np.zeros((new_tile, new_tile, spp), np.uint16))
                ox, oy = x0 - key[0] * new_tile, y0 - key[1] * new_tile
                nt[oy:oy + old_tile, ox:ox + old_tile] = t[:new_tile - oy, :new_tile - ox]
        TILE = new_tile
        meta = None
        if spp == 4:
            meta = ("<GDALMetadata>" + "".join(f'<Item name="SCALE" sample="{b}" role="scale">0.0001</Item>' for b in range(4))
                    + '<Item name="fixture">sparse copy of the live file: only the tiles the page-bake tests read; band 4 zeroed</Item>'
                    + "</GDALMetadata>")
        write_sparse_geotiff(path, shapes, np.uint16, spp, new, transform, epsg, 0, meta)


def noaa_raster(path):
    return twin.CogRaster("noaa_14632", [path], (1, 2, 3), "srgb8", 1.0, None, epsg=6343,
                          datum_shift="itrf2014_to_nad83_2011", datum_epoch=2023.0)


def render_refs(mapping, check_live):
    """check_live: True (every page), False, or a set of page names to check against the live files."""
    from esbaker.pages import page_for_latlon
    opener = twin.map_opener({u: os.path.join(HERE, f) for u, f in mapping.items()})
    out = []
    for name, source, key, why in PAGES:
        page = twin.parse_key(key)
        rasters = rasters_for(source, page, opener)
        rgba, plans = twin.render(page, rasters, twin.DEFAULT_TONE)
        assert rgba is not None, name
        if check_live is True or (check_live and name in check_live):
            with rasterio.Env(**{k: v for k, v in GDAL_ENV.items() if k != "CPL_DEBUG"}):
                live, _ = twin.render(page, rasters_for(source, page, twin.live_opener), twin.DEFAULT_TONE)
            diff = np.abs(live.astype(int) - rgba.astype(int)).max()
            print(f"  {name}: fixture vs live max diff {diff}")
            assert diff == 0, f"{name}: the fixture does not hold everything the page reads"
        out.append(_ref(name, source, page, why, rgba, plans, tone=True))
    if os.path.exists(NOAA_PATH):
        page = page_for_latlon(16, 25.9967, -97.1544)
        rgba, plans = twin.render(page, [noaa_raster(NOAA_PATH)], None)
        out.append(_ref(NOAA_PAGE[0], "cog", page, NOAA_PAGE[3], rgba, plans, tone=False, path=NOAA_PATH))
    return out


def _ref(name, source, page, why, rgba, plans, tone, path=None):
    blob, flags = pack.encode_page(rgba)
    fn = f"ref_{name}.espg"
    with open(os.path.join(HERE, fn), "wb") as f:
        f.write(blob)
    rec = {"name": name, "source": source, "key": str(page), "face": page.face, "level": page.level, "x": page.x, "y": page.y,
           "why": why, "tone": twin.DEFAULT_TONE if tone else None, "ref": fn, "constant": bool(flags & pack.FLAG_CONSTANT),
           "plans": [{"raster": r, **({} if pl is None else {k: (float(v) if isinstance(v, float) else v) for k, v in pl.__dict__.items()})}
                     for r, pl in plans]}
    if path:
        rec["path"] = path
    print(f"  {name} {page}: alpha>0 {np.mean(rgba[..., 3] > 0):.3f}, plans {[(r.split('/')[-1][-30:], pl and (pl.level, pl.sub, pl.kernel)) for r, pl in plans]}")
    return rec


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--refs-only", action="store_true")
    ap.add_argument("--retile", type=int, default=0)
    ap.add_argument("--reuse", action="store_true", help="take windows already in the fixtures from there; fetch only new ones")
    args = ap.parse_args()
    manifest_path = os.path.join(HERE, "bake_fixtures.json")
    if args.retile:
        with open(manifest_path) as f:
            manifest = json.load(f)
        old = {p["name"]: open(os.path.join(HERE, p["ref"]), "rb").read() for p in manifest["pages"]}
        retile(manifest["files"], args.retile)
        args.refs_only = True
    if args.refs_only:
        with open(manifest_path) as f:
            manifest = json.load(f)
        mapping, stats = manifest["files"], manifest.get("fetched", {})
    else:
        t0 = time.time()
        reuse = frozenset()
        if args.reuse:
            with open(manifest_path) as f:
                reuse = frozenset(p["name"] for p in json.load(f)["pages"])
        files, stats, fetched_pages = fetch(PAGES, reuse)
        stats["seconds"] = round(time.time() - t0, 1)
        print(f"fetched {stats['bytes'] / 1e6:.2f} MB in {stats['requests']} requests, {stats['seconds']} s, for {sorted(fetched_pages)}")
        if args.reuse:
            with open(manifest_path) as f:
                prev = json.load(f).get("fetched", {})
            stats = {"bytes": prev.get("bytes", 0) + stats["bytes"], "requests": prev.get("requests", 0) + stats["requests"],
                     "seconds": round(prev.get("seconds", 0) + stats["seconds"], 1)}
        # Only files some page still reads.
        for fn in os.listdir(HERE):
            if fn.endswith(".gtif") and fn not in {fixture_name(u) for u in files}:
                os.remove(os.path.join(HERE, fn))
        mapping = write_fixtures(files)
        for fn in os.listdir(HERE):
            if fn.startswith("ref_") and fn[4:-5] not in {p[0] for p in PAGES} | {NOAA_PAGE[0]}:
                os.remove(os.path.join(HERE, fn))
    pages = render_refs(mapping, check_live=fetched_pages if args.reuse else not args.refs_only)
    if args.retile:
        for p in pages:
            assert open(os.path.join(HERE, p["ref"]), "rb").read() == old[p["name"]], f"{p['name']} changed on retiling"
    manifest = {"note": "made by make_bake_fixtures.py; see its docstring", "tile": args.retile or TILE, "files": mapping,
                "fetched": stats, "pages": pages}
    with open(manifest_path, "w") as f:
        json.dump(manifest, f, indent=1)
    total = sum(os.path.getsize(os.path.join(HERE, f)) for f in os.listdir(HERE))
    print(f"fixture folder {total / 1e6:.2f} MB")


if __name__ == "__main__":
    main()

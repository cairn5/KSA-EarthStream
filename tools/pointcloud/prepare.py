"""Fetch the Starbase part of the USGS 3DEP TX_LowerRioGrande_2_D22 lidar survey
(Entwine Point Tile octree on the public usgs-lidar-public S3 bucket) and turn it
into a level-of-detail dataset for the browser viewer in this folder.

Stages (all run by default):
  plan   - walk the EPT hierarchy, pick nodes that intersect the area (<= max depth)
  fetch  - download missing node .laz files, one request at a time (cached forever)
  build  - decode, crop, reproject to UTM 14N, colour from the NOAA ortho, build LOD

Usage examples:
  python prepare.py --area pada                 # Pad A only (default)
  python prepare.py --area wide                 # wider Starbase area
  python prepare.py --area 25.99,26.0,-97.16,-97.15 --max-depth 11
  python prepare.py --area wide --plan-only     # just report what would be fetched
  python prepare.py --area wide --no-fetch      # build from what is cached

The fetch stage stops at the first 403/429/5xx (or any other HTTP/network error);
re-running resumes with only the missing files.
"""

from __future__ import annotations

import argparse
import http.client
import json
import math
import os
import shutil
import sys
import time
import urllib.parse

import numpy as np

EPT_BASE = "https://s3-us-west-2.amazonaws.com/usgs-lidar-public/TX_LowerRioGrande_2_D22/"
RAW_DIR = r"D:\KSAData\raw\lidar_ept"
OUT_ROOT = r"D:\KSAData\work\pointcloud"
USER_AGENT = "KSA-EarthStream-pointcloud/0.1 (hobby flight-sim terrain project; sequential requests)"

ORTHO_LOCAL = r"D:\KSAData\raw\imagery\noaa_14632\2022_684000e_2877000n_orthomosaic.tif"
ORTHO_REMOTE = ("/vsicurl/https://coastalimagery.blob.core.windows.net/digitalcoast/"
                "BrownsvilleTX_RGBN_2022_14632/2022_684000e_2877000n_orthomosaic.tif")

# (lat_min, lat_max, lon_min, lon_max)
AREAS = {
    "pada": (25.990, 26.002, -97.163, -97.150),
    "wide": (25.982, 26.008, -97.195, -97.145),
}

# Fixed local origin: Pad A, EPSG:6343 (NAD83(2011) / UTM 14N), height 0 = NAVD88 0 m.
ORIGIN = (684750.0, 2876750.0, 0.0)
DST_CRS = "EPSG:6343"
SRC_CRS = "EPSG:3857"

NODE_CAPACITY = 65536          # points kept per LOD node before splitting
MAX_TREE_DEPTH = 14            # safety limit of the viewer quadtree

# Camera presets as offsets (m) from ORIGIN (east, north, NAVD88 height), placed on
# features found in the 2023 lidar itself: tower lattice at about (-52, -193) rising
# to ~150-159 m; ship+booster stack (9 m column) on the orbital launch mount at
# (-21, -193); the eight tank-farm tanks at (0..50, -100..-75), ~39 m; suborbital
# pads around (-310, -125); the shoreline at x ~ +330..400.  A preset is written to
# the index only when its target lies inside the built area.  "Overview" is computed
# from the bounds of each build.
PRESETS_LOCAL = [
    ("Pad A tower close-up", (-215.0, -340.0, 95.0), (-50.0, -193.0, 78.0)),
    ("Orbital launch mount", (45.0, -262.0, 42.0), (-21.0, -193.0, 24.0)),
    ("Tank farm",            (110.0, -8.0, 68.0), (22.0, -88.0, 16.0)),
    ("Beach",                (235.0, -430.0, 32.0), (365.0, -180.0, 1.0)),
    ("Suborbital pads",      (-420.0, -250.0, 75.0), (-310.0, -125.0, 10.0)),
]
# Wide builds only (targets outside Pad A), located in the wide build: the build
# site's mega bay (~102 m, cranes to ~135 m) at about (-3410, -1340) and high bay
# (~83 m) at (-3350, -1390).
PRESETS_WIDE = [
    ("Build site",           (-3020.0, -1660.0, 230.0), (-3390.0, -1340.0, 45.0)),
]

# EPT payload classification and the meaning the viewer gives it.
CLASS_NAMES = {
    0: "never classified", 1: "unclassified", 2: "ground", 3: "low vegetation",
    4: "medium vegetation", 5: "high vegetation", 6: "building", 7: "low noise",
    9: "water", 10: "rail", 11: "road surface", 13: "wire guard", 14: "wire conductor",
    15: "transmission tower", 17: "bridge deck", 18: "high noise", 20: "ignored ground",
    21: "snow", 22: "temporal exclusion",
}


def log(*a):
    print(*a, flush=True)


# --------------------------------------------------------------------------- fetching

class FetchStopped(RuntimeError):
    pass


class Fetcher:
    """Sequential, cached, polite HTTP fetcher.  Never re-fetches a cached file."""

    def __init__(self, base_url: str, cache_dir: str, allow_network: bool, delay: float = 0.1):
        self.base = base_url
        self.cache = cache_dir
        self.allow = allow_network
        self.delay = delay
        self.requests = 0
        self.bytes = 0
        self._last = 0.0
        self._conn = None
        u = urllib.parse.urlsplit(base_url)
        self._host, self._prefix = u.netloc, u.path

    def _download(self, rel: str, tmp: str):
        """One GET over a kept-alive HTTPS connection (reconnects once if the server
        closed an idle connection; that is not a retry of a failed request)."""
        for attempt in (0, 1):
            if self._conn is None:
                self._conn = http.client.HTTPSConnection(self._host, timeout=60)
            try:
                self._conn.request("GET", self._prefix + rel, headers={"User-Agent": USER_AGENT})
                resp = self._conn.getresponse()
            except (http.client.RemoteDisconnected, ConnectionResetError, BrokenPipeError):
                self._conn.close()
                self._conn = None
                if attempt == 0:
                    continue
                raise
            if resp.status != 200:
                resp.read()
                raise FetchStopped(f"HTTP {resp.status} {resp.reason} for {rel} - stopping (no retries)")
            with open(tmp, "wb") as f:
                shutil.copyfileobj(resp, f, 1 << 20)
            if resp.will_close:
                self._conn.close()
                self._conn = None
            return

    def local(self, rel: str) -> str:
        return os.path.join(self.cache, *rel.split("/"))

    def get(self, rel: str) -> str | None:
        path = self.local(rel)
        if os.path.exists(path):
            return path
        if not self.allow:
            return None
        wait = self.delay - (time.time() - self._last)
        if wait > 0:
            time.sleep(wait)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        tmp = path + ".part"
        try:
            self._download(rel, tmp)
        except FetchStopped:
            self._cleanup(tmp)
            raise
        except Exception as e:  # network trouble: stop as well, the next run resumes
            self._cleanup(tmp)
            raise FetchStopped(f"{type(e).__name__}: {e} for {rel} - stopping") from None
        finally:
            self._last = time.time()
            self.requests += 1
        os.replace(tmp, path)
        self.bytes += os.path.getsize(path)
        return path

    @staticmethod
    def _cleanup(tmp):
        try:
            os.remove(tmp)
        except OSError:
            pass


# --------------------------------------------------------------------------- EPT plan

def parse_area(text: str):
    if text in AREAS:
        return text, AREAS[text]
    parts = [float(v) for v in text.split(",")]
    if len(parts) != 4:
        raise SystemExit("--area must be a preset name or lat_min,lat_max,lon_min,lon_max")
    lat0, lat1, lon0, lon1 = parts
    return "custom", (min(lat0, lat1), max(lat0, lat1), min(lon0, lon1), max(lon0, lon1))


def area_to_mercator(area):
    from pyproj import Transformer
    lat0, lat1, lon0, lon1 = area
    t = Transformer.from_crs("EPSG:4326", SRC_CRS, always_xy=True)
    x0, y0 = t.transform(lon0, lat0)
    x1, y1 = t.transform(lon1, lat1)
    return (x0, y0, x1, y1)  # lat/lon rectangles map exactly onto Mercator rectangles


def key_str(k):
    return "%d-%d-%d-%d" % k


def node_cube(ept, k):
    b = ept["bounds"]
    d, x, y, z = k
    size = (b[3] - b[0]) / (1 << d)
    return (b[0] + x * size, b[1] + y * size, b[2] + z * size,
            b[0] + (x + 1) * size, b[1] + (y + 1) * size, b[2] + (z + 1) * size)


def plan_nodes(fetcher: Fetcher, ept, merc_box, max_depth: int, full_boxes=()):
    """Walk the hierarchy (fetching sub-hierarchy files as needed) and return
    [(key, count)] for every node whose XY extent intersects merc_box, down to
    max_depth - or to the full depth where the node also touches a full_boxes box."""
    hier = {}
    path = fetcher.get("ept-hierarchy/0-0-0-0.json")
    if path is None:
        raise SystemExit("root hierarchy not cached and network disabled")
    with open(path) as f:
        hier.update(json.load(f))
    ax0, ay0, ax1, ay1 = merc_box
    selected = []
    stack = [(0, 0, 0, 0)]
    missing_sub = 0
    while stack:
        k = stack.pop()
        ks = key_str(k)
        count = hier.get(ks)
        if count is None:
            continue
        c = node_cube(ept, k)
        if c[3] <= ax0 or c[0] >= ax1 or c[4] <= ay0 or c[1] >= ay1:
            continue
        if k[0] > max_depth and not any(
                c[0] < f[2] and c[3] > f[0] and c[1] < f[3] and c[4] > f[1] for f in full_boxes):
            continue
        if count == -1:
            p = fetcher.get(f"ept-hierarchy/{ks}.json")
            if p is None:
                missing_sub += 1
                continue
            with open(p) as f:
                hier.update(json.load(f))
            count = hier.get(ks, 0)
            if count == -1:
                raise SystemExit(f"sub-hierarchy {ks} does not resolve its own count")
        if count > 0:
            selected.append((k, count))
        d, x, y, z = k
        for dx in (0, 1):
            for dy in (0, 1):
                for dz in (0, 1):
                    stack.append((d + 1, 2 * x + dx, 2 * y + dy, 2 * z + dz))
    selected.sort()
    return selected, missing_sub


# --------------------------------------------------------------------------- ortho colour

class OrthoSampler:
    """Nearest-pixel RGB lookup in the NOAA 2022 ortho tiles (EPSG:6343, 25 cm).

    Uses every local tile of the 14632 set found next to ORTHO_LOCAL (the
    3 x 3 km tiles are named <E>e_<N>n), read block by block so a wide area never
    needs the whole raster in memory.  Only if ORTHO_LOCAL itself is missing is a
    single 0.5 m window of the remote COG read (once) and cached."""

    BLOCK = 512.0     # metres per read block

    def __init__(self, utm_box, cache_dir, allow_network):
        import glob
        self.sources = []
        self.source = None
        tiles = sorted(glob.glob(os.path.join(os.path.dirname(ORTHO_LOCAL), "*_orthomosaic.tif")))
        tiles = [t for t in tiles if self._usable(t)]
        if ORTHO_LOCAL not in tiles:
            cached = os.path.join(cache_dir, "ortho_window_%d_%d_%d_%d.tif" % tuple(map(int, utm_box)))
            if os.path.exists(cached):
                tiles.append(cached)
            elif allow_network:
                p = self._fetch_remote_window(utm_box, cached)
                if p:
                    tiles.append(p)
            else:
                log("  ortho: main local tile absent, no cached window and network disabled")
        self.sources = tiles
        if tiles:
            self.source = "; ".join(tiles)
        log(f"  ortho tiles: {len(tiles)}" + "".join(f"\n    {t}" for t in tiles))

    @staticmethod
    def _usable(path):
        """A tile still being downloaded fails to open or has no overviews yet."""
        import rasterio
        try:
            with rasterio.open(path) as ds:
                ok = ds.count >= 3 and ds.crs is not None and ds.crs.to_epsg() == 6343
                # read the last block: a truncated file fails here
                ds.read(1, window=((ds.height - 16, ds.height), (ds.width - 16, ds.width)))
                return ok
        except Exception as e:
            log(f"  ortho: skipping {path} ({type(e).__name__})")
            return False

    def sample(self, x, y):
        """Return (rgb uint8 (n,3), valid bool (n)).  x, y are EPSG:6343 metres."""
        import rasterio
        from rasterio.windows import Window
        n = len(x)
        out = np.zeros((n, 3), np.uint8)
        valid = np.zeros(n, bool)
        if not self.sources:
            return out, valid
        B = self.BLOCK
        bx = np.floor(x / B).astype(np.int64)
        by = np.floor(y / B).astype(np.int64)
        key = (bx - bx.min()) * (int(by.max() - by.min()) + 1) + (by - by.min())
        order = np.argsort(key, kind="stable")
        ks = key[order]
        starts = np.flatnonzero(np.r_[True, ks[1:] != ks[:-1]])
        ends = np.r_[starts[1:], len(ks)]
        for path in self.sources:
            with rasterio.open(path) as ds:
                t = ds.transform
                res, left, top = t.a, t.c, t.f
                for s, e in zip(starts, ends):
                    idx = order[s:e]
                    idx = idx[~valid[idx]]
                    if not len(idx):
                        continue
                    col = np.floor((x[idx] - left) / res).astype(np.int64)
                    row = np.floor((top - y[idx]) / res).astype(np.int64)
                    ok = (col >= 0) & (col < ds.width) & (row >= 0) & (row < ds.height)
                    if not ok.any():
                        continue
                    idx, col, row = idx[ok], col[ok], row[ok]
                    c0, r0 = int(col.min()), int(row.min())
                    w, h = int(col.max()) - c0 + 1, int(row.max()) - r0 + 1
                    px = ds.read([1, 2, 3], window=Window(c0, r0, w, h))[:, row - r0, col - c0].T
                    have = px.any(axis=1)     # all-zero pixels are outside the flown imagery
                    out[idx[have]] = px[have]
                    valid[idx[have]] = True
        return out, valid

    @staticmethod
    def _fetch_remote_window(utm_box, cached):
        """Read just the area window (at ~0.5 m, from an overview) from the remote COG once."""
        import rasterio
        from rasterio.windows import from_bounds
        env = dict(GDAL_DISABLE_READDIR_ON_OPEN="EMPTY_DIR", CPL_VSIL_CURL_USE_HEAD="NO",
                   GDAL_HTTP_USERAGENT=USER_AGENT, GDAL_HTTP_MAX_RETRY="0",
                   CPL_VSIL_CURL_ALLOWED_EXTENSIONS=".tif")
        x0, y0, x1, y1 = utm_box
        try:
            with rasterio.Env(**env), rasterio.open(ORTHO_REMOTE) as ds:
                b = ds.bounds
                cx0, cy0 = max(x0, b.left), max(y0, b.bottom)
                cx1, cy1 = min(x1, b.right), min(y1, b.top)
                if cx0 >= cx1 or cy0 >= cy1:
                    return None
                win = from_bounds(cx0, cy0, cx1, cy1, ds.transform).round_offsets().round_lengths()
                out_h, out_w = int(win.height) // 2, int(win.width) // 2   # 0.5 m: served by overview 2
                data = ds.read([1, 2, 3], window=win, out_shape=(3, out_h, out_w))
                t = ds.window_transform(win) * rasterio.Affine.scale(win.width / out_w, win.height / out_h)
                prof = dict(driver="GTiff", width=out_w, height=out_h, count=3, dtype="uint8",
                            crs=ds.crs, transform=t, compress="deflate", tiled=True)
        except Exception as e:
            log(f"  ortho: remote window read failed ({e}); continuing without colour")
            return None
        os.makedirs(os.path.dirname(cached), exist_ok=True)
        with rasterio.open(cached, "w", **prof) as dst:
            dst.write(data)
        return cached


# --------------------------------------------------------------------------- build

def load_points(fetcher, ept, nodes, merc_box):
    import laspy
    ax0, ay0, ax1, ay1 = merc_box
    parts = {k: [] for k in ("x", "y", "z", "i", "c", "r", "f")}
    total = 0
    t0 = time.time()
    for n, (k, _cnt) in enumerate(nodes):
        path = fetcher.local(f"ept-data/{key_str(k)}.laz")
        if not os.path.exists(path):
            continue
        las = laspy.read(path, laz_backend=laspy.LazBackend.LazrsParallel)
        x = np.asarray(las.x)
        y = np.asarray(las.y)
        m = (x >= ax0) & (x < ax1) & (y >= ay0) & (y < ay1)
        if not m.any():
            continue
        parts["x"].append(x[m])
        parts["y"].append(y[m])
        parts["z"].append(np.asarray(las.z)[m])
        parts["i"].append(np.asarray(las.intensity, dtype=np.uint16)[m])
        parts["c"].append(np.asarray(las.classification, dtype=np.uint8)[m])
        rn = np.minimum(np.asarray(las.return_number, dtype=np.uint8), 15)
        nr = np.minimum(np.asarray(las.number_of_returns, dtype=np.uint8), 15)
        parts["r"].append((rn | (nr << 4)).astype(np.uint8)[m])
        flags = np.zeros(len(x), np.uint8)
        dims = set(las.point_format.dimension_names)
        for bit, name in ((1, "synthetic"), (2, "key_point"), (3, "withheld"), (4, "overlap")):
            if name in dims:
                flags |= (np.asarray(las[name], dtype=np.uint8) & 1) << bit
        parts["f"].append(flags[m])
        total += int(m.sum())
        if (n + 1) % 200 == 0:
            log(f"  decoded {n + 1}/{len(nodes)} nodes, {total:,} pts in area ({time.time() - t0:.0f}s)")
    if total == 0:
        raise SystemExit("no points in area - nothing cached yet?")
    return {k: np.concatenate(v) for k, v in parts.items()}


def build_lod(pos, noise, write_node, capacity=NODE_CAPACITY):
    """Random-priority quadtree.

    Points are in (density-equalised) random order (array index == rank).  A node keeps the
    first `capacity` points (in rank order) that fall in its square; the rest go
    to its four quadrant children.  Every node is therefore a uniform random
    subsample of what its ancestors left behind, and drawing a node together with
    all its ancestors gives a uniform sample of that square whose density doubles
    (x4 per area) with each extra level.
    """
    xy = pos[:, :2]
    x0, y0 = (float(v) for v in xy.min(axis=0))
    x1, y1 = (float(v) for v in xy.max(axis=0))
    side = float(max(x1 - x0, y1 - y0)) * 1.0001 + 1e-3
    cx, cy = (x0 + x1) / 2.0, (y0 + y1) / 2.0
    root_box = (cx - side / 2, cy - side / 2, side)

    nodes = []
    # stack entries: (id, level, (bx, by, size), idx (rank-sorted), ancestor-idx-in-square, parent index)
    stack = [("r", 0, root_box, np.arange(len(pos), dtype=np.int64), np.zeros(0, np.int64), -1)]
    while stack:
        nid, level, (bx, by, size), idx, anc, parent = stack.pop()
        leaf = len(idx) <= capacity * 1.5 or level >= MAX_TREE_DEPTH
        own = idx if leaf else idx[:capacity]
        rest = None if leaf else idx[capacity:]
        # z extent of the node box from non-noise points (noise reaches 1.3 km up and
        # would make every box a tall column); noise-only nodes keep their own extent
        zz = pos[own[~noise[own]], 2]
        if not len(zz):
            zz = pos[own, 2]
        zmin, zmax = float(zz.min()), float(zz.max())
        # spacing of the rendered sample once this node and all its ancestors are
        # drawn, over the part of the square that holds points (sea without returns,
        # the crop edge etc. do not count) - read on a 32 x 32 occupancy grid
        allp = np.concatenate([anc, own])
        ci = np.clip(((xy[allp, 0] - bx) / size * 32).astype(np.int64), 0, 31)
        cj = np.clip(((xy[allp, 1] - by) / size * 32).astype(np.int64), 0, 31)
        occupied = len(np.unique(ci * 32 + cj)) / 1024.0
        spacing = math.sqrt(size * size * occupied / len(allp))
        me = len(nodes)
        nodes.append({"id": nid, "l": level, "n": int(len(own)), "s": round(spacing, 4),
                      "b": [bx, by, zmin, bx + size, by + size, zmax], "c": [], "p": parent})
        if parent >= 0:
            nodes[parent]["c"].append(me)
        write_node(nid, own)
        if leaf:
            continue
        half = size / 2
        mx, my = bx + half, by + half
        rx = xy[rest, 0] >= mx
        ry = xy[rest, 1] >= my
        both = np.concatenate([anc, own])
        bx_ = xy[both, 0] >= mx
        by_ = xy[both, 1] >= my
        for q, (qx, qy) in enumerate(((0, 0), (1, 0), (0, 1), (1, 1))):
            m = (rx == bool(qx)) & (ry == bool(qy))
            if not m.any():
                continue
            ma = (bx_ == bool(qx)) & (by_ == bool(qy))
            stack.append((nid + str(q), level + 1, (bx + qx * half, by + qy * half, half),
                          rest[m], both[ma], me))
    # propagate z bounds upward so a node's box contains its whole subtree
    for i in range(len(nodes) - 1, -1, -1):
        nd = nodes[i]
        if nd["p"] >= 0:
            pb = nodes[nd["p"]]["b"]
            pb[2] = min(pb[2], nd["b"][2])
            pb[5] = max(pb[5], nd["b"][5])
    for nd in nodes:
        nd["b"] = [round(v, 3) for v in nd["b"]]
    return nodes


def build(args, fetcher, ept, nodes_plan, merc_box, area_name, area):
    from pyproj import Transformer
    out_dir = os.path.join(OUT_ROOT, args.dataset)
    log(f"build -> {out_dir}")
    pts = load_points(fetcher, ept, nodes_plan, merc_box)
    n = len(pts["x"])
    log(f"  {n:,} points in area")

    t = Transformer.from_crs(SRC_CRS, DST_CRS, always_xy=True)
    ux = np.empty(n)
    uy = np.empty(n)
    step = 5_000_000
    for s in range(0, n, step):
        ux[s:s + step], uy[s:s + step] = t.transform(pts["x"][s:s + step], pts["y"][s:s + step])
    del pts["x"], pts["y"]
    ux += args.shift_e
    uy += args.shift_n

    utm_box = (float(ux.min()), float(uy.min()), float(ux.max()), float(uy.max()))
    sampler = OrthoSampler(utm_box, os.path.join(OUT_ROOT, "cache"), not args.no_fetch)
    t0 = time.time()
    rgb, has_rgb = sampler.sample(ux, uy)
    pts["f"] |= has_rgb.astype(np.uint8)        # flag bit 0: colour sampled from the ortho
    log(f"  coloured {has_rgb.mean() * 100:.1f}% of points from the ortho ({time.time() - t0:.0f}s)")

    pos = np.empty((n, 3), np.float32)
    pos[:, 0] = ux - ORIGIN[0]
    pos[:, 1] = uy - ORIGIN[1]
    pos[:, 2] = pts.pop("z") - ORIGIN[2]
    del ux, uy

    # LOD priority: a density-equalised random order.  Each point gets an arrival
    # time E * local_density with E ~ Exp(1) (weighted sampling without replacement,
    # weight 1/density), so the first k points of any region are close to a spatially
    # uniform sample even where full-density Pad A meets the thinner wide area.
    # Where the density is even this is a plain random permutation.
    rng = np.random.default_rng(20230201)
    cell = 8.0
    gx = np.floor((pos[:, 0] - pos[:, 0].min()) / cell).astype(np.int64)
    gy = np.floor((pos[:, 1] - pos[:, 1].min()) / cell).astype(np.int64)
    gk = gx * (int(gy.max()) + 1) + gy
    _, inv, cnt = np.unique(gk, return_inverse=True, return_counts=True)
    density = cnt[inv].astype(np.float64)
    del gx, gy, gk, inv, cnt
    perm = np.argsort(rng.standard_exponential(n) * density, kind="stable")
    del density
    pos = pos[perm]
    inten = pts["i"][perm]
    cls = pts["c"][perm]
    ret = pts["r"][perm]
    flg = pts["f"][perm]
    rgb = rgb[perm]
    del perm, pts

    nodes_dir = os.path.join(out_dir, "nodes")
    if os.path.isdir(nodes_dir):
        shutil.rmtree(nodes_dir)
    os.makedirs(nodes_dir)

    def write_node(nid, idx):
        # layout (little endian, struct-of-arrays, every block naturally aligned):
        #   float32 position[3n] | uint16 intensity[n] | uint8 rgb[3n] | uint8 class[n]
        #   | uint8 returns[n] | uint8 flags[n]
        with open(os.path.join(nodes_dir, nid + ".bin"), "wb") as f:
            f.write(np.ascontiguousarray(pos[idx]).astype("<f4").tobytes())
            f.write(inten[idx].astype("<u2").tobytes())
            f.write(np.ascontiguousarray(rgb[idx]).tobytes())
            f.write(cls[idx].tobytes())
            f.write(ret[idx].tobytes())
            f.write(flg[idx].tobytes())

    t0 = time.time()
    lod = build_lod(pos, (cls == 7) | (cls == 18), write_node)
    log(f"  LOD: {len(lod)} nodes, depth {max(nd['l'] for nd in lod)} ({time.time() - t0:.0f}s)")

    hist = np.bincount(cls, minlength=256)
    noise = (cls == 7) | (cls == 18)
    good = pos[~noise]
    zlo, zhi = np.percentile(good[:, 2], [0.5, 99.9]) if len(good) else (0.0, 1.0)
    ilo, ihi = np.percentile(inten[~noise], [1, 99]) if len(good) else (0, 65535)
    ground = pos[cls == 2, 2]

    bmin, bmax = pos.min(axis=0), pos.max(axis=0)
    presets = [{"name": nm, "position": list(p), "target": list(tg)} for nm, p, tg in PRESETS_LOCAL + PRESETS_WIDE
               if bmin[0] <= tg[0] <= bmax[0] and bmin[1] <= tg[1] <= bmax[1]]
    cx, cy = float(bmin[0] + bmax[0]) / 2, float(bmin[1] + bmax[1]) / 2
    ext = float(max(bmax[0] - bmin[0], bmax[1] - bmin[1]))
    presets.append({"name": "Overview", "target": [round(cx, 1), round(cy, 1), 0.0],
                    "position": [round(cx - 0.25 * ext, 1), round(cy - 0.75 * ext, 1), round(0.55 * ext, 1)]})

    index = {
        "format": "ksa-pointcloud-lod",
        "version": 1,
        "buildId": time.strftime("%Y%m%d%H%M%S"),
        "name": f"Starbase lidar ({area_name})",
        "source": {
            "survey": "USGS 3DEP TX_LowerRioGrande_2_D22 (flown Jan-Feb 2023)",
            "ept": EPT_BASE + "ept.json",
            "eptNodes": len(nodes_plan),
            "maxEptDepth": max(k[0] for k, _ in nodes_plan),
            "colour": "NOAA 2022 Brownsville RGBN ortho 14632" if sampler.source else None,
            "colourSource": sampler.source,
        },
        "area": {"latMin": area[0], "latMax": area[1], "lonMin": area[2], "lonMax": area[3]},
        "crs": {
            "horizontal": DST_CRS + " (NAD83(2011) / UTM zone 14N), reprojected from EPT EPSG:3857",
            "vertical": "NAVD88 height in metres (EPT Z passed through unchanged)",
            "local": "x = easting - origin[0], y = northing - origin[1], z = height - origin[2]",
        },
        "origin": list(ORIGIN),
        "shiftApplied": [args.shift_e, args.shift_n],
        "pointCount": int(n),
        "nodeCapacity": NODE_CAPACITY,
        "bounds": [round(float(v), 3) for v in (*pos.min(axis=0), *pos.max(axis=0))],
        "zRange": [round(float(zlo), 2), round(float(zhi), 2)],
        "groundMedianZ": round(float(np.median(ground)), 3) if len(ground) else None,
        "intensityRange": [int(ilo), int(ihi)],
        "layout": [
            {"name": "position", "type": "float32", "components": 3},
            {"name": "intensity", "type": "uint16", "components": 1},
            {"name": "rgb", "type": "uint8", "components": 3},
            {"name": "classification", "type": "uint8", "components": 1},
            {"name": "returns", "type": "uint8", "components": 1,
             "note": "low nibble return number, high nibble number of returns"},
            {"name": "flags", "type": "uint8", "components": 1,
             "note": "bit0 has ortho colour, bit1 synthetic, bit2 key point, bit3 withheld, bit4 overlap"},
        ],
        "nodeFile": "nodes/{id}.bin",
        "classHistogram": {str(c): int(hist[c]) for c in np.nonzero(hist)[0]},
        "classNames": {str(c): CLASS_NAMES.get(int(c), f"class {c}") for c in np.nonzero(hist)[0]},
        "presets": presets,
        "nodes": lod,
    }
    with open(os.path.join(out_dir, "index.json"), "w") as f:
        json.dump(index, f, separators=(",", ":"))
    size = sum(os.path.getsize(os.path.join(nodes_dir, fn)) for fn in os.listdir(nodes_dir))
    log(f"  wrote index.json + {len(lod)} node files ({size / 1e6:.0f} MB)")
    log(f"  local bounds {index['bounds']}")
    log(f"  z range (non-noise 0.5..99.9%) {index['zRange']}, ground median {index['groundMedianZ']}")
    log("  classes " + ", ".join(f"{c}:{v:,}" for c, v in index["classHistogram"].items()))


# --------------------------------------------------------------------------- main

def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--area", default="pada",
                    help="pada | wide | lat_min,lat_max,lon_min,lon_max (default pada)")
    ap.add_argument("--max-depth", type=int, default=30, help="deepest EPT depth to use (default: all)")
    ap.add_argument("--full-area", action="append", default=[],
                    help="area (name or bbox) kept at full depth despite --max-depth; repeatable")
    ap.add_argument("--dataset", default="starbase", help="output folder under %s" % OUT_ROOT)
    ap.add_argument("--plan-only", action="store_true", help="walk the hierarchy and report, no node fetch")
    ap.add_argument("--no-fetch", action="store_true", help="no network at all; use cached files")
    ap.add_argument("--no-build", action="store_true", help="fetch only")
    ap.add_argument("--shift-e", type=float, default=0.0, help="extra easting shift (m) applied to lidar")
    ap.add_argument("--shift-n", type=float, default=0.0, help="extra northing shift (m) applied to lidar")
    args = ap.parse_args()

    area_name, area = parse_area(args.area)
    fetcher = Fetcher(EPT_BASE, RAW_DIR, allow_network=not args.no_fetch)
    try:
        p = fetcher.get("ept.json")
        if p is None:
            raise SystemExit("ept.json not cached and network disabled")
        with open(p) as f:
            ept = json.load(f)
        merc_box = area_to_mercator(area)
        log(f"area {area_name} {area} -> EPSG:3857 {tuple(round(v, 1) for v in merc_box)}")
        full_boxes = [area_to_mercator(parse_area(a)[1]) for a in args.full_area]
        nodes_plan, missing_sub = plan_nodes(fetcher, ept, merc_box, args.max_depth, full_boxes)
    except FetchStopped as e:
        log(f"STOPPED during hierarchy walk: {e}")
        return 2
    by_depth = {}
    for k, c in nodes_plan:
        d = by_depth.setdefault(k[0], [0, 0])
        d[0] += 1
        d[1] += c
    log("plan: depth: nodes / points (whole nodes, before cropping)")
    for d in sorted(by_depth):
        log(f"  {d:2d}: {by_depth[d][0]:6d} / {by_depth[d][1]:,}")
    cached = sum(os.path.exists(fetcher.local(f"ept-data/{key_str(k)}.laz")) for k, _ in nodes_plan)
    log(f"  total {len(nodes_plan)} nodes, {sum(c for _, c in nodes_plan):,} pts; cached {cached}"
        + (f"; {missing_sub} sub-hierarchies not cached" if missing_sub else ""))
    if args.plan_only:
        return 0

    if not args.no_fetch:
        todo = [k for k, _ in nodes_plan if not os.path.exists(fetcher.local(f"ept-data/{key_str(k)}.laz"))]
        log(f"fetch: {len(todo)} node files missing")
        t0 = time.time()
        try:
            for i, k in enumerate(todo):
                fetcher.get(f"ept-data/{key_str(k)}.laz")
                if (i + 1) % 25 == 0 or i + 1 == len(todo):
                    el = time.time() - t0
                    log(f"  {i + 1}/{len(todo)}  {fetcher.bytes / 1e6:.1f} MB  {fetcher.bytes / 1e6 / max(el, 1e-3):.2f} MB/s")
        except FetchStopped as e:
            log(f"STOPPED: {e}")
            log("Re-run later to resume; building is skipped because the cache is incomplete.")
            return 2
    if args.no_build:
        return 0
    build(args, fetcher, ept, nodes_plan, merc_box, area_name, area)
    return 0


if __name__ == "__main__":
    sys.exit(main())

"""Lidar points around the buildings: node planning, polite fetching, and a cell cache.

The EPT nodes are decoded once, reprojected to EPSG:6343, cropped to a mask of the
buffered footprints, and written as 50 m cell files (npz) under WORK/points. Per-building
gathering then only reads a handful of small cell files, which keeps worker processes
cheap. The cell cache is rebuilt automatically when the set of cached nodes changes.
"""

from __future__ import annotations

import hashlib
import json
import math
import time
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

import numpy as np

from .ept import Ept
from .geo import lonlat_to_utm, merc_to_utm, utm_to_merc

FIELDS = ("e", "n", "z", "cls", "ret", "nret", "inten")
DROP_CLASSES = (7, 18)          # low / high noise


def item_boxes_merc(items, pad_m: float) -> np.ndarray:
    b = np.array([it.fp.polygon.bounds for it in items], float)
    b[:, :2] -= pad_m
    b[:, 2:] += pad_m
    # a UTM box maps to a slightly rotated merc quad; take the hull of all four corners
    xs, ys = [], []
    for ce, cn in ((0, 1), (2, 1), (0, 3), (2, 3)):
        x, y = utm_to_merc(b[:, ce], b[:, cn])
        xs.append(x)
        ys.append(y)
    xs, ys = np.array(xs), np.array(ys)
    return np.c_[xs.min(0), ys.min(0), xs.max(0), ys.max(0)]


def plan(ept: Ept, items, max_depth: int, pad_m: float, defer_area=None):
    """Ordered list of dicts {key, points, priority, deferred, cached}."""
    boxes = item_boxes_merc(items, pad_m)
    pri = np.array([it.priority for it in items])
    nodes, missing = ept.plan(boxes, max_depth)
    dbox = None
    if defer_area:
        lat0, lat1, lon0, lon1 = defer_area
        x, y = lonlat_to_utm(np.array([lon0, lon1]), np.array([lat0, lat1]))
        mx, my = utm_to_merc(x, y)
        dbox = (mx.min(), my.min(), mx.max(), my.max())
    out = []
    for key, n in nodes:
        x0, y0, _, x1, y1, _ = ept.node_box(key)
        hit = (boxes[:, 0] < x1) & (boxes[:, 2] > x0) & (boxes[:, 1] < y1) & (boxes[:, 3] > y0)
        p = int(pri[hit].min()) if hit.any() else 9
        deferred = bool(dbox and x0 < dbox[2] and x1 > dbox[0] and y0 < dbox[3] and y1 > dbox[1])
        out.append({"key": key, "points": n, "priority": p, "deferred": deferred, "cached": ept.has(key)})
    out.sort(key=lambda r: (r["deferred"], r["priority"], int(r["key"].split("-")[0])))
    return out, missing


def fetch(ept: Ept, rows, log=print, budget_files: int | None = None):
    todo = [r for r in rows if not ept.has(r["key"])]
    log(f"fetch: {len(todo)} of {len(rows)} nodes missing ({sum(r['points'] for r in todo):,} points)")
    t0 = time.time()
    for k, r in enumerate(todo):
        if budget_files is not None and k >= budget_files:
            break
        if ept.has(r["key"]):            # the other workflow may have just written it
            continue
        if not ept.fetch(r["key"]):
            if ept.stopped:
                log(f"fetch: stopped after {k} files: {ept.stopped}")
                break
        if (k + 1) % 20 == 0:
            dt = time.time() - t0
            log(f"  {k + 1}/{len(todo)}  {ept.fetched_bytes / 1e6:.1f} MB  {ept.fetched_bytes / 1e6 / max(dt, 1e-3):.2f} MB/s")
    log(f"fetch: done, {ept.fetched_files} files, {ept.fetched_bytes / 1e6:.1f} MB, stopped={ept.stopped}")


# ---------------------------------------------------------------- cell cache

class Mask:
    """1 m raster of 'near a building' in the working CRS."""

    def __init__(self, items, pad_m: float, res: float = 1.0):
        from rasterio.features import rasterize
        from rasterio.transform import from_origin
        b = np.array([it.fp.polygon.bounds for it in items])
        self.e0 = math.floor(b[:, 0].min() - pad_m - 2)
        self.n1 = math.ceil(b[:, 3].max() + pad_m + 2)
        w = int(math.ceil(b[:, 2].max() + pad_m + 2 - self.e0))
        h = int(math.ceil(self.n1 - (b[:, 1].min() - pad_m - 2)))
        self.res = res
        self.shape = (int(h / res) + 1, int(w / res) + 1)
        tr = from_origin(self.e0, self.n1, res, res)
        self.grid = rasterize(((it.fp.polygon.buffer(pad_m), 1) for it in items), out_shape=self.shape,
                              transform=tr, dtype="uint8").astype(bool)

    def test(self, e, n):
        c = ((e - self.e0) / self.res).astype(np.int64)
        r = ((self.n1 - n) / self.res).astype(np.int64)
        ok = (r >= 0) & (r < self.shape[0]) & (c >= 0) & (c < self.shape[1])
        out = np.zeros(len(e), bool)
        out[ok] = self.grid[r[ok], c[ok]]
        return out


_W = {}


def _init_worker(cache_dir, mask):
    _W["ept"] = Ept(Path(cache_dir), allow_network=False, log=lambda *a: None)
    _W["mask"] = mask


def _decode(key):
    d = _W["ept"].read(key)
    if d is None:
        return key, None
    keep = ~np.isin(d["cls"], DROP_CLASSES)
    e, n = merc_to_utm(d["x"][keep], d["y"][keep])
    m = _W["mask"].test(e, n)
    out = {"e": e[m], "n": n[m]}
    for f in ("z", "cls", "ret", "nret", "inten"):
        out[f] = d[f][keep][m]
    return key, out


def signature(keys) -> str:
    return hashlib.sha1("\n".join(sorted(keys)).encode()).hexdigest()[:16]


def build_cells(ept: Ept, rows, items, work: Path, pad_m: float, cell_m: float, workers: int, log=print) -> dict:
    cdir = work / "points"
    keys = sorted(r["key"] for r in rows if ept.has(r["key"]))
    # the cells are cropped to the buildings' mask, so a changed building list needs new cells too
    fp_sig = signature(f"{it.key}:{it.fp.polygon.wkb_hex[:64]}:{round(it.fp.polygon.area, 1)}" for it in items)
    sig = signature(keys + [f"footprints:{fp_sig}", f"pad:{pad_m}"])
    idx_path = cdir / "index.json"
    if idx_path.exists():
        idx = json.loads(idx_path.read_text())
        if idx.get("signature") == sig:
            log(f"cells: up to date ({len(keys)} nodes, {idx['points']:,} points)")
            return idx
    cdir.mkdir(parents=True, exist_ok=True)
    for old in cdir.glob("cell_*.npz"):
        old.unlink()
    mask = Mask(items, pad_m)
    t0 = time.time()
    parts = {f: [] for f in FIELDS}
    with ProcessPoolExecutor(max_workers=workers, initializer=_init_worker, initargs=(str(ept.cache), mask)) as ex:
        for k, (key, d) in enumerate(ex.map(_decode, keys, chunksize=4)):
            if d is None:
                continue
            for f in FIELDS:
                parts[f].append(d[f])
            if (k + 1) % 100 == 0:
                log(f"  decoded {k + 1}/{len(keys)} nodes ({time.time() - t0:.0f}s)")
    allp = {f: np.concatenate(parts[f]) if parts[f] else np.zeros(0) for f in FIELDS}
    ce = np.floor(allp["e"] / cell_m).astype(np.int64)
    cn = np.floor(allp["n"] / cell_m).astype(np.int64)
    order = np.lexsort((cn, ce))
    ce, cn = ce[order], cn[order]
    for f in FIELDS:
        allp[f] = allp[f][order]
    brk = np.flatnonzero((np.diff(ce) != 0) | (np.diff(cn) != 0)) + 1
    starts = np.r_[0, brk]
    ends = np.r_[brk, len(ce)]
    cells = []
    for s, t in zip(starts, ends):
        if t <= s:
            continue
        name = f"cell_{ce[s]}_{cn[s]}.npz"
        np.savez(cdir / name, **{f: allp[f][s:t] for f in FIELDS})
        cells.append([int(ce[s]), int(cn[s]), int(t - s)])
    idx = {"signature": sig, "nodes": len(keys), "points": int(len(ce)), "cell_m": cell_m, "cells": cells,
           "built": time.strftime("%Y-%m-%d %H:%M:%S")}
    idx_path.write_text(json.dumps(idx))
    log(f"cells: {len(cells)} cells, {len(ce):,} points from {len(keys)} nodes ({time.time() - t0:.0f}s)")
    return idx


class CellStore:
    def __init__(self, work: Path):
        self.dir = work / "points"
        idx = json.loads((self.dir / "index.json").read_text())
        self.cell_m = idx["cell_m"]
        self.have = {(c[0], c[1]) for c in idx["cells"]}
        self._cache = {}

    def _cell(self, ce, cn):
        k = (ce, cn)
        if k not in self._cache:
            if len(self._cache) > 64:
                self._cache.clear()
            with np.load(self.dir / f"cell_{ce}_{cn}.npz") as z:
                self._cache[k] = {f: z[f] for f in FIELDS}
        return self._cache[k]

    def box(self, e0, n0, e1, n1) -> dict:
        m = self.cell_m
        parts = []
        for ce in range(int(math.floor(e0 / m)), int(math.floor(e1 / m)) + 1):
            for cn in range(int(math.floor(n0 / m)), int(math.floor(n1 / m)) + 1):
                if (ce, cn) not in self.have:
                    continue
                c = self._cell(ce, cn)
                s = (c["e"] >= e0) & (c["e"] <= e1) & (c["n"] >= n0) & (c["n"] <= n1)
                parts.append({f: c[f][s] for f in FIELDS})
        if not parts:
            return {f: np.zeros(0) for f in FIELDS}
        return {f: np.concatenate([p[f] for p in parts]) for f in FIELDS}

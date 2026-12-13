"""Entwine Point Tile (EPT) access with a shared on-disk cache.

Cache layout (shared with tools/pointcloud/prepare.py, which may be filling it at the
same time):
    <cache>/ept.json
    <cache>/ept-hierarchy/D-X-Y-Z.json
    <cache>/ept-data/D-X-Y-Z.laz
Files are only ever written as '<name>.roofs-<pid>.tmp' and then renamed into place, so a
concurrent reader never sees a partial file.

Network policy: one request at a time, a polite User-Agent, a short pause between
requests, no retries. Any HTTP 403/429/5xx (or a network error) stops all fetching for
the rest of the run; processing continues with what is cached.
"""

from __future__ import annotations

import json
import os
import time
import urllib.error
import urllib.request
from pathlib import Path

import numpy as np

BASE_URL = "https://s3-us-west-2.amazonaws.com/usgs-lidar-public/TX_LowerRioGrande_2_D22/"
USER_AGENT = "KSA-EarthStream-roofs/0.1 (offline building reconstruction for a game mod; sequential, cached)"


class FetchStopped(RuntimeError):
    pass


class Ept:
    def __init__(self, cache_dir: Path, allow_network: bool = False, base_url: str = BASE_URL,
                 delay_s: float = 0.25, log=print):
        self.cache = Path(cache_dir)
        self.base = base_url
        self.allow = allow_network
        self.delay = delay_s
        self.log = log
        self.stopped: str | None = None
        self.fetched_bytes = 0
        self.fetched_files = 0
        meta = self._get("ept.json")
        if meta is None:
            raise FileNotFoundError(f"{self.cache / 'ept.json'} missing and network disabled")
        self.meta = json.loads(meta)
        self.bounds = np.array(self.meta["bounds"], float)
        self.cube = self.bounds[3] - self.bounds[0]
        self._hier: dict[str, int] = {}
        self._loaded_hier: set[str] = set()
        self._load_hier("0-0-0-0")

    # ------------------------------------------------------------------ files
    def _path(self, rel: str) -> Path:
        return self.cache / rel

    def _get(self, rel: str) -> bytes | None:
        p = self._path(rel)
        if p.exists():
            return p.read_bytes()
        if not self.allow or self.stopped:
            return None
        time.sleep(self.delay)
        req = urllib.request.Request(self.base + rel, headers={"User-Agent": USER_AGENT})
        try:
            with urllib.request.urlopen(req, timeout=120) as r:
                body = r.read()
        except urllib.error.HTTPError as e:
            if e.code == 404:
                return None
            self.stopped = f"HTTP {e.code} on {rel}"
            self.log(f"ept: fetching stopped: {self.stopped}")
            raise FetchStopped(self.stopped)
        except Exception as e:  # network trouble: stop, never loop
            self.stopped = f"{type(e).__name__} on {rel}: {e}"
            self.log(f"ept: fetching stopped: {self.stopped}")
            raise FetchStopped(self.stopped)
        p.parent.mkdir(parents=True, exist_ok=True)
        tmp = p.with_name(p.name + f".roofs-{os.getpid()}.tmp")
        tmp.write_bytes(body)
        os.replace(tmp, p)
        self.fetched_bytes += len(body)
        self.fetched_files += 1
        return body

    def _load_hier(self, key: str) -> bool:
        if key in self._loaded_hier:
            return True
        try:
            raw = self._get(f"ept-hierarchy/{key}.json")
        except FetchStopped:
            raw = None
        if raw is None:
            return False
        self._hier.update(json.loads(raw))
        self._loaded_hier.add(key)
        return True

    # ------------------------------------------------------------------ geometry
    def node_box(self, key: str):
        d, x, y, z = (int(v) for v in key.split("-"))
        s = self.cube / (1 << d)
        b = self.bounds
        return (b[0] + x * s, b[1] + y * s, b[2] + z * s, b[0] + (x + 1) * s, b[1] + (y + 1) * s, b[2] + (z + 1) * s)

    def plan(self, boxes: np.ndarray, max_depth: int) -> tuple[list[tuple[str, int]], list[str]]:
        """Nodes (key, point count) up to max_depth that intersect any of the 2D merc boxes
        (N x 4: x0, y0, x1, y1). Second value: hierarchy pages that could not be loaded."""
        out, missing = [], []
        boxes = np.asarray(boxes, float)

        def visit(key, sel):
            n = self._hier.get(key)
            if n is None:
                return
            if n == -1:
                if not self._load_hier(key):
                    missing.append(key)
                    return
                n = self._hier.get(key)
                if n is None or n == -1:
                    missing.append(key)
                    return
            x0, y0, _, x1, y1, _ = self.node_box(key)
            b = boxes[sel]
            hit = (b[:, 0] < x1) & (b[:, 2] > x0) & (b[:, 1] < y1) & (b[:, 3] > y0)
            if not hit.any():
                return
            sel = sel[hit]
            if n > 0:
                out.append((key, n))
            d, x, y, z = (int(v) for v in key.split("-"))
            if d >= max_depth:
                return
            for dx in (0, 1):
                for dy in (0, 1):
                    for dz in (0, 1):
                        visit(f"{d + 1}-{2 * x + dx}-{2 * y + dy}-{2 * z + dz}", sel)

        visit("0-0-0-0", np.arange(len(boxes)))
        return out, missing

    def has(self, key: str) -> bool:
        return self._path(f"ept-data/{key}.laz").exists()

    def fetch(self, key: str) -> bool:
        if self.has(key):
            return True
        try:
            return self._get(f"ept-data/{key}.laz") is not None
        except FetchStopped:
            return False

    def read(self, key: str) -> dict | None:
        """Decode a cached node. Returns merc x, y, NAVD88 z and per-point attributes."""
        import laspy
        p = self._path(f"ept-data/{key}.laz")
        if not p.exists():
            return None
        las = laspy.read(str(p))
        return {
            "x": np.asarray(las.x, np.float64),
            "y": np.asarray(las.y, np.float64),
            "z": np.asarray(las.z, np.float32),
            "cls": np.asarray(las.classification, np.uint8),
            "ret": np.asarray(las.return_number, np.uint8),
            "nret": np.asarray(las.number_of_returns, np.uint8),
            "inten": np.asarray(las.intensity, np.uint16),
        }

"""XYZ tile rendering with an on-disk PNG cache keyed by each layer's data signature.

Layout: tiles/<layer>/<folder signature>/<z>/<x>/<y>[_opts][~<tile signature>].png. The
folder signature covers layer-wide styling (older folders are deleted); the tile signature
covers just the input files under that tile (see Layer.cache_key).
"""

import hashlib
import io
import os
import re
import shutil
import threading
import time

import numpy as np
from PIL import Image

from . import webmerc
from .sources import intersects, log

TILE = webmerc.TILE


def encode_png(rgba):
    buf = io.BytesIO()
    Image.fromarray(rgba, "RGBA").save(buf, "PNG", compress_level=3)
    return buf.getvalue()


def decode_png(data):
    return np.asarray(Image.open(io.BytesIO(data)).convert("RGBA"))


def folder_name(sig):
    """A signature as a safe folder name: kept readable when it already is one (style keys
    can hold ':' and ',' from ramp ranges, which Windows paths cannot)."""
    if not sig:
        return "static"
    if re.fullmatch(r"[A-Za-z0-9_.\-]{1,48}", sig):
        return sig
    return hashlib.sha1(sig.encode()).hexdigest()[:16]


EMPTY_PNG = encode_png(np.zeros((TILE, TILE, 4), np.uint8))


class TileService:
    def __init__(self, catalogue, max_parallel=4):
        self.cat = catalogue
        self.root = os.path.join(catalogue.ctx.cache_root, "tiles")
        # Rendering reads big rasters; bound the parallelism so memory stays sane.
        self._gate = threading.Semaphore(max_parallel)
        self._live_sig = {}
        self._lock = threading.Lock()

    def _cache_dir(self, layer_id, sig):
        sig = folder_name(sig)
        with self._lock:
            if self._live_sig.get(layer_id) != sig:
                self._live_sig[layer_id] = sig
                self._prune(layer_id, keep=sig)
        return os.path.join(self.root, layer_id, sig)

    def _prune(self, layer_id, keep):
        """Delete this layer's tiles rendered from an older set of source files."""
        base = os.path.join(self.root, layer_id)
        if not os.path.isdir(base):
            return
        for d in os.listdir(base):
            p = os.path.join(base, d)
            if d != keep and os.path.isdir(p) and os.path.commonpath([p, self.root]) == self.root:
                shutil.rmtree(p, ignore_errors=True)
                log(f"cache: dropped stale {layer_id}/{d}")

    def tile_png(self, layer_id, z, x, y, opts=None):
        """PNG bytes for a tile, or None when the layer has nothing there.

        Raises KeyError for an unknown layer id.
        """
        layer = self.cat.get(layer_id)
        if layer is None:
            raise KeyError(layer_id)
        n = 1 << z
        if not (0 <= x < n and 0 <= y < n):
            return None
        if z < layer.min_zoom:
            # e.g. the lidar layers: one low-zoom tile would open hundreds of small files.
            return None
        bounds = webmerc.tile_bounds(z, x, y)
        lb = layer.bounds()
        if lb is None or not intersects(lb, webmerc.bounds_to_lonlat(bounds)):
            return None
        opts = opts or {}
        key = layer.cache_key(bounds)
        stem = f"{y}" + "".join(f"_{k}{v}" for k, v in sorted(opts.items()) if v is not None)
        name = f"{stem}~{key[1]}.png" if key[1] else f"{stem}.png"
        path = os.path.join(self._cache_dir(layer.id, key[0]), str(z), str(x), name)
        try:
            with open(path, "rb") as f:
                data = f.read()
            return data or None          # zero bytes marks a cached empty tile
        except OSError:
            pass
        with self._gate:
            rgba = layer.render(bounds, TILE, TILE, opts)
        data = b"" if rgba is None or not rgba[..., 3].any() else encode_png(rgba)
        # Only cache if the inputs did not change while rendering: otherwise these pixels
        # might belong to neither signature (and the folder may have been pruned meanwhile).
        if layer.cache_key(bounds) == key:
            self._store(path, data, stem)
        return data or None

    @staticmethod
    def _store(path, data, stem):
        """Write a cache file atomically; a failure only costs a re-render later."""
        folder = os.path.dirname(path)
        try:
            os.makedirs(folder, exist_ok=True)
            tmp = f"{path}.{threading.get_ident()}.tmp"
            with open(tmp, "wb") as f:
                f.write(data)
        except OSError as e:
            log(f"cache: cannot write {path}: {e}")
            return
        for attempt in range(4):
            try:
                os.replace(tmp, path)
                break
            except PermissionError:
                # Windows: another thread or render_previews has the old file open.
                time.sleep(0.02 * (attempt + 1))
        else:
            try:
                os.remove(tmp)
            except OSError:
                pass
            return
        # The same tile rendered from older inputs (other tile signature) is now dead weight.
        name = os.path.basename(path)
        try:
            for other in os.listdir(folder):
                if other != name and other.startswith(stem + "~") and other.endswith(".png"):
                    try:
                        os.remove(os.path.join(folder, other))
                    except OSError:
                        pass
        except OSError:
            pass

    def tile_rgba(self, layer_id, z, x, y, opts=None):
        data = self.tile_png(layer_id, z, x, y, opts)
        return None if data is None else decode_png(data)

    def mosaic(self, layer_id, lon, lat, z, width, height, opts=None):
        """(height, width, 4) RGBA view centred on lon/lat at zoom z, stitched from tiles."""
        cx, cy = webmerc.world_pixel(lon, lat, z)
        x0, y0 = int(round(float(cx) - width / 2)), int(round(float(cy) - height / 2))
        out = np.zeros((height, width, 4), np.uint8)
        for ty in range(y0 // TILE, (y0 + height - 1) // TILE + 1):
            for tx in range(x0 // TILE, (x0 + width - 1) // TILE + 1):
                t = self.tile_rgba(layer_id, z, tx % (1 << z), ty, opts)
                if t is None:
                    continue
                # Paste the overlap of this tile with the output window.
                ox, oy = tx * TILE - x0, ty * TILE - y0
                sx0, sy0 = max(0, -ox), max(0, -oy)
                dx0, dy0 = max(0, ox), max(0, oy)
                w = min(TILE - sx0, width - dx0)
                h = min(TILE - sy0, height - dy0)
                if w > 0 and h > 0:
                    out[dy0:dy0 + h, dx0:dx0 + w] = t[sy0:sy0 + h, sx0:sx0 + w]
        return out, (x0, y0)

"""Intermediate vegetation rasters, one per source file, in the source's own pixel grid.

Each source is read once at full resolution in strips. Every pixel gets a vegetated-ness
0..1 (vegindex), then k x k blocks are averaged into two float32 arrays:

    V = mean(veg * valid)    (premultiplied by coverage)
    C = mean(valid)

so a later bilinear tap at any ground point is an area-weighted vegetated fraction. The
arrays are cached as .npz under the work folder, keyed by the source files' signature and
the index parameters, so tuning the mask level or the composite does not re-read 1 GB of TIFF.
"""
from __future__ import annotations

import hashlib
import json
import os
from dataclasses import dataclass

import numpy as np
import rasterio
from rasterio.windows import Window

from esbaker.sources import Source, file_signature

from . import vegindex

STRIP = 2048  # about this many source rows per read (rounded down to a multiple of k)


@dataclass
class IndexParams:
    kind: str            # "ndvi" (aerial with NIR), "grndi" (Landsat R, G) or "woody" (Landsat, vegindex.woody)
    lo: float
    hi: float
    gain: float = 1.0    # index' = gain * index + offset before the smoothstep (aerial calibration)
    offset: float = 0.0
    k: int = 4           # block size, source pixels per intermediate pixel along each axis
    red_band: int = 1
    green_band: int = 2
    nir_band: int = 4
    dark_lo: float = 0.0     # "woody": brightness ramp on (R + G) / 2 surface reflectance
    dark_hi: float = 0.0
    scale: float = 1.0       # "woody": source DN -> reflectance (the baker's Landsat `scale`)

    def key(self) -> str:
        return hashlib.sha1(json.dumps(self.__dict__, sort_keys=True).encode()).hexdigest()[:12]

    def veg(self, index: np.ndarray) -> np.ndarray:
        return vegindex.smoothstep(self.lo, self.hi, index * np.float32(self.gain) + np.float32(self.offset))


@dataclass
class VegRaster:
    src: Source
    k: int
    V: np.ndarray
    C: np.ndarray

    def sample(self, col, row):
        """Bilinear (V, C) at continuous source mip-0 pixel coordinates (centres at i + 0.5); 0 outside."""
        x = np.asarray(col, np.float64) / self.k - 0.5
        y = np.asarray(row, np.float64) / self.k - 0.5
        h, w = self.V.shape
        x0 = np.floor(x).astype(np.int64)
        y0 = np.floor(y).astype(np.int64)
        fx = (x - x0).astype(np.float32)
        fy = (y - y0).astype(np.float32)
        v = np.zeros(x.shape, np.float32)
        c = np.zeros(x.shape, np.float32)
        for dy, wy in ((0, 1 - fy), (1, fy)):
            for dx, wx in ((0, 1 - fx), (1, fx)):
                yy, xx = y0 + dy, x0 + dx
                ok = (yy >= 0) & (yy < h) & (xx >= 0) & (xx < w)
                wgt = wy * wx * ok
                yy = np.clip(yy, 0, h - 1)
                xx = np.clip(xx, 0, w - 1)
                v += self.V[yy, xx] * wgt
                c += self.C[yy, xx] * wgt
        return v, c


def _cache_path(work: str, src: Source, params: IndexParams) -> str:
    safe = "".join(ch if ch.isalnum() or ch in "._-" else "_" for ch in src.name)
    return os.path.join(work, f"{safe}-{file_signature(src.paths)}-{params.key()}.npz")


def build(src: Source, params: IndexParams, work: str, log=print) -> VegRaster:
    os.makedirs(work, exist_ok=True)
    cache = _cache_path(work, src, params)
    if os.path.isfile(cache):
        with np.load(cache) as z:
            return VegRaster(src, params.k, z["V"], z["C"])
    if params.kind == "ndvi":
        V, C = _build_aerial(src, params)
    elif params.kind in ("grndi", "woody"):
        V, C = _build_reflectance(src, params)
    else:
        raise ValueError(f"unknown index kind {params.kind!r}")
    np.savez(cache + ".tmp.npz", V=V, C=C)
    os.replace(cache + ".tmp.npz", cache)
    log(f"  {src.name}: {V.shape[1]}x{V.shape[0]} at k={params.k}, vegetated {float(V.sum() / max(C.sum(), 1)):.3f}")
    return VegRaster(src, params.k, V, C)


def _accumulate(rows_out: list, veg: np.ndarray, valid: np.ndarray, k: int):
    vv = vegindex.block_mean(veg * valid, k)
    cc = vegindex.block_mean(valid.astype(np.float32), k)
    rows_out.append((vv, cc))


def _build_aerial(src: Source, p: IndexParams):
    """NDVI aerial: veg from bands red/nir; valid from the GDAL dataset mask and non-black pixels."""
    strip = p.k * max(STRIP // p.k, 1)
    out = []
    with rasterio.open(src.paths[0]) as ds:
        for r0 in range(0, ds.height, strip):
            h = min(strip, ds.height - r0)
            win = Window(0, r0, ds.width, h)
            red = ds.read(p.red_band, window=win)
            nir = ds.read(p.nir_band, window=win)
            mask = ds.dataset_mask(window=win) > 0
            valid = (mask & ((red > 0) | (nir > 0))).astype(np.float32)
            veg = p.veg(vegindex.ndvi(red, nir))
            _accumulate(out, veg, valid, p.k)
    return np.concatenate([o[0] for o in out]), np.concatenate([o[1] for o in out])


def _build_reflectance(src: Source, p: IndexParams):
    """Landsat tile: veg from GRNDI on reflectance; nodata (water) is invalid. Honours the source's crop."""
    ro, co = getattr(src, "offset", (0, 0))
    paths = {name: path for name, path in zip(("red", "green", "blue"), src.paths)}
    strip = p.k * max(STRIP // p.k, 1)
    out = []
    with rasterio.open(paths["red"]) as dr, rasterio.open(paths["green"]) as dg:
        for r0 in range(0, src.height, strip):
            h = min(strip, src.height - r0)
            win = Window(co, ro + r0, src.width, h)
            red = dr.read(1, window=win)
            green = dg.read(1, window=win)
            valid = np.ones(red.shape, bool)
            for ds, b in ((dr, red), (dg, green)):
                if ds.nodata is not None:
                    valid &= b != ds.nodata
            if p.kind == "woody":
                sc = np.float32(p.scale)
                veg = vegindex.woody(red * sc, green * sc, p.lo, p.hi, p.dark_lo, p.dark_hi)
            else:
                veg = p.veg(vegindex.grndi(red, green))
            _accumulate(out, veg, valid.astype(np.float32), p.k)
    return np.concatenate([o[0] for o in out]), np.concatenate([o[1] for o in out])


def read_index_overview(src: Source, params: IndexParams, factor: int):
    """Raw index (before the smoothstep) at 1/factor resolution plus validity, for calibration and stats."""
    with rasterio.open(src.paths[0]) as ds:
        h, w = max(ds.height // factor, 1), max(ds.width // factor, 1)
        red = ds.read(params.red_band, out_shape=(h, w)).astype(np.float32)
        other_band = params.nir_band if params.kind == "ndvi" else params.green_band
        other = ds.read(other_band, out_shape=(h, w)).astype(np.float32)
        valid = (red > 0) | (other > 0)
        t = ds.transform * ds.transform.scale(ds.width / w, ds.height / h)
    idx = vegindex.ndvi(red, other) if params.kind == "ndvi" else vegindex.grndi(red, other)
    return idx, valid, t

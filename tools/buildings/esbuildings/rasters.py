"""Raster sampling for the USGS max surface height (MSH) and 1 m bare-earth DEM tiles.

The sources come as many GeoTIFF tiles (356 small MSH quarter tiles, five 10 km DEM
COGs) whose CRSs may differ only in how they are spelled (the MSH tiles carry a
compound "UTM 14N + NAVD88" WKT, the DEM plain EPSG:26914). Sampling them point by
point means re-opening COGs and re-parsing CRSs per footprint, which took minutes.

Instead, `RasterSet.mosaic` warps every tile that touches an area of interest onto one
regular grid, once, and `Grid` samples that in memory by nearest pixel. Rasters are
heights, so the warp is nearest-neighbour (no smoothing of roof edges or crane spikes).
"""

from __future__ import annotations

import logging
import math
from dataclasses import dataclass
from pathlib import Path

import numpy as np
import rasterio
import rasterio.windows
from affine import Affine
from pyproj import CRS, Transformer
from rasterio.transform import from_origin
from rasterio.warp import Resampling, reproject, transform_bounds

log = logging.getLogger(__name__)

# Some USGS products write -999999 or -9999 without always declaring it as nodata.
_INVALID_BELOW = -1000.0


@dataclass
class _Tile:
    path: Path
    crs: object
    bounds: tuple[float, float, float, float]
    nodata: float | None


def horizontal_crs(crs) -> CRS:
    """The 2D part of a (possibly compound) CRS, so warps never attempt a vertical shift."""
    c = CRS.from_user_input(crs)
    return c.sub_crs_list[0] if c.is_compound else c


class Grid:
    """A float32 raster held in memory, NaN where there is no data. Samples by nearest pixel."""

    def __init__(self, data: np.ndarray, transform, crs, label: str = ""):
        self.data = data
        self.transform = transform
        self.crs = CRS.from_user_input(crs)
        self.label = label
        self._from_ll = Transformer.from_crs("EPSG:4326", self.crs, always_xy=True)

    def __bool__(self) -> bool:
        return True

    @property
    def coverage(self) -> float:
        return float(np.isfinite(self.data).mean()) if self.data.size else 0.0

    def sample_xy(self, x, y) -> np.ndarray:
        inv = ~self.transform
        x = np.asarray(x, dtype=np.float64)
        y = np.asarray(y, dtype=np.float64)
        cols = np.floor(inv.a * x + inv.b * y + inv.c).astype(np.int64)
        rows = np.floor(inv.d * x + inv.e * y + inv.f).astype(np.int64)
        h, w = self.data.shape
        ok = (cols >= 0) & (cols < w) & (rows >= 0) & (rows < h)
        out = np.full(x.shape, np.nan, dtype=np.float64)
        out[ok] = self.data[rows[ok], cols[ok]]
        return out

    def sample_lonlat(self, lon, lat) -> np.ndarray:
        x, y = self._from_ll.transform(np.asarray(lon, dtype=np.float64), np.asarray(lat, dtype=np.float64))
        return self.sample_xy(x, y)


class RasterSet:
    """The GeoTIFF tiles of one source. Use `mosaic` to get something to sample."""

    def __init__(self, paths: list[Path], label: str):
        self.label = label
        self.tiles: list[_Tile] = []
        for p in sorted(paths):
            if p.name.endswith(".part"):
                continue   # still downloading
            try:
                with rasterio.open(p) as ds:
                    self.tiles.append(_Tile(p, ds.crs, tuple(ds.bounds), ds.nodata))
            except rasterio.errors.RasterioIOError as e:
                log.warning("%s: cannot open %s (%s)", label, p, e)
        log.info("%s: %d tile(s)", label, len(self.tiles))

    @classmethod
    def from_glob(cls, folder: Path, pattern: str, label: str) -> "RasterSet":
        return cls(list(folder.glob(pattern)) if folder.exists() else [], label)

    def __bool__(self) -> bool:
        return bool(self.tiles)

    @property
    def first_crs(self) -> CRS | None:
        return horizontal_crs(self.tiles[0].crs) if self.tiles else None

    def mosaic(self, crs, bounds: tuple[float, float, float, float], res: float = 1.0) -> Grid | None:
        """Warp every tile overlapping `bounds` (in `crs`) onto one grid of `res` metres.

        Where tiles overlap, the first one (sorted by path) wins. Returns None when no
        tile touches the area.
        """
        dst_crs = horizontal_crs(crs)
        x0 = math.floor(bounds[0] / res) * res
        y1 = math.ceil(bounds[3] / res) * res
        w = int(math.ceil((bounds[2] - x0) / res))
        h = int(math.ceil((y1 - bounds[1]) / res))
        x1, y0 = x0 + w * res, y1 - h * res
        transform = from_origin(x0, y1, res, res)
        out = np.full((h, w), np.nan, dtype=np.float32)
        used = 0
        crs_cache: dict[str, CRS] = {}
        for t in self.tiles:
            wkt = t.crs.to_wkt()
            src_crs = crs_cache.get(wkt) or crs_cache.setdefault(wkt, horizontal_crs(t.crs))
            same = src_crs == dst_crs
            tb = t.bounds if same else transform_bounds(src_crs, dst_crs, *t.bounds)
            if tb[0] >= x1 or tb[2] <= x0 or tb[1] >= y1 or tb[3] <= y0:
                continue
            with rasterio.open(t.path) as ds:
                # Read only the source window that can land on the grid.
                sb = (x0, y0, x1, y1) if same else transform_bounds(dst_crs, src_crs, x0, y0, x1, y1)
                win = ds.window(*sb).round_offsets().round_lengths()
                try:
                    win = win.intersection(rasterio.windows.Window(0, 0, ds.width, ds.height))
                except rasterio.errors.WindowError:
                    continue
                src = ds.read(1, window=win).astype(np.float32)
                src_tf = ds.window_transform(win)
            if t.nodata is not None:
                src[src == t.nodata] = np.nan
            src[src < _INVALID_BELOW] = np.nan
            # Warp into just the part of the grid this tile covers (184 small MSH tiles
            # each warped onto the whole 50 Mpx grid took minutes).
            c0 = max(0, int(math.floor((tb[0] - x0) / res)) - 1)
            c1 = min(w, int(math.ceil((tb[2] - x0) / res)) + 1)
            r0 = max(0, int(math.floor((y1 - tb[3]) / res)) - 1)
            r1 = min(h, int(math.ceil((y1 - tb[1]) / res)) + 1)
            if c1 <= c0 or r1 <= r0:
                continue
            piece = np.full((r1 - r0, c1 - c0), np.nan, dtype=np.float32)
            reproject(src, piece, src_transform=src_tf, src_crs=src_crs, src_nodata=np.nan,
                      dst_transform=transform @ Affine.translation(c0, r0), dst_crs=dst_crs,
                      dst_nodata=np.nan, resampling=Resampling.nearest)
            view = out[r0:r1, c0:c1]
            fill = np.isnan(view) & np.isfinite(piece)
            view[fill] = piece[fill]
            used += 1
        if used == 0:
            return None
        grid = Grid(out, transform, dst_crs, self.label)
        log.info("%s: mosaic %d x %d px from %d tile(s), %.0f%% covered", self.label, w, h, used,
                 100.0 * grid.coverage)
        return grid


def bounds_in_crs(lon_min: float, lat_min: float, lon_max: float, lat_max: float, crs,
                  margin_m: float = 50.0) -> tuple[float, float, float, float]:
    """A lon/lat box as projected bounds in `crs`, padded by `margin_m`."""
    b = transform_bounds("EPSG:4326", horizontal_crs(crs), lon_min, lat_min, lon_max, lat_max)
    return b[0] - margin_m, b[1] - margin_m, b[2] + margin_m, b[3] + margin_m

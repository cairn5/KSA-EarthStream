"""Windowed access to the local rasters: bare-earth DEM, max-surface-height (MSH) and the NOAA ortho.

Every reader opens its tiles lazily and only reads the window it needs, so worker processes stay
small. Rasters that are missing (or still downloading as *.part) are simply skipped; callers get
None back and fall back to lidar-only answers.

CRS handling: the DEM tiles are EPSG:26914 (NAD83 / UTM 14N), the ortho is EPSG:6343, the MSH
tiles carry no CRS tag but are laid out on the same UTM 14N metre grid (their bounds match the
DEM's), so they are treated as EPSG:26914. Points are transformed from the working CRS with pyproj.
"""

from __future__ import annotations

import glob
import math
import os
from pathlib import Path

import numpy as np

from .geo import utm_to_crs


class _Mosaic:
    """A set of single-CRS raster tiles sampled as one surface."""

    def __init__(self, files, assume_crs: str | None = None):
        import rasterio
        self.items = []
        for f in files:
            if f.endswith(".part"):
                continue
            try:
                ds = rasterio.open(f)
            except Exception:
                continue
            crs = ds.crs.to_string() if ds.crs else assume_crs
            if crs is None:
                ds.close()
                continue
            self.items.append({"ds": ds, "crs": crs, "b": ds.bounds, "nodata": ds.nodata})
        self.crs = self.items[0]["crs"] if self.items else None

    def __bool__(self):
        return bool(self.items)

    def sample(self, e, n, method="bilinear") -> np.ndarray:
        """Sample at working-CRS points; NaN where no tile covers a point or it is nodata."""
        e = np.atleast_1d(np.asarray(e, float))
        n = np.atleast_1d(np.asarray(n, float))
        out = np.full(len(e), np.nan)
        if not self.items or len(e) == 0:
            return out
        x, y = utm_to_crs(e, n, self.crs)
        for it in self.items:
            b = it["b"]
            sel = np.flatnonzero((x >= b.left) & (x < b.right) & (y > b.bottom) & (y <= b.top) & np.isnan(out))
            if len(sel) == 0:
                continue
            ds = it["ds"]
            tr = ds.transform
            col = (x[sel] - tr.c) / tr.a - 0.5
            row = (y[sel] - tr.f) / tr.e - 0.5
            c0, c1 = int(math.floor(col.min())) - 1, int(math.floor(col.max())) + 3
            r0, r1 = int(math.floor(row.min())) - 1, int(math.floor(row.max())) + 3
            c0, r0 = max(c0, 0), max(r0, 0)
            c1, r1 = min(c1, ds.width), min(r1, ds.height)
            if c1 <= c0 or r1 <= r0:
                continue
            from rasterio.windows import Window
            a = ds.read(1, window=Window(c0, r0, c1 - c0, r1 - r0)).astype(np.float64)
            if it["nodata"] is not None:
                a[a == it["nodata"]] = np.nan
            a[a < -1000] = np.nan
            cc = col - c0
            rr = row - r0
            if method == "nearest":
                ci = np.clip(np.round(cc).astype(int), 0, a.shape[1] - 1)
                ri = np.clip(np.round(rr).astype(int), 0, a.shape[0] - 1)
                out[sel] = a[ri, ci]
                continue
            ci = np.clip(np.floor(cc).astype(int), 0, a.shape[1] - 2)
            ri = np.clip(np.floor(rr).astype(int), 0, a.shape[0] - 2)
            fx = np.clip(cc - ci, 0, 1)
            fy = np.clip(rr - ri, 0, 1)
            v = (a[ri, ci] * (1 - fx) * (1 - fy) + a[ri, ci + 1] * fx * (1 - fy)
                 + a[ri + 1, ci] * (1 - fx) * fy + a[ri + 1, ci + 1] * fx * fy)
            # bilinear across a nodata edge gives NaN: retry those with nearest
            bad = np.isnan(v)
            if bad.any():
                ni = np.clip(np.round(rr[bad]).astype(int), 0, a.shape[0] - 1)
                nj = np.clip(np.round(cc[bad]).astype(int), 0, a.shape[1] - 1)
                v[bad] = a[ni, nj]
            out[sel] = v
        return out

    def window_grid(self, e0, n0, e1, n1, res):
        """Sample on a regular working-CRS grid (rows north->south). Returns (array, transform-like tuple)."""
        w = max(1, int(math.ceil((e1 - e0) / res)))
        h = max(1, int(math.ceil((n1 - n0) / res)))
        ee = e0 + (np.arange(w) + 0.5) * res
        nn = n1 - (np.arange(h) + 0.5) * res
        E, N = np.meshgrid(ee, nn)
        v = self.sample(E.ravel(), N.ravel(), method="nearest").reshape(h, w)
        return v, (e0, n1, res)


class Rasters:
    def __init__(self, dem_dir: Path | None, msh_dir: Path | None, ortho_dir: Path | None):
        g = lambda d, pat: sorted(glob.glob(os.path.join(str(d), pat))) if d and Path(d).exists() else []
        self.dem = _Mosaic(g(dem_dir, "*.tif"))
        self.msh = _Mosaic(g(msh_dir, "*.tif"), assume_crs="EPSG:26914")
        self.ortho_files = g(ortho_dir, "*.tif")
        self._ortho = None
        self.msh_mode: str | None = None
        import atexit
        atexit.register(self.close)          # close GDAL handles before interpreter teardown

    def close(self):
        for m in (self.dem, self.msh):
            for it in m.items:
                try:
                    it["ds"].close()
                except Exception:
                    pass
            m.items = []
        for ds in self._ortho or []:
            try:
                ds.close()
            except Exception:
                pass
        self._ortho = []

    # ------------------------------------------------------------ ortho
    def ortho_rgb(self, e0, n0, e1, n1, res=0.25, urls=None):
        """RGB uint8 window (rows north->south) covering [e0,e1]x[n0,n1] in EPSG:6343, at `res` metres.
        Local files first; if none and `urls` is given, read the window remotely via /vsicurl/."""
        import rasterio
        from rasterio.windows import from_bounds
        from rasterio.enums import Resampling
        srcs = self.ortho_files or [f"/vsicurl/{u}" for u in (urls or [])]
        w = max(1, int(round((e1 - e0) / res)))
        h = max(1, int(round((n1 - n0) / res)))
        out = np.zeros((h, w, 3), np.uint8)
        have = np.zeros((h, w), bool)
        if self._ortho is None:
            self._ortho = []
            for s in srcs:
                try:
                    self._ortho.append(rasterio.open(s))
                except Exception:
                    pass
        for ds in self._ortho:
            b = ds.bounds
            ie0, in0, ie1, in1 = max(e0, b.left), max(n0, b.bottom), min(e1, b.right), min(n1, b.top)
            if ie1 <= ie0 or in1 <= in0:
                continue
            c0 = int(round((ie0 - e0) / res))
            c1 = int(round((ie1 - e0) / res))
            r0 = int(round((n1 - in1) / res))
            r1 = int(round((n1 - in0) / res))
            if c1 <= c0 or r1 <= r0:
                continue
            win = from_bounds(ie0, in0, ie1, in1, ds.transform)
            a = ds.read([1, 2, 3], window=win, out_shape=(3, r1 - r0, c1 - c0), resampling=Resampling.bilinear)
            out[r0:r1, c0:c1] = np.moveaxis(a, 0, -1)
            have[r0:r1, c0:c1] = True
        return out, have

    # ------------------------------------------------------------ msh
    def detect_msh_mode(self, e, n, ground_z) -> dict:
        """Is the MSH raster elevation (NAVD88) or height above ground? Compare at known ground points."""
        if not self.msh:
            self.msh_mode = None
            return {"mode": "unavailable"}
        v = self.msh.sample(e, n, "nearest")
        ok = ~np.isnan(v) & ~np.isnan(ground_z)
        if ok.sum() < 20:
            self.msh_mode = None
            return {"mode": "unknown", "samples": int(ok.sum())}
        d_elev = float(np.median(np.abs(v[ok] - ground_z[ok])))
        d_hgt = float(np.median(np.abs(v[ok])))
        self.msh_mode = "elevation" if d_elev < d_hgt else "height"
        return {"mode": self.msh_mode, "samples": int(ok.sum()), "median_abs_vs_ground": round(d_elev, 3),
                "median_abs_vs_zero": round(d_hgt, 3)}

    def msh_elevation(self, e, n, ground_z):
        v = self.msh.sample(e, n, "nearest")
        if self.msh_mode == "height":
            return v + ground_z
        return v

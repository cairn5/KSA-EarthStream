"""Per-building lidar points: crop, ground height, cleaning.

Roof candidates are the points inside the footprint grown by FOOTPRINT_BUFFER_M that are
class 6 (building) or class 1 (unclassified: tanks, structures newer than the classifier's
model, steel). Vegetation (3-5), water, wires and noise are never used. Ground comes from
class-2 points in a ring around the footprint; the DEM is the fallback, and is also used to
check that the lidar's heights are on the DEM's datum (NAVD88).

Cleaning:
1. drop points less than MIN_ABOVE_GROUND_M above ground (curbs, cars, the ground itself),
2. statistical outlier removal in 3D (mean distance to k neighbours > mean + 3 sigma), which
   takes out birds, isolated returns and thin crane cables,
3. drop sparse points far above the dense top surface (crane jibs, poles over the roof):
   a point more than SPIKE_M above the 95th percentile of its 3 m XY neighbourhood is dropped
   unless that neighbourhood is mostly that high too.
"""

from __future__ import annotations

from dataclasses import dataclass

import numpy as np
import shapely
from scipy.spatial import cKDTree

ROOF_CLASSES = (1, 6)
MIN_ABOVE_GROUND_M = 0.8
SPIKE_M = 4.0
GAP_M = 6.0


@dataclass
class Gathered:
    xyz: np.ndarray          # roof candidate points after cleaning (E, N, z NAVD88)
    cls: np.ndarray
    ground: float | None     # robust ground height at the footprint (NAVD88)
    ground_min: float | None # low ground (for the foundation depth)
    ground_src: str
    n_raw: int               # candidates before cleaning
    n_class6: int
    n_class1: int
    removed: dict
    ground_xyz: np.ndarray   # class-2 points used for the ground
    ground_dem: float | None # DEM ground around the footprint (datum check)
    density: float           # roof candidate points per m2 of footprint


def _poly_contains(poly, e, n):
    return shapely.contains_xy(poly, e, n)


def gather(store, poly, rasters=None, buffer_m=0.5, ring=(2.0, 12.0)) -> Gathered:
    e0, n0, e1, n1 = poly.bounds
    pad = ring[1] + 1.0
    d = store.box(e0 - pad, n0 - pad, e1 + pad, n1 + pad)
    e, n, z, cls = d["e"], d["n"], d["z"].astype(np.float64), d["cls"]
    removed = {}

    # ---- ground
    ring_poly = poly.buffer(ring[1]).difference(poly.buffer(ring[0]))
    gsel = (cls == 2)
    if gsel.any():
        gsel[gsel] = _poly_contains(ring_poly, e[gsel], n[gsel])
    gxyz = np.c_[e[gsel], n[gsel], z[gsel]]
    ground = ground_min = None
    src = "none"
    if len(gxyz) >= 15:
        ground = float(np.median(gxyz[:, 2]))
        ground_min = float(np.percentile(gxyz[:, 2], 5))
        src = "lidar_class2"
    ground_dem = None
    if rasters is not None and rasters.dem:
        b = poly.buffer(ring[0] + 1.0).boundary
        pts = shapely.line_interpolate_point(b, np.linspace(0, b.length, max(16, int(b.length / 2))))
        xy = shapely.get_coordinates(pts)
        dem = rasters.dem.sample(xy[:, 0], xy[:, 1])
        dem = dem[~np.isnan(dem)]
        if len(dem) >= 4:
            ground_dem = float(np.median(dem))
            if ground is None:
                ground = ground_dem
                ground_min = float(np.percentile(dem, 5))
                src = "dem"
    if ground is None:
        # nothing classified as ground nearby: take a low percentile of everything around
        if len(z):
            ground = float(np.percentile(z, 2))
            ground_min = ground
            src = "low_percentile"

    # ---- roof candidates
    inside = np.zeros(len(e), bool)
    cand = np.isin(cls, ROOF_CLASSES)
    if cand.any():
        inside[cand] = _poly_contains(poly.buffer(buffer_m), e[cand], n[cand])
    xyz = np.c_[e[inside], n[inside], z[inside]]
    c = cls[inside]
    n_raw = len(xyz)
    if ground is not None and len(xyz):
        keep = xyz[:, 2] > ground + MIN_ABOVE_GROUND_M
        removed["near_ground"] = int((~keep).sum())
        xyz, c = xyz[keep], c[keep]
    # statistical outlier removal
    if len(xyz) > 20:
        k = min(8, len(xyz) - 1)
        tree = cKDTree(xyz)
        dist, _ = tree.query(xyz, k + 1)
        md = dist[:, 1:].mean(axis=1)
        thr = md.mean() + 3.0 * md.std()
        keep = md <= thr
        removed["statistical"] = int((~keep).sum())
        xyz, c = xyz[keep], c[keep]
    # spikes above the top surface: 2 m cells, reference = max over the 3x3 cell block of each cell's p90
    if len(xyz) > 50:
        from scipy.ndimage import maximum_filter
        cs = 2.0
        ij = np.floor((xyz[:, :2] - xyz[:, :2].min(axis=0)) / cs).astype(np.int64)
        shp = ij.max(axis=0) + 1
        flat = ij[:, 0] * shp[1] + ij[:, 1]
        order = np.lexsort((xyz[:, 2], flat))
        fs = flat[order]
        starts = np.r_[0, np.flatnonzero(np.diff(fs)) + 1]
        ends = np.r_[starts[1:], len(fs)]
        p90 = np.full(shp[0] * shp[1], -np.inf)
        cnt = np.zeros(shp[0] * shp[1], int)
        pick = starts + np.floor(0.9 * (ends - starts - 1)).astype(int)
        p90[fs[starts]] = xyz[order[pick], 2]
        cnt[fs[starts]] = ends - starts
        p90[cnt < 4] = -np.inf          # too sparse to be a surface
        ref = maximum_filter(p90.reshape(shp), size=3, mode="constant", cval=-np.inf).ravel()
        high = xyz[:, 2] > ref[flat] + SPIKE_M
        removed["spikes"] = int(high.sum())
        xyz, c = xyz[~high], c[~high]
    # clutter high above the roof (cranes, booms over the building): an empty vertical gap of more than
    # GAP_M with less than 10 % of the points above it -> drop everything above the gap
    if len(xyz) > 50:
        zs = np.sort(xyz[:, 2])
        gaps = np.diff(zs)
        big = np.flatnonzero(gaps > GAP_M)
        dropped = 0
        for gi in big[::-1]:
            frac_above = (len(zs) - gi - 1) / len(zs)
            if frac_above < 0.10:
                cut = zs[gi] + 0.5 * gaps[gi]
                keep = xyz[:, 2] < cut
                dropped += int((~keep).sum())
                xyz, c = xyz[keep], c[keep]
                zs = np.sort(xyz[:, 2])
                break
        removed["above_gap"] = dropped
    area = max(poly.area, 1.0)
    return Gathered(xyz, c, ground, ground_min, src, n_raw, int((c == 6).sum()), int((c == 1).sum()), removed, gxyz, ground_dem,
                    len(xyz) / area)

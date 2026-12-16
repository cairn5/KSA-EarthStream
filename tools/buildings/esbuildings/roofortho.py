"""Roof colour from the aerial orthophotos: sampling, relief displacement ("lean") and roof crops.

The NOAA 2022 ortho is not a true ortho: it was rectified to the bare ground, so every roof is drawn shifted
away from the photo's nadir by height x (distance from nadir) / flying height. At Starbase that is about a quarter
of the height (the Mega Bay roof sits ~25 m off its footprint). A roof point at height h above its ground therefore
appears in the photo at  (east, north) + k * h,  with k a 2D vector that varies slowly across the site.

Here:
  * `Mosaic` samples one or more georeferenced RGB(N) rasters at lat/lon points (bilinear, any CRS, via pyproj);
  * `estimate_lean` finds k for one tall building by sliding its footprint outline over the photo's edges;
  * `LeanField` spreads the reliable estimates to every building (distance-weighted);
  * `RoofCrop` is an oriented rectangle around a building's displaced roof, resampled from the photo.

All geometry is in each building's own frame (east, north metres about its anchor, as the merged meshes).
"""

from __future__ import annotations

import logging
import math
from dataclasses import dataclass, field
from functools import lru_cache
from pathlib import Path

import numpy as np
from pyproj import Transformer

from .geo import TangentFrame

log = logging.getLogger("roofortho")


@lru_cache(maxsize=None)
def _to_crs(crs_wkt: str) -> Transformer:
    return Transformer.from_crs("EPSG:4326", crs_wkt, always_xy=True)


@dataclass
class Raster:
    path: Path
    name: str
    crs: str
    transform: object
    width: int
    height: int
    res: float
    bounds: tuple


class Mosaic:
    """Several rasters of one source (e.g. the two NOAA 3 km tiles) sampled as one image.

    Pixels that are 0 in R, G and B, or masked by the file, count as no data. Where two rasters overlap, the first
    that has data wins.
    """

    def __init__(self, name: str, paths: list[Path]):
        import rasterio
        self.name = name
        self.rasters: list[Raster] = []
        for p in paths:
            with rasterio.open(p) as d:
                self.rasters.append(Raster(Path(p), name, d.crs.to_wkt(), d.transform, d.width, d.height,
                                           float(abs(d.res[0])) * (111320 if d.crs.is_geographic else 1), tuple(d.bounds)))
        self._open = {}

    @property
    def native_m(self) -> float:
        return min(r.res for r in self.rasters) if self.rasters else 1.0

    def _ds(self, r: Raster):
        import rasterio
        if r.path not in self._open:
            self._open[r.path] = rasterio.open(r.path)
        return self._open[r.path]

    def close(self):
        for d in self._open.values():
            d.close()
        self._open = {}

    def covers(self, lat, lon) -> np.ndarray:
        lat = np.atleast_1d(np.asarray(lat, float))
        lon = np.atleast_1d(np.asarray(lon, float))
        ok = np.zeros(lat.shape, bool)
        for r in self.rasters:
            x, y = _to_crs(r.crs).transform(lon, lat)
            b = r.bounds
            ok |= (x > b[0]) & (x < b[2]) & (y > b[1]) & (y < b[3])
        return ok

    def sample(self, lat: np.ndarray, lon: np.ndarray, footprint_px: float = 1.0) -> tuple[np.ndarray, np.ndarray]:
        """RGB (N, 3) sRGB 0..1 and a validity mask (N,) at the points. `footprint_px` > 1.3 averages a 2x2 spread."""
        import rasterio.windows as rw
        shape = np.shape(lat)
        lat = np.asarray(lat, float).ravel()
        lon = np.asarray(lon, float).ravel()
        rgb = np.zeros((len(lat), 3))
        valid = np.zeros(len(lat), bool)
        for r in self.rasters:
            todo = ~valid
            if not todo.any():
                break
            x, y = _to_crs(r.crs).transform(lon[todo], lat[todo])
            inv = ~r.transform
            col, row = inv * (np.asarray(x), np.asarray(y))
            col = np.asarray(col) - 0.5
            row = np.asarray(row) - 0.5
            inside = (col >= 0) & (row >= 0) & (col < r.width - 1) & (row < r.height - 1)
            if not inside.any():
                continue
            c0, c1 = int(math.floor(col[inside].min())) - 2, int(math.ceil(col[inside].max())) + 3
            r0, r1 = int(math.floor(row[inside].min())) - 2, int(math.ceil(row[inside].max())) + 3
            c0, r0 = max(c0, 0), max(r0, 0)
            c1, r1 = min(c1, r.width), min(r1, r.height)
            win = rw.Window(c0, r0, c1 - c0, r1 - r0)
            d = self._ds(r)
            img = d.read([1, 2, 3], window=win).astype(np.float32) / 255.0
            mask = d.read_masks(1, window=win) > 0
            mask &= img.max(axis=0) > 0
            cc = col[inside] - c0
            rr = row[inside] - r0
            spread = [(0.0, 0.0)] if footprint_px <= 1.3 else [(-0.25, -0.25), (0.25, -0.25), (-0.25, 0.25), (0.25, 0.25)]
            acc = np.zeros((inside.sum(), 3))
            ok = np.ones(inside.sum(), bool)
            for dx, dy in spread:
                s, m = _bilinear(img, mask, cc + dx * footprint_px, rr + dy * footprint_px)
                acc += s
                ok &= m
            idx = np.flatnonzero(todo)[inside]
            rgb[idx] = acc / len(spread)
            valid[idx] = ok
        return rgb.reshape(shape + (3,)), valid.reshape(shape)


def _bilinear(img: np.ndarray, mask: np.ndarray, x: np.ndarray, y: np.ndarray):
    h, w = mask.shape
    x = np.clip(x, 0, w - 1.001)
    y = np.clip(y, 0, h - 1.001)
    x0 = np.floor(x).astype(int)
    y0 = np.floor(y).astype(int)
    fx = x - x0
    fy = y - y0
    out = np.zeros((len(x), 3))
    for dy, dx, wt in ((0, 0, (1 - fx) * (1 - fy)), (0, 1, fx * (1 - fy)), (1, 0, (1 - fx) * fy), (1, 1, fx * fy)):
        out += img[:, y0 + dy, x0 + dx].T * wt[:, None]
    m = mask[y0, x0] & mask[y0, x0 + 1] & mask[y0 + 1, x0] & mask[y0 + 1, x0 + 1]
    return out, m


def luminance(rgb: np.ndarray) -> np.ndarray:
    return rgb[..., 0] * 0.2126 + rgb[..., 1] * 0.7152 + rgb[..., 2] * 0.0722


# ---------------------------------------------------------------- relief displacement

@dataclass
class LeanEstimate:
    k: tuple[float, float]      # displacement per metre of height (east, north)
    shift_m: tuple[float, float]
    height_m: float
    score: float                # edge score at the best shift
    contrast: float             # best score / median score over the search window
    zero_score: float           # edge score with no shift
    accepted: bool


def outline_samples(outline: np.ndarray, step: float) -> tuple[np.ndarray, np.ndarray]:
    """Points every `step` metres along a closed polygon (N, 2) and their outward unit normals."""
    pts, nrm = [], []
    ring = np.asarray(outline, float)
    area2 = np.sum(ring[:, 0] * np.roll(ring[:, 1], -1) - np.roll(ring[:, 0], -1) * ring[:, 1])
    ccw = area2 > 0
    for a, b in zip(ring, np.roll(ring, -1, axis=0)):
        d = b - a
        length = float(np.hypot(*d))
        if length < 1e-6:
            continue
        t = (np.arange(max(1, int(length / step))) + 0.5) / max(1, int(length / step))
        p = a + t[:, None] * d
        n = np.array([d[1], -d[0]]) / length          # right of the edge: outward for a CCW ring
        if not ccw:
            n = -n
        pts.append(p)
        nrm.append(np.repeat(n[None, :], len(p), axis=0))
    if not pts:
        return np.zeros((0, 2)), np.zeros((0, 2))
    return np.concatenate(pts), np.concatenate(nrm)


def estimate_lean(mosaic: Mosaic, frame: TangentFrame, outline: np.ndarray, height_m: float,
                  max_k: float = 0.45, cell_m: float = 0.5, min_contrast: float = 1.35) -> LeanEstimate | None:
    """Slide the footprint outline over the photo and keep the shift whose outline lies on the strongest edges.

    The roof outline of a building with vertical walls is its footprint, displaced by k * height. Edge strength is
    the image gradient across the outline (|grad L . n|), averaged along it. Shifts up to max_k * height (plus 2 m
    for the georeferencing) are searched on a `cell_m` grid. The estimate is accepted when the best score stands
    clearly above the typical one (`min_contrast`) and above the unshifted score.
    """
    if height_m < 1.0 or len(outline) < 3:
        return None
    reach = max_k * height_m + 2.0
    pts, nrm = outline_samples(outline, cell_m)
    if len(pts) < 8:
        return None
    lo = outline.min(axis=0) - reach - 2 * cell_m
    hi = outline.max(axis=0) + reach + 2 * cell_m
    xs = np.arange(lo[0], hi[0], cell_m)
    ys = np.arange(lo[1], hi[1], cell_m)
    if len(xs) * len(ys) > 3_000_000:
        return None
    gx, gy = np.meshgrid(xs, ys)
    lat, lon = frame.unproject_en(gx, gy)
    rgb, valid = mosaic.sample(lat, lon, footprint_px=cell_m / mosaic.native_m)
    if valid.mean() < 0.9:
        return None
    lum = luminance(rgb)
    # Sobel on the grid (rows = north ascending, cols = east ascending).
    pad = np.pad(lum, 1, mode="edge")
    dx = ((pad[1:-1, 2:] - pad[1:-1, :-2]) * 2 + (pad[:-2, 2:] - pad[:-2, :-2]) + (pad[2:, 2:] - pad[2:, :-2])) / (8 * cell_m)
    dy = ((pad[2:, 1:-1] - pad[:-2, 1:-1]) * 2 + (pad[2:, :-2] - pad[:-2, :-2]) + (pad[2:, 2:] - pad[:-2, 2:])) / (8 * cell_m)
    R = int(math.ceil(reach / cell_m))
    pi = np.round((pts[:, 0] - xs[0]) / cell_m).astype(int)
    pj = np.round((pts[:, 1] - ys[0]) / cell_m).astype(int)
    score = np.zeros((2 * R + 1, 2 * R + 1))
    for i, j, n in zip(pi, pj, nrm):
        wx = dx[j - R:j + R + 1, i - R:i + R + 1]
        wy = dy[j - R:j + R + 1, i - R:i + R + 1]
        if wx.shape != score.shape:
            continue
        score += np.abs(wx * n[0] + wy * n[1])
    score /= len(pts)
    # Shifts beyond the allowed radius (a disc, not the square window) do not count.
    oy, ox = np.mgrid[-R:R + 1, -R:R + 1] * cell_m
    allowed = np.hypot(ox, oy) <= reach
    score = np.where(allowed, score, 0.0)
    j, i = np.unravel_index(np.argmax(score), score.shape)
    best = float(score[j, i])
    med = float(np.median(score[allowed]))
    zero = float(score[R, R])
    sx, sy = float(ox[j, i]), float(oy[j, i])
    contrast = best / max(med, 1e-9)
    ok = contrast >= min_contrast and best >= 1.1 * zero
    return LeanEstimate((sx / height_m, sy / height_m), (sx, sy), height_m, best, contrast, zero, ok)


@dataclass
class LeanSample:
    east: float           # site frame metres
    north: float
    k: tuple[float, float]
    weight: float


@dataclass
class LeanField:
    """k at any site position: the distance-weighted mean of nearby reliable estimates, else the global median."""

    samples: list[LeanSample] = field(default_factory=list)
    scale_m: float = 400.0

    @property
    def global_k(self) -> tuple[float, float]:
        if not self.samples:
            return (0.0, 0.0)
        ks = np.array([s.k for s in self.samples])
        return float(np.median(ks[:, 0])), float(np.median(ks[:, 1]))

    def at(self, east: float, north: float) -> tuple[float, float]:
        if not self.samples:
            return (0.0, 0.0)
        p = np.array([[s.east, s.north] for s in self.samples])
        k = np.array([s.k for s in self.samples])
        w = np.array([s.weight for s in self.samples]) / (1.0 + (np.hypot(p[:, 0] - east, p[:, 1] - north) / self.scale_m) ** 2)
        g = np.asarray(self.global_k)
        w0 = 0.05 * w.sum() + 1e-9          # a little of the global median keeps lone outliers in check
        out = (np.sum(k * w[:, None], axis=0) + g * w0) / (w.sum() + w0)
        return float(out[0]), float(out[1])

    def robust(self) -> "LeanField":
        """Drop samples far from the median k (more than 2.5 MAD and 0.05 m/m)."""
        if len(self.samples) < 4:
            return self
        ks = np.array([s.k for s in self.samples])
        med = np.median(ks, axis=0)
        d = np.hypot(*(ks - med).T)
        mad = np.median(d) * 1.4826 + 1e-6
        keep = (d <= max(2.5 * mad, 0.05))
        return LeanField([s for s, k in zip(self.samples, keep) if k], self.scale_m)


# ---------------------------------------------------------------- roof crops

@dataclass
class RoofCrop:
    """An oriented rectangle in a building's frame, resampled from a photo mosaic.

    Point p (east, north) maps to crop pixel (a, b) = ((p - origin) . ax / mpp, (p - origin) . ay / mpp), with
    `origin` the rectangle's corner, ax its long side, ay = ax rotated +90 degrees. Rows of the image run along -ay
    so the picture is not mirrored; the UV mapping uses the same transform, so either way would be consistent.
    """

    origin: np.ndarray        # (2,) corner, building frame metres
    ax: np.ndarray            # (2,) unit, along the long side
    size_m: tuple[float, float]
    mpp: float = 0.25
    source: str = ""
    image: np.ndarray | None = None       # (rows, cols, 3) sRGB 0..1
    valid: np.ndarray | None = None

    @property
    def ay(self) -> np.ndarray:
        return np.array([-self.ax[1], self.ax[0]])

    @property
    def px(self) -> tuple[int, int]:
        """(cols, rows) of the content, before gutters."""
        return max(1, int(math.ceil(self.size_m[0] / self.mpp))), max(1, int(math.ceil(self.size_m[1] / self.mpp)))

    def to_px(self, en: np.ndarray) -> np.ndarray:
        """(N, 2) east/north -> (N, 2) fractional (col, row) in the crop content."""
        d = np.asarray(en, float) - self.origin
        a = d @ self.ax / self.mpp
        b = d @ self.ay / self.mpp
        rows = self.px[1]
        return np.stack([a, rows - b], axis=-1)

    def pixel_centres_en(self) -> tuple[np.ndarray, np.ndarray]:
        cols, rows = self.px
        a = (np.arange(cols) + 0.5) * self.mpp
        b = (rows - (np.arange(rows) + 0.5)) * self.mpp
        A, B = np.meshgrid(a, b)
        e = self.origin[0] + A * self.ax[0] + B * self.ay[0]
        n = self.origin[1] + A * self.ax[1] + B * self.ay[1]
        return e, n

    def render(self, mosaic: Mosaic, frame: TangentFrame):
        e, n = self.pixel_centres_en()
        lat, lon = frame.unproject_en(e, n)
        self.image, self.valid = mosaic.sample(lat, lon, footprint_px=self.mpp / mosaic.native_m)
        self.source = mosaic.name
        return self


def oriented_rect(points: np.ndarray, margin: float) -> tuple[np.ndarray, np.ndarray, tuple[float, float]]:
    """Minimum-area rectangle around points (N, 2), grown by `margin`: (corner, long-axis unit, (long, short))."""
    from shapely.geometry import MultiPoint
    pts = np.asarray(points, float)
    hull = MultiPoint([tuple(p) for p in pts]).convex_hull
    if hull.geom_type != "Polygon":
        hull = hull.buffer(0.5)
    rect = hull.minimum_rotated_rectangle
    c = np.asarray(rect.exterior.coords)[:4]
    e1, e2 = c[1] - c[0], c[2] - c[1]
    if np.hypot(*e1) >= np.hypot(*e2):
        ax = e1 / max(np.hypot(*e1), 1e-9)
    else:
        ax = e2 / max(np.hypot(*e2), 1e-9)
    # Prefer an axis pointing east-ish so similar buildings get similar crops.
    if ax[0] < 0 or (abs(ax[0]) < 1e-9 and ax[1] < 0):
        ax = -ax
    ay = np.array([-ax[1], ax[0]])
    a = pts @ ax
    b = pts @ ay
    a0, a1 = a.min() - margin, a.max() + margin
    b0, b1 = b.min() - margin, b.max() + margin
    origin = a0 * ax + b0 * ay
    return origin, ax, (float(a1 - a0), float(b1 - b0))


def polygon_mask(crop: RoofCrop, outline: np.ndarray, erode_m: float = 0.0) -> np.ndarray:
    """Crop pixels whose centre lies inside the outline (building frame), eroded by erode_m."""
    from shapely import contains_xy
    from shapely.geometry import Polygon
    poly = Polygon(outline)
    if not poly.is_valid:
        poly = poly.buffer(0)
    if erode_m > 0:
        er = poly.buffer(-erode_m)
        if not er.is_empty and er.area > 0.2 * poly.area:
            poly = er
    e, n = crop.pixel_centres_en()
    return contains_xy(poly, e, n)


def ground_ring_rgb(mosaic: Mosaic, frame: TangentFrame, base: np.ndarray, top: np.ndarray, inner_m: float = 2.0,
                    outer_m: float = 8.0, step_m: float = 0.5) -> np.ndarray | None:
    """Median photo colour of the ground around a building: a ring inner_m..outer_m outside its base outline,
    leaving out its displaced roof. None when the photo has too little there."""
    from shapely import contains_xy
    from shapely.geometry import Polygon
    b = Polygon(base).buffer(0)
    t = Polygon(top).buffer(0)
    ring = b.buffer(outer_m).difference(b.buffer(inner_m)).difference(t.buffer(1.0))
    if ring.is_empty or ring.area < 4:
        return None
    x0, y0, x1, y1 = ring.bounds
    gx, gy = np.meshgrid(np.arange(x0, x1, step_m), np.arange(y0, y1, step_m))
    inside = contains_xy(ring, gx, gy)
    if inside.sum() < 16:
        return None
    if inside.sum() > 40_000:
        pick = np.flatnonzero(inside.ravel())[:: int(inside.sum() // 40_000) + 1]
        ex, ey = gx.ravel()[pick], gy.ravel()[pick]
    else:
        ex, ey = gx[inside], gy[inside]
    lat, lon = frame.unproject_en(ex, ey)
    rgb, ok = mosaic.sample(lat, lon)
    if ok.sum() < 16:
        return None
    return np.median(rgb[ok], axis=0)


def looks_like_vegetation(rgb) -> bool:
    r, g, b = (float(c) for c in rgb)
    return g > r + 0.015 and g > b + 0.015 and (2 * g - r - b) > 0.05


def looks_like_no_roof(roof_rgb, ground_rgb, min_diff: float = 0.045) -> tuple[bool, str]:
    """Whether the photo inside a footprint shows ground rather than a roof (a building put up after the flight)."""
    if looks_like_vegetation(roof_rgb):
        return True, "vegetation inside the footprint"
    if ground_rgb is not None:
        d = float(np.linalg.norm(np.asarray(roof_rgb, float) - np.asarray(ground_rgb, float)))
        if d < min_diff:
            return True, f"same colour as the ground around it ({d:.3f})"
    return False, ""


@dataclass
class RoofProbe:
    rgb: np.ndarray | None        # median photo colour inside the displaced roof outline (eroded 1 m)
    valid_share: float
    ground: np.ndarray | None     # median colour of the ground ring
    no_roof: bool
    why: str


def probe_roof(mosaic: Mosaic, frame: TangentFrame, base: np.ndarray, top: np.ndarray, step_m: float = 0.5,
               min_valid: float = 0.6) -> RoofProbe:
    """What the photo shows where the building's roof should be, and whether that looks like a roof at all."""
    from shapely import contains_xy
    from shapely.geometry import Polygon
    t = Polygon(top).buffer(0)
    er = t.buffer(-1.0)
    poly = er if (not er.is_empty and er.area > 0.2 * t.area) else t
    if poly.is_empty:
        return RoofProbe(None, 0.0, None, True, "empty outline")
    x0, y0, x1, y1 = poly.bounds
    step = max(step_m, math.sqrt(max(poly.area, 1.0) / 20_000))
    gx, gy = np.meshgrid(np.arange(x0 + step / 2, x1, step), np.arange(y0 + step / 2, y1, step))
    inside = contains_xy(poly, gx, gy)
    if inside.sum() < 1:
        c = poly.representative_point()
        ex, ey = np.array([c.x]), np.array([c.y])
    else:
        ex, ey = gx[inside], gy[inside]
    lat, lon = frame.unproject_en(ex, ey)
    rgb, ok = mosaic.sample(lat, lon)
    share = float(ok.mean()) if len(ok) else 0.0
    if share < min_valid or ok.sum() < 1:
        return RoofProbe(None, share, None, True, f"photo covers {share:.0%} of the roof")
    roof = np.median(rgb[ok], axis=0)
    ground = ground_ring_rgb(mosaic, frame, base, top)
    no, why = looks_like_no_roof(roof, ground)
    return RoofProbe(roof, share, ground, no, why)

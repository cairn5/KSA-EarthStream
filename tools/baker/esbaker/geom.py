"""Small planar geometry helpers for lat/lon polygons at site scale (a few km).

Distances use a local equirectangular frame (metres) around a reference point, which is
accurate to well under 0.1% over the few hundred metres where feathering matters.
"""
from __future__ import annotations

import math

import numpy as np

M_PER_DEG_LAT = 111_320.0


def to_local(lat, lon, lat0, lon0):
    k = math.cos(math.radians(lat0))
    return (np.asarray(lon, np.float64) - lon0) * M_PER_DEG_LAT * k, (np.asarray(lat, np.float64) - lat0) * M_PER_DEG_LAT


def from_local(x, y, lat0, lon0):
    k = math.cos(math.radians(lat0))
    return np.asarray(y) / M_PER_DEG_LAT + lat0, np.asarray(x) / (M_PER_DEG_LAT * k) + lon0


def convex_hull(points):
    """Andrew's monotone chain. points: (N, 2) -> hull (M, 2), counter-clockwise, no repeat."""
    pts = sorted(set(map(tuple, np.asarray(points, np.float64))))
    if len(pts) < 3:
        return np.asarray(pts)

    def cross(o, a, b):
        return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])

    lower, upper = [], []
    for p in pts:
        while len(lower) >= 2 and cross(lower[-2], lower[-1], p) <= 0:
            lower.pop()
        lower.append(p)
    for p in reversed(pts):
        while len(upper) >= 2 and cross(upper[-2], upper[-1], p) <= 0:
            upper.pop()
        upper.append(p)
    return np.asarray(lower[:-1] + upper[:-1])


def buffered_hull(points_xy, margin: float, segments: int = 24):
    """Convex hull grown outward by `margin` (Minkowski sum with a polygonal disc)."""
    a = np.linspace(0, 2 * np.pi, segments, endpoint=False)
    disc = np.stack([np.cos(a), np.sin(a)], -1) * (margin / math.cos(math.pi / segments))
    pts = np.asarray(points_xy, np.float64)
    grown = (pts[:, None, :] + disc[None, :, :]).reshape(-1, 2)
    return convex_hull(grown)


def point_in_polygon(x, y, poly) -> np.ndarray:
    """Even-odd rule, vectorised over points. poly: (M, 2) ring (closing edge implied)."""
    x = np.asarray(x, np.float64)
    y = np.asarray(y, np.float64)
    inside = np.zeros(x.shape, bool)
    px, py = poly[:, 0], poly[:, 1]
    qx, qy = np.roll(px, -1), np.roll(py, -1)
    for x1, y1, x2, y2 in zip(px, py, qx, qy):
        crosses = (y1 > y) != (y2 > y)
        with np.errstate(divide="ignore", invalid="ignore"):
            xint = x1 + (y - y1) * (x2 - x1) / (y2 - y1)
        inside ^= crosses & (x < xint)
    return inside


def distance_to_boundary(x, y, poly) -> np.ndarray:
    """Unsigned distance from points to the polygon outline."""
    x = np.asarray(x, np.float64)
    y = np.asarray(y, np.float64)
    best = np.full(x.shape, np.inf)
    px, py = poly[:, 0], poly[:, 1]
    qx, qy = np.roll(px, -1), np.roll(py, -1)
    for x1, y1, x2, y2 in zip(px, py, qx, qy):
        dx, dy = x2 - x1, y2 - y1
        L2 = dx * dx + dy * dy
        t = np.clip(((x - x1) * dx + (y - y1) * dy) / L2, 0.0, 1.0) if L2 > 0 else 0.0
        best = np.minimum(best, np.hypot(x - (x1 + t * dx), y - (y1 + t * dy)))
    return best


def signed_distance(x, y, poly) -> np.ndarray:
    """Negative inside, positive outside."""
    d = distance_to_boundary(x, y, poly)
    return np.where(point_in_polygon(x, y, poly), -d, d)


def smoothstep(e0, e1, x):
    t = np.clip((np.asarray(x, np.float64) - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3 - 2 * t)

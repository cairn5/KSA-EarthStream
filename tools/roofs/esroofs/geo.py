"""Coordinate systems used by the roof reconstruction.

Working CRS: EPSG:6343 (NAD83(2011) / UTM zone 14N), metres. All fitting happens here.

Inputs arrive in EPSG:3857 (the USGS EPT lidar) and EPSG:4326 (OSM). Both go through
pyproj with the same pipeline family, so lidar and footprints stay mutually consistent
(pyproj applies the same NAD83(2011)<->WGS84 step to both).

Output frame (matches tools/buildings and docs/research/01 section 2.5): KSA treats Earth
as a sphere of radius 6371 km indexed by geodetic lat/lon. A tile's vertices are written
in the tangent frame at the tile anchor with +X up, +Y east, +Z north, and each vertex is
dropped by the sphere's curvature so the mesh follows the ground. The tile grid is laid
on the orthographic tangent plane of the site origin (the 'Starbase OLM A' landmark).
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from functools import lru_cache

import numpy as np
from pyproj import Transformer

WORK_EPSG = 6343
EARTH_RADIUS_M = 6_371_000.0


@lru_cache(maxsize=None)
def _tf(src: str, dst: str) -> Transformer:
    return Transformer.from_crs(src, dst, always_xy=True)


def merc_to_utm(x, y):
    return _tf("EPSG:3857", f"EPSG:{WORK_EPSG}").transform(np.asarray(x, float), np.asarray(y, float))


def utm_to_merc(e, n):
    return _tf(f"EPSG:{WORK_EPSG}", "EPSG:3857").transform(np.asarray(e, float), np.asarray(n, float))


def lonlat_to_utm(lon, lat):
    return _tf("EPSG:4326", f"EPSG:{WORK_EPSG}").transform(np.asarray(lon, float), np.asarray(lat, float))


def utm_to_lonlat(e, n):
    return _tf(f"EPSG:{WORK_EPSG}", "EPSG:4326").transform(np.asarray(e, float), np.asarray(n, float))


def utm_to_crs(e, n, epsg_or_wkt):
    if str(epsg_or_wkt) in (str(WORK_EPSG), f"EPSG:{WORK_EPSG}"):
        return np.asarray(e, float), np.asarray(n, float)
    return _tf(f"EPSG:{WORK_EPSG}", str(epsg_or_wkt)).transform(np.asarray(e, float), np.asarray(n, float))


# ---------------------------------------------------------------- KSA sphere frames

def _ccf(lat_deg, lon_deg, radius=EARTH_RADIUS_M):
    lat = np.radians(np.asarray(lat_deg, float))
    lon = np.radians(np.asarray(lon_deg, float))
    c = np.cos(lat)
    return np.stack([c * np.cos(lon), c * np.sin(lon), np.sin(lat)], axis=-1) * radius


@dataclass(frozen=True)
class Tangent:
    """Tangent frame at a sphere point. Rows of `axes` are up, east, north (as the game's GetAxesCcf)."""

    lat: float
    lon: float

    @property
    def origin(self):
        return _ccf(self.lat, self.lon)

    @property
    def axes(self):
        up = _ccf(self.lat, self.lon, 1.0)
        z = np.array([0.0, 0.0, 1.0])
        south = np.cross(np.cross(z, up), up)
        south /= np.linalg.norm(south)
        east = np.cross(up, south)
        return np.stack([up, east, -south])

    def en_of(self, lat, lon):
        """Orthographic projection onto the tangent plane: (east, north) metres."""
        d = _ccf(lat, lon) - self.origin
        a = self.axes
        return d @ a[1], d @ a[2]

    def latlon_of(self, east, north):
        east = np.asarray(east, float)
        north = np.asarray(north, float)
        a = self.axes
        up = np.sqrt(EARTH_RADIUS_M ** 2 - (east ** 2 + north ** 2)) - EARTH_RADIUS_M
        p = self.origin + east[..., None] * a[1] + north[..., None] * a[2] + up[..., None] * a[0]
        r = np.linalg.norm(p, axis=-1)
        return np.degrees(np.arcsin(p[..., 2] / r)), np.degrees(np.arctan2(p[..., 1], p[..., 0]))


def sphere_drop(east, north):
    d2 = np.asarray(east, float) ** 2 + np.asarray(north, float) ** 2
    return EARTH_RADIUS_M - np.sqrt(EARTH_RADIUS_M ** 2 - d2)


@dataclass(frozen=True)
class Grid:
    """250 m tiles on the site's tangent plane, same indexing and ids as tools/buildings."""

    site: Tangent
    size: float = 250.0
    prefix: str = "sb"

    def index(self, east, north):
        return int(math.floor(east / self.size)), int(math.floor(north / self.size))

    def anchor(self, i, j) -> Tangent:
        lat, lon = self.site.latlon_of((i + 0.5) * self.size, (j + 0.5) * self.size)
        return Tangent(float(lat), float(lon))

    def tile_id(self, i, j):
        ew = f"e{i:03d}" if i >= 0 else f"w{-i:03d}"
        ns = f"n{j:03d}" if j >= 0 else f"s{-j:03d}"
        return f"{self.prefix}_{ew}_{ns}"


class UtmToTile:
    """Maps working-CRS points (E, N, z NAVD88) into a tile's KSA frame (+X up, +Y east, +Z north)."""

    def __init__(self, anchor: Tangent, z_ref: float):
        self.anchor = anchor
        self.z_ref = z_ref
        # The tile is small (250 m); fit an affine map UTM -> tangent EN on a 5x5 lattice around the anchor
        # and keep the residual for diagnostics. Exact projection is used anyway when building.
        self._cache = {}

    def en(self, e, n):
        lon, lat = utm_to_lonlat(e, n)
        return self.anchor.en_of(lat, lon)

    def to_ksa(self, xyz):
        xyz = np.asarray(xyz, float)
        if len(xyz) == 0:
            return np.zeros((0, 3))
        east, north = self.en(xyz[:, 0], xyz[:, 1])
        up = xyz[:, 2] - self.z_ref - sphere_drop(east, north)
        return np.stack([up, east, north], axis=1)

    def dir_to_ksa(self, xyz_dir, at_xyz):
        """Rotate direction vectors (normals). UTM grid north differs from true north by the
        meridian convergence (~1 deg here); estimate the local rotation numerically."""
        d = np.asarray(xyz_dir, float)
        if len(d) == 0:
            return np.zeros((0, 3))
        c = np.asarray(at_xyz, float).mean(axis=0)
        key = (round(c[0], -1), round(c[1], -1))
        if key not in self._cache:
            e0, n0 = self.en(np.array([c[0], c[0] + 10.0, c[0]]), np.array([c[1], c[1], c[1] + 10.0]))
            ex = np.array([e0[1] - e0[0], n0[1] - n0[0]]) / 10.0
            ny = np.array([e0[2] - e0[0], n0[2] - n0[0]]) / 10.0
            self._cache[key] = np.array([[ex[0], ny[0]], [ex[1], ny[1]]])
        m = self._cache[key]
        en = d[:, :2] @ m.T
        out = np.stack([d[:, 2], en[:, 0], en[:, 1]], axis=1)
        out /= np.maximum(np.linalg.norm(out, axis=1, keepdims=True), 1e-12)
        return out

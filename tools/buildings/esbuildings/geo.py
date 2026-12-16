"""KSA sphere geometry: lat/lon to CCF, tangent frames, tile grid.

KSA treats Earth as a sphere and indexes its maps by geodetic lat/lon directly
(docs/format.md section 1), so building footprints are placed on that sphere,
not on the WGS84 ellipsoid. That keeps them aligned with the draped imagery,
which goes through the same mapping.

Local frame convention (verified against KSAsource.cs LandmarkReference.GetAxesCcf
and UpdateStaticObjectRenderData, ~13853-13883): the Asmb-to-world matrix rows are
up, east, north, origin, applied to row vectors. So a mesh vertex (x, y, z) is
x * up + y * east + z * north: +X up, +Y east, +Z north. up x east = north, so the
frame is right-handed and glTF's CCW-front-face rule holds unchanged.
"""

from __future__ import annotations

import math
from dataclasses import dataclass

import numpy as np

# Earth MeanRadius in Content/Core/Astronomicals.xml is 6371 km (format.md section 2).
EARTH_RADIUS_M = 6_371_000.0


def latlon_to_ccf(lat_deg, lon_deg, radius=EARTH_RADIUS_M):
    """CCF position of a point on the KSA sphere: R * (cos(lat)cos(lon), cos(lat)sin(lon), sin(lat))."""
    lat = np.radians(np.asarray(lat_deg, dtype=np.float64))
    lon = np.radians(np.asarray(lon_deg, dtype=np.float64))
    clat = np.cos(lat)
    return np.stack([clat * np.cos(lon), clat * np.sin(lon), np.sin(lat)], axis=-1) * np.asarray(radius)[..., None]


def ccf_to_latlon(p):
    p = np.asarray(p, dtype=np.float64)
    r = np.linalg.norm(p, axis=-1)
    lat = np.degrees(np.arcsin(p[..., 2] / r))
    lon = np.degrees(np.arctan2(p[..., 1], p[..., 0]))
    return lat, lon


@dataclass(frozen=True)
class TangentFrame:
    """Up/east/north axes at a point on the sphere, built the same way as the game's GetAxesCcf."""

    lat_deg: float
    lon_deg: float

    @property
    def origin(self) -> np.ndarray:
        return latlon_to_ccf(self.lat_deg, self.lon_deg)

    @property
    def axes(self) -> np.ndarray:
        """3x3 matrix whose rows are up, east, north (CCF)."""
        up = latlon_to_ccf(self.lat_deg, self.lon_deg, 1.0)
        # Same construction as GetAxesCcf: south = normalise((Z x up) x up), east = up x south.
        south = np.cross(np.cross([0.0, 0.0, 1.0], up), up)
        south /= np.linalg.norm(south)
        east = np.cross(up, south)
        north = -south
        return np.stack([up, east, north])

    def project_en(self, lat_deg, lon_deg):
        """Orthographic projection of sphere points onto this tangent plane: (east, north) metres.

        Distances agree with the sphere to ~d^3/R^2 (a few mm at 10 km), which is
        far below footprint accuracy, and the inverse is exact.
        """
        p = latlon_to_ccf(lat_deg, lon_deg) - self.origin
        ax = self.axes
        return p @ ax[1], p @ ax[2]

    def unproject_en(self, east, north):
        """Inverse of project_en: the sphere point whose orthographic projection is (east, north)."""
        east = np.asarray(east, dtype=np.float64)
        north = np.asarray(north, dtype=np.float64)
        ax = self.axes
        # Point on the sphere: origin + e*E + n*N + u*U with |.| = R, solving for u (the near root).
        d2 = east * east + north * north
        u = np.sqrt(EARTH_RADIUS_M ** 2 - d2) - EARTH_RADIUS_M
        p = self.origin + east[..., None] * ax[1] + north[..., None] * ax[2] + u[..., None] * ax[0]
        return ccf_to_latlon(p)


def curvature_drop(east, north):
    """How far the sphere falls below the tangent plane at horizontal offset (east, north).

    Exact for the orthographic projection used above: R - sqrt(R^2 - d^2).
    """
    d2 = np.asarray(east) ** 2 + np.asarray(north) ** 2
    return EARTH_RADIUS_M - np.sqrt(EARTH_RADIUS_M ** 2 - d2)


@dataclass(frozen=True)
class TileGrid:
    """Square tiles of `size` metres on the site tangent plane, indexed (i east, j north).

    Tile (i, j) covers east in [i*size, (i+1)*size) and north in [j*size, (j+1)*size)
    relative to the site origin. Its anchor is the tile centre, taken back onto the sphere.
    """

    site: TangentFrame
    size: float = 250.0

    def index_of(self, east: float, north: float) -> tuple[int, int]:
        return int(math.floor(east / self.size)), int(math.floor(north / self.size))

    def centre_en(self, i: int, j: int) -> tuple[float, float]:
        return (i + 0.5) * self.size, (j + 0.5) * self.size

    def anchor(self, i: int, j: int) -> TangentFrame:
        e, n = self.centre_en(i, j)
        lat, lon = self.site.unproject_en(e, n)
        return TangentFrame(float(lat), float(lon))

    @staticmethod
    def tile_id(prefix: str, i: int, j: int) -> str:
        """Stable, filename- and XML-safe id: 'sb_w003_n002' is 3 tiles west, 2 north of the origin tile."""
        ew = f"e{i:03d}" if i >= 0 else f"w{-i:03d}"
        ns = f"n{j:03d}" if j >= 0 else f"s{-j:03d}"
        return f"{prefix}_{ew}_{ns}"

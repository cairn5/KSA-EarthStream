"""Page geometry and page keys (docs/format.md section 2)."""
from __future__ import annotations

from dataclasses import dataclass

import numpy as np

from . import cubemap

PAGE_SIZE = 256
GUTTER = 8
PAYLOAD = PAGE_SIZE - 2 * GUTTER  # 240
EARTH_RADIUS_M = 6_371_000.0      # Astronomicals.xml: Earth <MeanRadius Km="6371" />

_FACE_SHIFT, _LEVEL_SHIFT, _Y_SHIFT = 61, 56, 28
_COORD_MASK = (1 << 28) - 1


def page_key(face: int, level: int, x: int, y: int) -> int:
    """uint64 key: face << 61 | L << 56 | y << 28 | x."""
    if not (0 <= face < 6 and 0 <= level <= 27 and 0 <= x < (1 << level) and 0 <= y < (1 << level)):
        raise ValueError(f"page out of range: face={face} L={level} x={x} y={y}")
    return (face << _FACE_SHIFT) | (level << _LEVEL_SHIFT) | (y << _Y_SHIFT) | x


def split_key(key: int) -> tuple[int, int, int, int]:
    return (key >> _FACE_SHIFT) & 7, (key >> _LEVEL_SHIFT) & 31, (key >> _Y_SHIFT) & _COORD_MASK, key & _COORD_MASK


@dataclass(frozen=True, order=True)
class Page:
    face: int
    level: int
    x: int
    y: int

    @property
    def key(self) -> int:
        return page_key(self.face, self.level, self.x, self.y)

    @staticmethod
    def from_key(key: int) -> "Page":
        f, L, y, x = split_key(key)
        return Page(f, L, x, y)

    def __str__(self) -> str:
        return f"f{self.face}/L{self.level}/{self.x}_{self.y}"


def texel_centre_uv(page: Page, sub: int = 1):
    """u, v of (sub x sub) sample points inside every image texel, gutters included.

    Returns arrays of shape (PAGE_SIZE*sub, PAGE_SIZE*sub); index [row, col]. With sub=1
    these are the texel centres: image column c -> payload index i = c - GUTTER and
    u = (x + (i + 0.5)/240) / 2^L. Row 0 is the smallest v.
    """
    n = PAGE_SIZE * sub
    # Position in payload-texel units of each sub-sample, measured from the payload origin.
    k = (np.arange(n, dtype=np.float64) + 0.5) / sub - GUTTER
    scale = 1.0 / (PAYLOAD * (1 << page.level))
    u = page.x / (1 << page.level) + k * scale
    v = page.y / (1 << page.level) + k * scale
    uu, vv = np.meshgrid(u, v)  # uu varies along columns, vv along rows
    return uu, vv


def texel_index_of_uv(page: Page, u, v):
    """Continuous image (col, row) of a face uv on `page`; texel centres sit at integers."""
    n = 1 << page.level
    col = (np.asarray(u) * n - page.x) * PAYLOAD + GUTTER - 0.5
    row = (np.asarray(v) * n - page.y) * PAYLOAD + GUTTER - 0.5
    return col, row


def page_of_uv(level: int, u, v):
    """Page indices containing face uv (payload ownership, gutters ignored)."""
    n = 1 << level
    x = np.clip(np.floor(np.asarray(u) * n), 0, n - 1).astype(np.int64)
    y = np.clip(np.floor(np.asarray(v) * n), 0, n - 1).astype(np.int64)
    return x, y


def page_for_latlon(level: int, lat: float, lon: float) -> Page:
    f, u, v = cubemap.latlon_to_face_uv(lat, lon)
    x, y = page_of_uv(level, u, v)
    return Page(int(f), level, int(x), int(y))


def texel_size_at_centre_m(level: int) -> float:
    return 2.0 * EARTH_RADIUS_M / (PAYLOAD * (1 << level))


def page_latlon_bounds(page: Page, gutter: bool = True, n_edge: int = 17):
    """Conservative (lat_min, lat_max, lon_min, lon_max) of a page's footprint.

    Page edges are great-circle arcs, so we sample them densely and pad by a little.
    Longitude is unwrapped around the page centre; callers in this project never cross
    the antimeridian (Gulf and Starbase sit on face 3), but the pad keeps it safe-ish.
    """
    g = GUTTER / PAYLOAD if gutter else 0.0
    n = 1 << page.level
    t = np.linspace(-g, 1 + g, n_edge)
    edges_u = np.concatenate([t, t, np.full(n_edge, -g), np.full(n_edge, 1 + g)])
    edges_v = np.concatenate([np.full(n_edge, -g), np.full(n_edge, 1 + g), t, t])
    u = (page.x + edges_u) / n
    v = (page.y + edges_v) / n
    lat, lon = cubemap.face_uv_to_latlon(page.face, u, v)
    clat, clon = cubemap.face_uv_to_latlon(page.face, (page.x + 0.5) / n, (page.y + 0.5) / n)
    lon = (lon - clon + 180.0) % 360.0 - 180.0 + clon
    # Pad by a twentieth of the extent: the arcs between samples bulge only slightly.
    plat = 0.05 * (lat.max() - lat.min()) + 1e-9
    plon = 0.05 * (lon.max() - lon.min()) + 1e-9
    # A page containing a pole needs the full longitude range.
    pole_dir = np.array([[0, 0, 1.0], [0, 0, -1.0]])
    pf, pu, pv = cubemap.dir_to_face_uv(pole_dir)
    for f, uu, vv, sign in zip(pf, pu, pv, (1, -1)):
        if f == page.face and page.x - g <= uu * n <= page.x + 1 + g and page.y - g <= vv * n <= page.y + 1 + g:
            return (float(lat.min()) if sign > 0 else -90.0, 90.0 if sign > 0 else float(lat.max()), -180.0, 180.0)
    return (float(lat.min() - plat), float(lat.max() + plat), float(lon.min() - plon), float(lon.max() + plon))


def pages_covering_latlon_points(level: int, lat, lon, margin: int = 1):
    """Per face, the inclusive page rectangle (x0, y0, x1, y1) covering the given points.

    The points should densely sample a region (outline plus interior grid); `margin`
    extra pages on each side make sure pages whose gutter touches the region are kept.
    """
    f, u, v = cubemap.latlon_to_face_uv(np.ravel(lat), np.ravel(lon))
    n = 1 << level
    out = {}
    for face in np.unique(f):
        m = f == face
        x, y = page_of_uv(level, u[m], v[m])
        out[int(face)] = (
            max(0, int(x.min()) - margin), max(0, int(y.min()) - margin),
            min(n - 1, int(x.max()) + margin), min(n - 1, int(y.max()) + margin),
        )
    return out

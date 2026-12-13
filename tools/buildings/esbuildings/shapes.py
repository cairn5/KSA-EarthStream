"""Procedural building pieces: storeyed walls, planar roofs, tanks, domes and barrels.

Everything here works in tile-local map coordinates: (east, north) metres on the
tile's tangent plane and height in metres above the tile's ground reference. UVs
follow uvlayout.py.
"""

from __future__ import annotations

import math
from dataclasses import dataclass

import mapbox_earcut as earcut
import numpy as np
from shapely.geometry import MultiPolygon, Polygon
from shapely.geometry.polygon import orient

from . import uvlayout as uvl
from .meshbuilder import MeshBuilder

UP = np.array([0.0, 0.0, 1.0])
DOWN = -UP


# ---------------------------------------------------------------- small 2D helpers

def polygons_of(geom) -> list[Polygon]:
    if geom is None or geom.is_empty:
        return []
    if isinstance(geom, Polygon):
        return [geom]
    if isinstance(geom, MultiPolygon):
        return list(geom.geoms)
    return [g for g in getattr(geom, "geoms", []) if isinstance(g, Polygon) and not g.is_empty]


def ring_array(ring) -> np.ndarray:
    """Ring coordinates without the closing duplicate and without repeated points."""
    pts = np.asarray(ring.coords, dtype=np.float64)[:-1, :2]
    if len(pts) < 2:
        return pts
    keep = np.ones(len(pts), dtype=bool)
    keep[1:] = np.linalg.norm(np.diff(pts, axis=0), axis=1) > 1e-6
    pts = pts[keep]
    if len(pts) > 1 and np.linalg.norm(pts[0] - pts[-1]) <= 1e-6:
        pts = pts[:-1]
    return pts


def clip_convex_band(poly: list[tuple[float, float]], y0: float, y1: float) -> list[tuple[float, float]]:
    """Clip a convex polygon in (s, z) to the horizontal band y0 <= z <= y1 (Sutherland-Hodgman)."""
    def clip(pts, keep_above, y):
        out = []
        n = len(pts)
        for k in range(n):
            p, q = pts[k], pts[(k + 1) % n]
            pin = p[1] >= y if keep_above else p[1] <= y
            qin = q[1] >= y if keep_above else q[1] <= y
            if pin:
                out.append(p)
            if pin != qin:
                t = (y - p[1]) / (q[1] - p[1])
                out.append((p[0] + t * (q[0] - p[0]), y))
        return out
    pts = clip(poly, True, y0)
    if len(pts) < 3:
        return []
    pts = clip(pts, False, y1)
    return pts if len(pts) >= 3 else []


@dataclass(frozen=True)
class AxisFrame:
    """A building's principal axes: s along its long side, t across it."""

    origin: np.ndarray
    s_axis: np.ndarray
    t_axis: np.ndarray
    length: float   # extent along s
    width: float    # extent along t

    def st(self, pts: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        d = np.asarray(pts)[..., :2] - self.origin
        return d @ self.s_axis, d @ self.t_axis

    def band_polygon(self, t0: float, t1: float, pad: float = 1.0) -> Polygon:
        """Rectangle covering the whole building between t0 and t1 (across the long axis)."""
        s0, s1 = -pad, self.length + pad
        corners = [(s0, t0), (s1, t0), (s1, t1), (s0, t1)]
        return Polygon([tuple(self.origin + s * self.s_axis + t * self.t_axis) for s, t in corners])


def principal_frame(geom) -> AxisFrame:
    """Frame from the minimum rotated rectangle; origin at its corner with s, t >= 0 inside."""
    rect = geom.minimum_rotated_rectangle
    if not isinstance(rect, Polygon):   # degenerate (line or point)
        c = np.array(geom.centroid.coords[0])
        return AxisFrame(c, np.array([1.0, 0.0]), np.array([0.0, 1.0]), 0.0, 0.0)
    c = np.asarray(rect.exterior.coords)[:4]
    e0, e1 = c[1] - c[0], c[2] - c[1]
    l0, l1 = np.linalg.norm(e0), np.linalg.norm(e1)
    if l0 >= l1:
        s_axis, t_axis, length, width = e0 / max(l0, 1e-9), e1 / max(l1, 1e-9), l0, l1
    else:
        s_axis, t_axis, length, width = e1 / max(l1, 1e-9), e0 / max(l0, 1e-9), l1, l0
    # Keep (s, t, up) right-handed so "across" has a fixed sense, then put the origin at
    # the corner that makes all s, t inside the rectangle non-negative.
    if s_axis[0] * t_axis[1] - s_axis[1] * t_axis[0] < 0:
        t_axis = -t_axis
    o = c.mean(axis=0) - 0.5 * length * s_axis - 0.5 * width * t_axis
    return AxisFrame(o, s_axis, t_axis, float(length), float(width))


def rectangularity(geom) -> float:
    rect = geom.minimum_rotated_rectangle
    return float(geom.area / rect.area) if rect.area > 0 else 0.0


def circularity(geom) -> float:
    return float(4.0 * math.pi * geom.area / geom.length ** 2) if geom.length > 0 else 0.0


# ---------------------------------------------------------------- planes

@dataclass(frozen=True)
class Plane:
    """Height field h(e, n) = h0 + g . (e, n)."""

    h0: float
    g: tuple[float, float] = (0.0, 0.0)

    def at(self, pts: np.ndarray) -> np.ndarray:
        pts = np.asarray(pts)[..., :2]
        return self.h0 + pts @ np.asarray(self.g)

    @property
    def normal(self) -> np.ndarray:
        n = np.array([-self.g[0], -self.g[1], 1.0])
        return n / np.linalg.norm(n)


# ---------------------------------------------------------------- walls

def add_wall_ring(mb: MeshBuilder, ring: np.ndarray, z_base: float, tops: np.ndarray, band: uvl.Band,
                  z_foundation: float | None = None, storeys: bool = True, u_start: float = 0.0):
    """Walls along one ring (CCW exterior or CW hole), from z_base up to per-vertex `tops`.

    Each storey is its own row so it maps onto the wall band exactly once; a sloped top
    simply clips the upper rows. With `z_foundation` a concrete row runs from there up to
    z_base so the building never shows a gap over uneven ground.
    """
    n = len(ring)
    if n < 2:
        return u_start
    wall_h = float(np.max(tops) - z_base)
    if wall_h <= 1e-3:
        return u_start
    rows: list[tuple[float, float, uvl.Band]] = []
    if z_foundation is not None and z_foundation < z_base:
        rows.append((z_foundation, z_base, uvl.CONCRETE))
    if storeys:
        count = max(1, round(wall_h / uvl.STOREY_M))
    else:
        count = 1
    fh = wall_h / count
    rows += [(z_base + k * fh, z_base + (k + 1) * fh, band) for k in range(count)]

    pos, nrm, uv, tris, facing = [], [], [], [], []
    base = 0
    u = u_start
    for k in range(n):
        a, b = ring[k], ring[(k + 1) % n]
        d = b - a
        length = float(np.hypot(*d))
        if length < 1e-4:
            continue
        out_n = np.array([d[1] / length, -d[0] / length, 0.0])
        ta, tb = float(tops[k]), float(tops[(k + 1) % n])
        bottom = rows[0][0]
        quad = [(0.0, bottom), (length, bottom), (length, tb), (0.0, ta)]
        for z0, z1, rb in rows:
            piece = clip_convex_band(quad, z0, z1)
            if not piece:
                continue
            for s, z in piece:
                p2 = a + d * (s / length)
                pos.append((p2[0], p2[1], z))
                nrm.append(out_n)
                # V runs down the image (glTF; the game's loader does not flip it), so the
                # floor of each row maps to the band's lower edge, v1.
                uv.append(((u + s) / uvl.WALL_U_M, rb.v1 - rb.height * (z - z0) / (z1 - z0)))
            for j in range(1, len(piece) - 1):
                tris.append((base, base + j, base + j + 1))
                facing.append(out_n)
            base += len(piece)
        u += length
    if tris:
        mb.add(pos, nrm, uv, tris, facing=np.asarray(facing))
    return u


# ---------------------------------------------------------------- roofs and floors

def _earcut(poly: Polygon) -> tuple[np.ndarray, np.ndarray]:
    rings = [ring_array(poly.exterior)] + [ring_array(r) for r in poly.interiors]
    rings = [r for r in rings if len(r) >= 3]
    if not rings:
        return np.zeros((0, 2)), np.zeros((0, 3), dtype=np.int64)
    verts = np.concatenate(rings)
    ends = np.cumsum([len(r) for r in rings]).astype(np.uint32)
    idx = earcut.triangulate_float64(verts, ends)
    return verts, np.asarray(idx, dtype=np.int64).reshape(-1, 3)


def add_planar_surface(mb: MeshBuilder, geom, plane: Plane, frame: AxisFrame, strips: bool,
                       facing_up: bool = True, band: uvl.Band = uvl.ROOF):
    """A planar roof (or underside) over `geom`, cut into strips across the long axis.

    Strips run the full building length; each one maps onto the roof band once in V
    while U follows the long axis, so the roof texture lines up with the walls.
    """
    normal = plane.normal if facing_up else -plane.normal
    pieces: list[tuple[Polygon, float]] = []
    if strips and frame.width > uvl.ROOF_STRIP_M:
        k = 0
        while k * uvl.ROOF_STRIP_M < frame.width + 1e-6:
            t0 = k * uvl.ROOF_STRIP_M
            cut = geom.intersection(frame.band_polygon(t0 - (1.0 if k == 0 else 0.0),
                                                       t0 + uvl.ROOF_STRIP_M + (1.0 if (k + 1) * uvl.ROOF_STRIP_M >= frame.width else 0.0)))
            pieces += [(p, t0) for p in polygons_of(cut)]
            k += 1
    else:
        pieces = [(p, 0.0) for p in polygons_of(geom)]
    for poly, t0 in pieces:
        verts, tris = _earcut(poly)
        if len(tris) == 0:
            continue
        h = plane.at(verts)
        s, t = frame.st(verts)
        if strips:
            v = band.v0 + band.height * np.clip((t - t0) / uvl.ROOF_STRIP_M, 0.0, 1.0)
        else:
            v = np.full(len(verts), band.mid)
        uv = np.stack([s / uvl.ROOF_U_M, v], axis=1)
        pos = np.column_stack([verts, h])
        mb.add(pos, np.tile(normal, (len(verts), 1)), uv, tris, facing=normal)


# ---------------------------------------------------------------- whole prisms

def roof_tops_for_ring(ring: np.ndarray, roof_fn) -> np.ndarray:
    return np.asarray([roof_fn(p) for p in ring], dtype=np.float64)


def insert_ridge_points(ring: np.ndarray, frame: AxisFrame, t_ridge: float) -> np.ndarray:
    """Add a vertex wherever the ring crosses the ridge line, so wall tops stay piecewise linear."""
    out = []
    _, t = frame.st(ring)
    n = len(ring)
    for k in range(n):
        a, b = ring[k], ring[(k + 1) % n]
        ta, tb = t[k] - t_ridge, t[(k + 1) % n] - t_ridge
        out.append(a)
        if ta * tb < 0:
            f = ta / (ta - tb)
            out.append(a + f * (b - a))
    return np.asarray(out)


@dataclass
class PrismSpec:
    geom: Polygon | MultiPolygon      # tile-local footprint
    z_base: float                     # ground at the building, relative to the tile reference
    z_bottom: float                   # where the walls start: z_base + min_height
    z_top: float                      # z_base + height
    roof: str                         # flat | gabled | skillion | barrel
    roof_height: float                # for pitched roofs
    roof_direction: float | None      # skillion: compass degrees the roof faces
    band: uvl.Band
    z_foundation: float | None        # None for floating parts


def add_prism(mb: MeshBuilder, spec: PrismSpec, strips: bool = True, storeys: bool = True) -> str:
    """Extruded footprint with walls and a roof. Returns the roof shape actually built."""
    geom = spec.geom
    frame = principal_frame(geom)
    roof = spec.roof
    rh = min(spec.roof_height, max(0.0, spec.z_top - spec.z_bottom - 0.5)) if roof != "flat" else 0.0
    if roof != "flat" and rh < 0.2:
        roof = "flat"
    eave = spec.z_top - rh

    if roof == "gabled":
        half = 0.5 * frame.width
        t_mid = half

        def roof_fn(p):
            _, t = frame.st(np.asarray(p))
            return eave + rh * max(0.0, 1.0 - abs(float(t) - t_mid) / half)
        planes = []
        # Each half is planar: h = eave + rh * (1 - |t - t_mid| / half).
        for sign in (+1.0, -1.0):
            # h = eave + rh - sign*rh*(t - t_mid)/half, with t = (p - o) . t_axis
            gvec = -sign * rh / half * frame.t_axis
            h0 = eave + rh - sign * rh * (-(frame.origin @ frame.t_axis) - t_mid) / half
            planes.append((sign, Plane(float(h0), (float(gvec[0]), float(gvec[1])))))
    elif roof == "skillion":
        if spec.roof_direction is not None:
            th = math.radians(spec.roof_direction)
            down = np.array([math.sin(th), math.cos(th)])
        else:
            down = frame.t_axis
        pts = np.concatenate([ring_array(p.exterior) for p in polygons_of(geom)])
        q = pts @ down
        qmin, qmax = float(q.min()), float(q.max())
        span = max(qmax - qmin, 1e-6)
        # Highest at qmin (the back), falling by rh towards the side the roof faces.
        gvec = -rh / span * down
        plane = Plane(float(spec.z_top + rh * qmin / span), (float(gvec[0]), float(gvec[1])))

        def roof_fn(p):
            return float(plane.at(np.asarray(p)))
    elif roof == "barrel":
        def roof_fn(p):
            return eave
    else:
        def roof_fn(p):
            return spec.z_top

    for poly in polygons_of(geom):
        poly = orient(poly, sign=1.0)   # exterior CCW, holes CW: outward normal is on the right
        u = 0.0
        for ring in [poly.exterior, *poly.interiors]:
            pts = ring_array(ring)
            if len(pts) < 3:
                continue
            if roof == "gabled":
                pts = insert_ridge_points(pts, frame, 0.5 * frame.width)
            tops = roof_tops_for_ring(pts, roof_fn)
            u = add_wall_ring(mb, pts, spec.z_bottom, tops, spec.band, spec.z_foundation, storeys, u)
        if spec.z_foundation is None:
            add_planar_surface(mb, poly, Plane(spec.z_bottom), frame, strips=False, facing_up=False)

    if roof == "gabled":
        for sign, plane in planes:
            t_lo, t_hi = (0.5 * frame.width, frame.width + 1.0) if sign > 0 else (-1.0, 0.5 * frame.width)
            half_geom = geom.intersection(frame.band_polygon(t_lo, t_hi))
            add_planar_surface(mb, half_geom, plane, frame, strips)
    elif roof == "skillion":
        add_planar_surface(mb, geom, plane, frame, strips)
    elif roof == "barrel":
        add_barrel_roof(mb, frame, eave, rh, segments=12 if strips else 6)
    else:
        add_planar_surface(mb, geom, Plane(spec.z_top), frame, strips)
    return roof


def add_barrel_roof(mb: MeshBuilder, frame: AxisFrame, eave: float, rise: float, segments: int):
    """Half-elliptic vault over the frame's rectangle, running along s, with closed ends."""
    half = 0.5 * frame.width
    ang = np.linspace(0.0, math.pi, segments + 1)
    tt = half - half * np.cos(ang)              # across, 0..width
    zz = eave + rise * np.sin(ang)
    # Ellipse normal in (t, z): (cos/half, sin/rise) up to sign, pointing outward.
    nt = -np.cos(ang) / half
    nz = np.sin(ang) / max(rise, 1e-6)
    nn = np.stack([nt, nz], axis=1)
    nn /= np.linalg.norm(nn, axis=1, keepdims=True)
    o, sa, ta = frame.origin, frame.s_axis, frame.t_axis
    pos, nrm, uv = [], [], []
    for s in (0.0, frame.length):
        for k in range(segments + 1):
            p = o + s * sa + tt[k] * ta
            pos.append((p[0], p[1], zz[k]))
            n2 = nn[k, 0] * ta
            nrm.append((n2[0], n2[1], nn[k, 1]))
            uv.append((s / uvl.ROOF_U_M, uvl.ROOF.mid))
    m = segments + 1
    tris = []
    for k in range(segments):
        tris += [(k, k + 1, m + k + 1), (k, m + k + 1, m + k)]
    mb.add(pos, nrm, uv, tris)
    # Gable ends: fan from the middle of the base line.
    for s, outward in ((0.0, -sa), (frame.length, sa)):
        centre = o + s * sa + half * ta
        epos = [(centre[0], centre[1], eave)]
        for k in range(segments + 1):
            p = o + s * sa + tt[k] * ta
            epos.append((p[0], p[1], zz[k]))
        en = np.array([outward[0], outward[1], 0.0])
        etris = [(0, k + 1, k + 2) for k in range(segments)]
        euv = [(0.0, uvl.CONCRETE.mid)] * len(epos)
        mb.add(epos, [en] * len(epos), euv, etris, facing=en)


# ---------------------------------------------------------------- tanks

def add_vertical_cylinder(mb: MeshBuilder, centre, radius: float, z_bottom: float, z_wall_top: float,
                          cap: str, cap_height: float, segments: int, cap_rings: int,
                          band: uvl.Band = uvl.TANK, bottom_face: bool = False):
    """Upright cylinder with smooth sides, one storey-like row per 3 m, and a flat, dome or cone cap."""
    c = np.asarray(centre, dtype=np.float64)
    ang = np.linspace(0.0, 2.0 * math.pi, segments + 1)
    ring = np.stack([np.cos(ang), np.sin(ang)], axis=1)
    circumference = 2.0 * math.pi * radius
    wall_h = z_wall_top - z_bottom
    rows = max(1, round(wall_h / uvl.STOREY_M))
    zs = np.linspace(z_bottom, z_wall_top, rows + 1)
    pos, nrm, uv, tris = [], [], [], []
    for r in range(rows):
        base = len(pos)
        for z, vv in ((zs[r], band.v1), (zs[r + 1], band.v0)):   # ring floor at the band's lower edge
            for k in range(segments + 1):
                p = c + radius * ring[k]
                pos.append((p[0], p[1], z))
                nrm.append((ring[k, 0], ring[k, 1], 0.0))
                uv.append((circumference * k / segments / uvl.WALL_U_M, vv))
        m = segments + 1
        for k in range(segments):
            tris += [(base + k, base + k + 1, base + m + k + 1), (base + k, base + m + k + 1, base + m + k)]
    mb.add(pos, nrm, uv, tris)

    # Cap: rings of an ellipsoid (dome), straight lines (cone) or one disc (flat).
    if cap == "flat" or cap_height <= 0.05:
        cap_rings_used = 1
    else:
        cap_rings_used = max(1, cap_rings)
    pos, nrm, uv, tris = [], [], [], []
    for r in range(cap_rings_used + 1):
        f = r / cap_rings_used
        if cap == "dome":
            phi = f * 0.5 * math.pi
            rr, z = radius * math.cos(phi), z_wall_top + cap_height * math.sin(phi)
            nr, nzc = math.cos(phi) / radius, math.sin(phi) / max(cap_height, 1e-6)
        elif cap == "cone":
            rr, z = radius * (1.0 - f), z_wall_top + cap_height * f
            nr, nzc = cap_height, radius
        else:
            rr, z = radius * (1.0 - f), z_wall_top
            nr, nzc = 0.0, 1.0
        ln = math.hypot(nr, nzc)
        for k in range(segments + 1):
            p = c + rr * ring[k]
            pos.append((p[0], p[1], z))
            nrm.append((nr / ln * ring[k, 0], nr / ln * ring[k, 1], nzc / ln))
            uv.append((p[0] / uvl.WALL_U_M, band.mid))
    m = segments + 1
    for r in range(cap_rings_used):
        b = r * m
        for k in range(segments):
            tris += [(b + k, b + k + 1, b + m + k + 1), (b + k, b + m + k + 1, b + m + k)]
    mb.add(pos, nrm, uv, tris)
    if bottom_face:
        pos = [(c[0] + radius * ring[k, 0], c[1] + radius * ring[k, 1], z_bottom) for k in range(segments)]
        pos.append((c[0], c[1], z_bottom))
        tris = [(segments, k, (k + 1) % segments) for k in range(segments)]
        mb.add(pos, [DOWN] * len(pos), [(0.0, uvl.CONCRETE.mid)] * len(pos), tris, facing=DOWN)


def add_horizontal_tank(mb: MeshBuilder, centre, axis, length: float, radius: float, z_axis: float,
                        segments: int, head_rings: int, band: uvl.Band = uvl.TANK):
    """Horizontal cylinder (bullet tank) with semi-ellipsoidal heads, lying along `axis`."""
    c = np.asarray(centre, dtype=np.float64)
    ax = np.asarray(axis, dtype=np.float64)
    ax = ax / np.linalg.norm(ax)
    side = np.array([-ax[1], ax[0]])
    head = min(0.5 * radius, 0.25 * length)
    body_half = 0.5 * length - head
    ang = np.linspace(0.0, 2.0 * math.pi, segments + 1)
    # Cross-section directions in 3D: across (side) and up.
    dirs = [(math.cos(a) * side[0], math.cos(a) * side[1], math.sin(a)) for a in ang]
    # Profile stations: (position along the axis, radius fraction), from the left pole to the right one.
    left = [(-body_half - head * math.cos(phi), math.sin(phi)) for phi in np.linspace(0.0, 0.5 * math.pi, head_rings + 1)]
    right = [(body_half + head * math.cos(phi), math.sin(phi)) for phi in np.linspace(0.5 * math.pi, 0.0, head_rings + 1)]
    stations = left + right
    pos, nrm, uv, tris = [], [], [], []
    m = segments + 1
    for si, (x, f) in enumerate(stations):
        # Normal of the ellipsoidal head blends from the axis direction to radial.
        if abs(x) > body_half + 1e-9:
            dx = (abs(x) - body_half) / max(head, 1e-6)
            axial = math.copysign(dx / max(head, 1e-6), x)
            radial = f / max(radius, 1e-6)
        else:
            axial, radial = 0.0, 1.0
        for k in range(segments + 1):
            d = dirs[k]
            p2 = c + x * ax + radius * f * np.array(d[:2])
            pos.append((p2[0], p2[1], z_axis + radius * f * d[2]))
            n = np.array([axial * ax[0] + radial * d[0], axial * ax[1] + radial * d[1], radial * d[2]])
            nrm.append(n / max(np.linalg.norm(n), 1e-9))
            uv.append((x / uvl.WALL_U_M, band.mid))
        if si > 0:
            b = (si - 1) * m
            for k in range(segments):
                tris += [(b + k, b + k + 1, b + m + k + 1), (b + k, b + m + k + 1, b + m + k)]
    mb.add(pos, nrm, uv, tris)


def add_saddles(mb: MeshBuilder, centre, axis, length: float, radius: float, z_ground: float,
                z_axis: float, band: uvl.Band = uvl.CONCRETE):
    """Two concrete blocks under a horizontal tank so it does not float."""
    ax = np.asarray(axis, dtype=np.float64) / np.linalg.norm(axis)
    side = np.array([-ax[1], ax[0]])
    top = z_axis - 0.6 * radius
    if top <= z_ground + 0.05:
        return
    for x in (-0.3 * length, 0.3 * length):
        c = np.asarray(centre) + x * ax
        hw, hl = 0.7 * radius, 0.4
        ring = np.array([c - hl * ax - hw * side, c + hl * ax - hw * side,
                         c + hl * ax + hw * side, c - hl * ax + hw * side])
        add_wall_ring(mb, ring, z_ground - 0.5, np.full(4, top), band, None, storeys=False)

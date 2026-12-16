"""Merging the LoD1 (OSM + lidar heights) and LoD2 (lidar roofs) building sets into one per-building set.

Pure functions only; merge_buildings.py does the IO. Research 06 §2 describes the rules:

- LoD2 where its roof was fitted well (no fallback, watertight, inlier RMSE <= 1 m, at least half the roof points
  within 0.5 m), LoD1 for every LoD2 fallback: the LoD2 stand-in is only a flat p90 prism, while LoD1 keeps the
  OSM roof shapes and tank shapes.
- LoD1 pieces that a LoD2 building already stands for (`lod1Covered`) are dropped only when that building is
  LoD2; under a LoD1 building they stay as LoD1 built them.
- Each building gets its own anchor and its own x = 0 (its own ground), and its foundation is stretched down to
  a deep plinth, so the mod can stand every building on the game terrain where it is.
"""

from __future__ import annotations

import math
from dataclasses import dataclass

import numpy as np
from shapely.geometry import MultiPolygon, Polygon

PLINTH_M = 8.0                 # foundations reach this far below each building's own ground
FLOATING_MIN_X_M = 0.5         # a mesh whose lowest vertex is above this has no foundation (canopies, crowns)
FOUNDATION_TOL_M = 0.05        # vertices this close to the lowest level belong to the foundation ring
OUTLINE_SAMPLES = 16           # terrain samples along the outline
OUTLINE_INSET_M = 1.0
GRID_MIN_AREA_M2 = 1500.0      # footprints larger than this also get an interior grid
GRID_SPACING_M = 20.0
GRID_MAX = 48
FOOTPRINT_MAX_VERTICES = 32
MAX_BACKFACING_SHARE = 0.002   # research 06 §2.4: >= 99.8 % of triangles wound to agree with their normals

# LoD2 fit thresholds (research 06 §2.2).
MAX_RMSE_INLIER_M = 1.0
MIN_WITHIN_HALF_M = 0.5

# Categories every OSM id ends in, exactly one each.
CAT_LOD2 = "lod2"
CAT_LOD1 = "lod1"
CAT_COVERED = "covered"
CAT_EXCLUDED = "excluded"
CAT_SKIPPED = "skipped"
CAT_REPLACED = "replaced"
CATEGORIES = (CAT_LOD2, CAT_LOD1, CAT_COVERED, CAT_EXCLUDED, CAT_SKIPPED, CAT_REPLACED)


@dataclass(frozen=True)
class Choice:
    key: str
    category: str
    reason: str
    by: str | None = None      # the covering building, for CAT_COVERED

    @property
    def built(self) -> bool:
        return self.category in (CAT_LOD2, CAT_LOD1)


def lod2_fit_ok(meta: dict) -> tuple[bool, str]:
    """Whether a LoD2 reconstruction is good enough to replace LoD1, and why not."""
    if meta.get("fallback"):
        return False, f"lod2-fallback:{meta.get('fallback_code') or 'unknown'}"
    if not (meta.get("solid") or {}).get("watertight"):
        return False, "lod2-not-watertight"
    fit = meta.get("fit") or {}
    rmse = fit.get("rmse_inlier_m")
    within = fit.get("within_0_5m")
    if rmse is None or within is None:
        return False, "lod2-no-fit-stats"
    if rmse > MAX_RMSE_INLIER_M:
        return False, f"lod2-poor-fit:rmse_inlier {rmse:.2f} m"
    if within < MIN_WITHIN_HALF_M:
        return False, f"lod2-poor-fit:within_0_5m {within:.2f}"
    return True, f"fitted:{meta.get('roof_type') or meta.get('kind')}"


def lod2_skipped(meta: dict) -> bool:
    return meta.get("kind") == "skipped" or meta.get("fallback_code") == "no_ground"


def select(lod1_keys: set[str], lod2_metas: dict[str, dict], covered_by: dict[str, str],
           replaced_by_parts: set[str], excluded: set[str], outside_dem: set[str] = frozenset()) -> dict[str, Choice]:
    """One Choice per OSM id in either set (plus nothing else).

    lod1_keys: ids tools/buildings built. lod2_metas: tools/roofs metadata per id. covered_by: LoD1 id -> the LoD2
    building that stands for it (manifest lod1Covered). replaced_by_parts: outlines tools/buildings replaced by
    their building:parts. excluded: ids the active exclusions remove (re-checked here). outside_dem: ids
    tools/buildings skipped for having no DEM under them.
    """
    out: dict[str, Choice] = {}
    keys = set(lod1_keys) | set(lod2_metas)
    # Pass 1: everything except the covered pieces, whose fate depends on their cover's choice.
    for key in sorted(keys):
        meta = lod2_metas.get(key)
        if key in excluded:
            out[key] = Choice(key, CAT_EXCLUDED, "exclusions.json")
            continue
        if key in outside_dem or (meta is not None and lod2_skipped(meta) and key not in lod1_keys):
            out[key] = Choice(key, CAT_SKIPPED, "no ground: outside the USGS DEM and lidar")
            continue
        if meta is not None:
            ok, why = lod2_fit_ok(meta)
            if ok:
                out[key] = Choice(key, CAT_LOD2, why)
                continue
            if key in lod1_keys:
                out[key] = Choice(key, CAT_LOD1, why)
            elif key in replaced_by_parts:
                out[key] = Choice(key, CAT_REPLACED, f"{why}; tools/buildings built its building:parts instead")
            else:
                # Only LoD2 has it, as a stand-in: better than nothing.
                out[key] = Choice(key, CAT_LOD2, f"{why}; lod2 stand-in, no LoD1")
            continue
        if key in covered_by:
            continue
        out[key] = Choice(key, CAT_LOD1, "lod1-only")
    # Pass 2: covered LoD1 pieces.
    for key in sorted(keys - set(out)):
        by = covered_by[key]
        cover = out.get(by)
        if cover is not None and cover.category == CAT_LOD2:
            out[key] = Choice(key, CAT_COVERED, f"inside {by}, which is LoD2", by)
        else:
            out[key] = Choice(key, CAT_LOD1, f"lod1-only (its cover {by} is "
                                             f"{cover.category if cover else 'missing'}, so it stays)")
    return out


def extend_plinth(positions: np.ndarray, plinth_m: float = PLINTH_M) -> tuple[np.ndarray, int]:
    """Move the foundation ring (the lowest vertices, KSA axes: x up) down to x = -plinth_m.

    Returns the new positions and how many vertices moved. A mesh with no foundation (lowest vertex above
    FLOATING_MIN_X_M: canopies, floating building:parts) is returned unchanged.
    """
    p = np.array(positions, dtype=np.float64, copy=True)
    if len(p) == 0:
        return p, 0
    lowest = float(p[:, 0].min())
    if lowest > FLOATING_MIN_X_M:
        return p, 0
    ring = p[:, 0] <= lowest + FOUNDATION_TOL_M
    p[ring, 0] = -plinth_m
    return p, int(ring.sum())


def largest_polygon(geom) -> Polygon | None:
    if geom is None or geom.is_empty:
        return None
    if isinstance(geom, Polygon):
        return geom
    if isinstance(geom, MultiPolygon):
        return max(geom.geoms, key=lambda g: g.area)
    polys = [g for g in getattr(geom, "geoms", []) if isinstance(g, Polygon)]
    return max(polys, key=lambda g: g.area) if polys else None


def outline_points(poly: Polygon, count: int) -> np.ndarray:
    """`count` points spaced evenly by perimeter along a polygon's exterior."""
    ring = poly.exterior
    length = ring.length
    if length <= 0:
        c = poly.centroid
        return np.array([[c.x, c.y]] * count)
    pts = [ring.interpolate(length * (k + 0.5) / count) for k in range(count)]
    return np.array([[q.x, q.y] for q in pts])


def sample_points_en(geom) -> np.ndarray:
    """Terrain sample positions (east, north) about the building's anchor (research 06 §4.1).

    The centroid, OUTLINE_SAMPLES points along the outline inset by OUTLINE_INSET_M (or pulled half way to the
    centroid when the footprint is too thin to inset), and for footprints over GRID_MIN_AREA_M2 an interior grid
    at GRID_SPACING_M, at most GRID_MAX points.
    """
    poly = largest_polygon(geom)
    if poly is None:
        return np.zeros((1, 2))
    c = np.array([poly.centroid.x, poly.centroid.y])
    pts = [c]
    inset = largest_polygon(poly.buffer(-OUTLINE_INSET_M, join_style=2))
    if inset is not None and inset.area > 0.25 * poly.area:
        ring = outline_points(inset, OUTLINE_SAMPLES)
    else:
        ring = c + 0.5 * (outline_points(poly, OUTLINE_SAMPLES) - c)
    pts.extend(ring)
    if geom.area > GRID_MIN_AREA_M2:
        minx, miny, maxx, maxy = geom.bounds
        xs = np.arange(minx + GRID_SPACING_M / 2, maxx, GRID_SPACING_M)
        ys = np.arange(miny + GRID_SPACING_M / 2, maxy, GRID_SPACING_M)
        from shapely import contains_xy
        gx, gy = np.meshgrid(xs, ys)
        gx, gy = gx.ravel(), gy.ravel()
        inside = contains_xy(geom, gx, gy)
        grid = np.column_stack([gx[inside], gy[inside]])
        if len(grid) > GRID_MAX:
            pick = np.linspace(0, len(grid) - 1, GRID_MAX).round().astype(int)
            grid = grid[pick]
        pts.extend(grid)
    return np.asarray(pts, dtype=np.float64)


def simplified_outline(geom, tol: float = 1.0, max_vertices: int = FOOTPRINT_MAX_VERTICES) -> np.ndarray:
    """The largest polygon's exterior, simplified, as (east, north) without the closing point, <= max_vertices."""
    poly = largest_polygon(geom)
    if poly is None:
        return np.zeros((0, 2))
    t = tol
    for _ in range(12):
        s = poly.simplify(t, preserve_topology=True)
        coords = np.asarray(s.exterior.coords)[:-1, :2]
        if len(coords) <= max_vertices:
            return coords
        t *= 1.6
    return np.asarray(poly.convex_hull.simplify(t).exterior.coords)[:-1, :2][:max_vertices]


def mean_roof_height(meta: dict, ground_navd88: float) -> float | None:
    """Area-weighted mean roof height above `ground_navd88` from a LoD2 building's faces (z = aE + bN + c)."""
    faces = meta.get("faces") or []
    total, acc = 0.0, 0.0
    for f in faces:
        ext = f.get("exterior")
        if not ext or len(ext) < 3:
            continue
        poly = Polygon(ext, [h for h in f.get("holes") or [] if len(h) >= 3])
        if not poly.is_valid or poly.area <= 0:
            poly = poly.buffer(0)
        if poly.is_empty or poly.area <= 0:
            continue
        a, b, c = f["abc"]
        ce = poly.centroid
        z = a * ce.x + b * ce.y + c        # a plane's mean over a polygon is its value at the centroid
        total += poly.area
        acc += poly.area * z
    if total <= 0:
        return None
    return acc / total - ground_navd88


def far_height(meta: dict, ground_navd88: float) -> float | None:
    """Height for the far LOD of a LoD2 building: mean roof for buildings, top of the shell for tanks."""
    kind = meta.get("kind")
    heights = meta.get("heights") or {}
    if kind in ("cylinder", "htank"):
        h = heights.get("ridge_above_ground_m")
        return float(h) if h is not None else None
    h = mean_roof_height(meta, ground_navd88)
    if h is None:
        h = heights.get("eave_above_ground_m")
    return None if h is None else float(h)


def mesh_name(key: str, lod: int, prefix: str = "EarthStream_SB_") -> str:
    """Globally unique MeshReference id. KSA drops glTF meshes whose name starts with '_Col'."""
    name = prefix + key.replace("/", "_") + f"_L{lod}"
    if name.startswith("_Col"):
        raise ValueError(name)
    return name


def template_key(key: str, lod: int, namespace: str = "SB") -> str:
    return f"EarthStream.{namespace}." + key.replace("/", "_") + f".L{lod}"


def bounding_radius(positions: np.ndarray) -> float:
    """Radius about the anchor (KSA frame origin) that holds every vertex."""
    if len(positions) == 0:
        return 0.0
    return float(np.linalg.norm(positions, axis=1).max())


def horizontal_radius(positions: np.ndarray) -> float:
    if len(positions) == 0:
        return 0.0
    return float(np.hypot(positions[:, 1], positions[:, 2]).max())


def round_list(a, nd=3):
    return [round(float(x), nd) for x in a]


def check_reconciliation(choices: dict[str, Choice], lod1_keys: set[str], lod2_keys: set[str]) -> list[str]:
    """Every id of both inputs lands in exactly one category; nothing else appears."""
    problems = []
    union = set(lod1_keys) | set(lod2_keys)
    if set(choices) != union:
        problems.append(f"ids differ from the union of the inputs: missing {sorted(union - set(choices))[:5]}, "
                        f"extra {sorted(set(choices) - union)[:5]}")
    bad = [c for c in choices.values() if c.category not in CATEGORIES]
    if bad:
        problems.append(f"unknown categories: {bad[:3]}")
    return problems


def is_finite_number(x) -> bool:
    return isinstance(x, (int, float)) and math.isfinite(x)

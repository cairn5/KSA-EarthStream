"""Per-tile mesh assembly: building specs to merged LOD meshes in the tile's own frame."""

from __future__ import annotations

import math
from dataclasses import dataclass

import numpy as np
import shapely

from . import industrial
from .classify import FOUNDATION_DEPTH_M, BuildingSpec
from .geo import TangentFrame, curvature_drop
from .meshbuilder import MeshBuilder, to_ksa
from .shapes import (PrismSpec, add_horizontal_tank, add_prism, add_saddles, add_vertical_cylinder,
                     circularity, polygons_of, principal_frame)


@dataclass(frozen=True)
class LodSettings:
    lod: int
    segment_length_m: float     # target edge length around cylinders
    min_segments: int
    max_segments: int
    cap_rings: int
    roof_strips: bool
    simplify_m: float           # footprint simplification tolerance (0 = none)
    min_area_m2: float          # drop smaller footprints ...
    min_height_m: float         # ... unless at least this tall


LOD0 = LodSettings(0, 1.0, 12, 48, 6, True, 0.0, 0.0, 0.0)
LOD1 = LodSettings(1, 4.0, 8, 16, 2, False, 1.0, 20.0, 6.0)
LODS = (LOD0, LOD1)


def to_tile(geom_site, site: TangentFrame, tile: TangentFrame):
    """Re-project a site-plane footprint into a tile's tangent plane (through lat/lon, exactly)."""
    def fwd(xy):
        lat, lon = site.unproject_en(xy[:, 0], xy[:, 1])
        return np.column_stack(tile.project_en(lat, lon))
    return shapely.transform(geom_site, fwd)


def segments_for(radius: float, lod: LodSettings) -> int:
    n = int(math.ceil(2 * math.pi * radius / lod.segment_length_m))
    return int(min(lod.max_segments, max(lod.min_segments, n)))


def building_mesh(spec: BuildingSpec, geom_tile, z_base: float, z_found: float, lod: LodSettings) -> tuple[MeshBuilder, str]:
    """One building's mesh for one LOD, in tile map coordinates. Returns the mesh and the shape built."""
    mb = MeshBuilder()
    if lod.simplify_m > 0:
        simple = geom_tile.simplify(lod.simplify_m, preserve_topology=True)
        if not simple.is_empty and simple.area > 0.5 * geom_tile.area:
            geom_tile = simple
    floating = spec.min_height > 0.05
    z_bottom = z_base + spec.min_height
    z_top = z_base + spec.height
    found = None if floating else z_found

    if spec.kind == "sphere":
        industrial.sphere(mb, geom_tile, z_found, z_bottom, z_top, lod.lod > 0)
        return mb, "sphere"
    if spec.kind == "tower":
        industrial.tower(mb, geom_tile, z_found, z_bottom, z_top, lod.lod > 0)
        return mb, "tower"
    if spec.kind == "hangar" and lod.lod == 0 and geom_tile.area > .92 * geom_tile.minimum_rotated_rectangle.area:
        industrial.hangar_door(mb, geom_tile, z_bottom, z_top)
    if spec.kind == "vtank":
        frame = principal_frame(geom_tile)
        if circularity(geom_tile) >= 0.85:
            radius = math.sqrt(geom_tile.area / math.pi)
            c = geom_tile.centroid
            centre = np.array([c.x, c.y])
        else:
            # A tank mapped as a rough square or rectangle: the inscribed circle, centred in it.
            radius = 0.5 * frame.width
            centre = frame.origin + 0.5 * frame.length * frame.s_axis + 0.5 * frame.width * frame.t_axis
        cap = spec.roof if spec.roof in ("dome", "cone") else "flat"
        cap_h = spec.roof_height if cap != "flat" else 0.0
        add_vertical_cylinder(mb, centre, radius, found if found is not None else z_bottom,
                              z_top - cap_h, cap, cap_h, segments_for(radius, lod), lod.cap_rings,
                              bottom_face=floating)
        return mb, f"vtank/{cap}"
    if spec.kind == "htank":
        frame = principal_frame(geom_tile)
        tank_h = z_top - z_bottom
        radius = max(0.3, min(0.5 * frame.width, 0.5 * tank_h))
        centre = frame.origin + 0.5 * frame.length * frame.s_axis + 0.5 * frame.width * frame.t_axis
        z_axis = z_top - radius
        add_horizontal_tank(mb, centre, frame.s_axis, frame.length, radius, z_axis,
                            segments_for(radius, lod), max(1, lod.cap_rings // 2))
        add_saddles(mb, centre, frame.s_axis, frame.length, radius, z_bottom, z_axis)
        return mb, "htank"
    built = add_prism(mb, PrismSpec(geom_tile, z_base, z_bottom, z_top, spec.roof, spec.roof_height,
                                    spec.roof_direction, spec.band, found),
                      strips=lod.roof_strips, storeys=True)
    return mb, f"prism/{built}"


# The tile's vertical reference (x = 0) is the bare-earth ground at the anchor, so that the
# mod can put x = 0 on the game terrain sampled at the anchor (datum B) and every building
# lands at its own DEM ground. A robust median over a small disc keeps a single pixel
# (a ditch, a kerb, a NaN) from moving the whole tile.
ANCHOR_GROUND_RADIUS_M = 5.0
ANCHOR_GROUND_MIN_SAMPLES = 10

GROUND_AT_ANCHOR = "anchor"            # groundRef.source values
GROUND_FROM_BUILDINGS = "buildings"
GROUND_NONE = "none"


def anchor_ground(dem, anchor: TangentFrame, radius: float = ANCHOR_GROUND_RADIUS_M) -> float | None:
    """Median DEM height within `radius` metres of the anchor, or None where the DEM has no data."""
    if dem is None:
        return None
    g = np.arange(-math.floor(radius), math.floor(radius) + 1, 1.0)
    ee, nn = np.meshgrid(g, g)
    inside = ee * ee + nn * nn <= radius * radius
    lat, lon = anchor.unproject_en(ee[inside], nn[inside])
    v = dem.sample_lonlat(lon, lat)
    v = v[np.isfinite(v)]
    return float(np.median(v)) if v.size >= ANCHOR_GROUND_MIN_SAMPLES else None


def tile_ground_ref(dem, anchor: TangentFrame, building_grounds: list[float]) -> tuple[float | None, str]:
    """The tile's x = 0 height (NAVD88) and where it came from.

    Normally the DEM ground at the anchor. When the anchor has no DEM (the tile centre is off
    the lidar), the median ground under the tile's buildings stands in; the manifest says so,
    because then x = 0 is not the terrain at the anchor and the mod must place by datum.
    """
    g = anchor_ground(dem, anchor)
    if g is not None:
        return g, GROUND_AT_ANCHOR
    grounds = [x for x in building_grounds if x is not None and np.isfinite(x)]
    if grounds:
        return float(np.median(grounds)), GROUND_FROM_BUILDINGS
    return None, GROUND_NONE


def base_height(spec: BuildingSpec, ground_ref: float | None, ground_mode: str) -> tuple[float, float]:
    """(z_base, dip): a building's base above the tile's x = 0, and how far its ground falls below its median.

    relative: base = the building's median DEM ground - groundRef (follows real terrain, datum B).
    flat: every base at 0 (a levelled plateau, datum A).
    """
    if ground_mode == "relative" and ground_ref is not None and spec.ground_navd88 is not None:
        lowest = spec.ground_min_navd88 if spec.ground_min_navd88 is not None else spec.ground_navd88
        return spec.ground_navd88 - ground_ref, spec.ground_navd88 - lowest
    return 0.0, 0.0


@dataclass
class TileResult:
    lod: int
    positions: np.ndarray    # KSA axes, float64
    normals: np.ndarray
    uvs: np.ndarray
    triangles: np.ndarray
    buildings: int
    flipped: int


def build_tile(specs: list[BuildingSpec], site: TangentFrame, tile: TangentFrame, ground_ref: float | None,
               ground_mode: str, lod: LodSettings, shapes_out: dict | None = None) -> TileResult:
    merged = MeshBuilder()
    count = 0
    for spec in specs:
        if spec.path is None and spec.area_m2 < lod.min_area_m2 and spec.height < lod.min_height_m:
            continue
        geom = to_tile(spec.outline_site, site, tile)
        if not polygons_of(geom):
            continue
        z_base, dip = base_height(spec, ground_ref, ground_mode)
        z_found = z_base - FOUNDATION_DEPTH_M - dip
        if spec.path is not None:
            lat, lon = site.unproject_en(spec.path[:, 0], spec.path[:, 1])
            line = np.column_stack([*tile.project_en(lat, lon), spec.path[:, 2:]-spec.ground_navd88+z_base])
            mb, shape = MeshBuilder(), "rack"
            industrial.pipe_run(mb, line, lod.lod > 0, spec.tags.get("substance") == "water")
        else:
            mb, shape = building_mesh(spec, geom, z_base, z_found, lod)
        if shapes_out is not None and lod.lod == 0:
            shapes_out[spec.key] = shape
        merged.extend(mb)
        merged.flipped += mb.flipped
        count += 1
    p, n, uv, t = merged.arrays()
    # Put each vertex on the sphere: the tile's tangent plane rises above it away from the anchor.
    drop = curvature_drop(p[:, 0], p[:, 1]) if len(p) else 0.0
    pk, nk = to_ksa(p, n, -drop)
    return TileResult(lod.lod, pk, nk, uv, t, count, merged.flipped)


"""From OSM footprint plus lidar statistics to a BuildingSpec: shape, height, roof, band."""

from __future__ import annotations

import logging
import math
from dataclasses import dataclass, field

import numpy as np
import shapely
from shapely.geometry import MultiPolygon, Polygon

from . import heights as H
from . import uvlayout as uvl
from .geo import TangentFrame
from .osm import Footprint
from .rasters import Grid
from .shapes import circularity, principal_frame, rectangularity

log = logging.getLogger(__name__)

PITCHED = {"gabled", "gambrel", "hipped", "half-hipped", "pyramidal", "mansard", "saltbox", "side_hipped"}
TANK_MAN_MADE = {"storage_tank", "silo", "water_tower"}
INDUSTRIAL_CLASSES = {"industrial", "warehouse", "hangar", "manufacture", "construction", "roof", "container",
                      "rocket", "service", "transformer_tower", "storage_tank", "bunker"}
RESIDENTIAL_CLASSES = {"house", "detached", "static_caravan", "apartments", "residential", "office", "commercial",
                       "retail", "hotel", "dormitory", "public", "civic", "school", "government", "kiosk", "cabin"}
CANOPY_CLASSES = {"roof", "carport"}
CANOPY_THICKNESS_M = 0.6
FOUNDATION_DEPTH_M = 2.5


@dataclass
class BuildingSpec:
    key: str
    osm_type: str
    osm_id: int
    name: str
    building: str
    tags: dict
    outline_site: Polygon | MultiPolygon     # site tangent plane, metres
    centroid_ll: tuple[float, float]         # (lat, lon)
    area_m2: float
    kind: str                                # prism | vtank | htank
    roof: str                                # flat | gabled | skillion | barrel | dome | cone
    height: float
    min_height: float
    roof_height: float
    roof_direction: float | None
    band: uvl.Band
    height_source: str
    ground_navd88: float | None              # DEM median under the footprint
    ground_min_navd88: float | None
    ndsm: H.NdsmStats | None
    industrial_context: bool
    flags: list[str] = field(default_factory=list)
    tile: tuple[int, int] | None = None
    path: np.ndarray | None = None           # a pipe's line: east, north, axis and ground (site metres, NAVD88)


def _site_outline(fp: Footprint, site: TangentFrame):
    def fwd(xy):
        e, n = site.project_en(xy[:, 1], xy[:, 0])
        return np.column_stack([e, n])
    return shapely.transform(fp.outline_ll, fwd)


def sample_points(outline_site, site: TangentFrame, spacing: float = 1.0, erode: float = 0.75):
    """Lat/lon of a regular grid inside the footprint, eroded to keep wall-edge pixels out."""
    inner = outline_site.buffer(-erode) if erode > 0 else outline_site
    if inner.is_empty or inner.area < 4.0:
        inner = outline_site
    minx, miny, maxx, maxy = inner.bounds
    step = min(spacing, max(0.25, math.sqrt(inner.area) / 6.0))
    xs = np.arange(minx + step / 2, maxx, step)
    ys = np.arange(miny + step / 2, maxy, step)
    if len(xs) == 0 or len(ys) == 0:
        c = inner.centroid
        xs, ys = np.array([c.x]), np.array([c.y])
    gx, gy = np.meshgrid(xs, ys)
    gx, gy = gx.ravel(), gy.ravel()
    inside = shapely.contains_xy(inner, gx, gy)
    if not inside.any():
        c = inner.representative_point()
        gx, gy = np.array([c.x]), np.array([c.y])
    else:
        gx, gy = gx[inside], gy[inside]
    lat, lon = site.unproject_en(gx, gy)
    return lat, lon


def suppress_outlines_with_parts(fps: list[Footprint], site: TangentFrame) -> tuple[list[Footprint], list[tuple[Footprint, str]]]:
    """Simple 3D Buildings rule, applied conservatively.

    When building:part pieces describe a building, renderers draw the parts and not the
    outline. Mappers sometimes add only one part (Tower 2 has just its 6 m crown as a
    part), so the outline is dropped only when parts cover most of it and one of them
    reaches the ground.
    """
    parts = [f for f in fps if f.is_part]
    dropped: list[tuple[Footprint, str]] = []
    keep: list[Footprint] = []
    for f in fps:
        if f.is_part or not parts:
            keep.append(f)
            continue
        inside = [p for p in parts if f.outline_ll.intersects(p.outline_ll.representative_point())]
        if not inside:
            keep.append(f)
            continue
        cover = sum(f.outline_ll.intersection(p.outline_ll).area for p in inside) / max(f.outline_ll.area, 1e-30)
        bottoms = [H.parse_length(p.tags.get("min_height")) or 0.0 for p in inside]
        grounded = min(bottoms) < 0.5
        if cover >= 0.8 and grounded:
            dropped.append((f, f"outline replaced by {len(inside)} building:part(s) ({cover:.0%} cover)"))
        else:
            f.notes.append(f"{len(inside)} building:part(s) cover {cover:.0%}; outline kept")
            if not grounded and cover >= 0.8:
                # The parts only describe the top; the outline is the body below them.
                f.height_cap = min(bottoms)
            keep.append(f)
    return keep, dropped


# Round footprints that are not tanks are usually ordinary round buildings (a kiosk, the
# observatory): they get prism walls in their class band. Only these look like smooth
# steel cylinders and get the tank skin: rockets on display, metal-clad round parts,
# and anything much taller than it is wide (a stack or a column).
SLENDER_RATIO = 2.5


def is_steel_cylinder(tags: dict, height: float, diameter: float) -> bool:
    if tags.get("historic") in ("monument", "memorial") or tags.get("building") == "rocket":
        return True
    if (tags.get("building:material") or tags.get("material") or "") in ("metal", "steel"):
        return True
    return diameter > 0 and height >= SLENDER_RATIO * diameter


def skip_reason(fp: Footprint) -> str | None:
    t = fp.tags
    if t.get("location") == "underground" or t.get("construction:aeroway") == "flame_trench":
        return "underground / flame trench"
    if t.get("building") in ("ruins", "collapsed", "demolished", "no"):
        return f"building={t.get('building')}"
    try:
        layer = int(t.get("layer", "0"))
    except ValueError:
        layer = 0
    if layer < 0 and "height" not in t:
        return "below ground (layer<0, no height)"
    return None


def classify(fp: Footprint, site: TangentFrame, msh: Grid | None, dem: Grid | None,
             industrial_areas, msh_is_height_above_ground: bool = False) -> BuildingSpec:
    tags = fp.tags
    outline = _site_outline(fp, site)
    flags = list(fp.notes)
    building = tags.get("building") or tags.get("building:part") or ("tank" if tags.get("man_made") else "yes")
    c_ll = fp.outline_ll.centroid
    industrial_ctx = any(a.contains(c_ll) for a in industrial_areas)

    circ = circularity(outline)
    rect = rectangularity(outline)
    frame = principal_frame(outline)
    aspect = frame.length / max(frame.width, 1e-6)
    is_tank = tags.get("man_made") in TANK_MAN_MADE
    roof_tag = (tags.get("roof:shape") or "").lower()
    n_vertices = sum(len(p.exterior.coords) - 1 for p in getattr(outline, "geoms", [outline]))
    round_footprint = circ > 0.85 and n_vertices >= 8

    if is_tank and (aspect >= 1.8 or (roof_tag == "round" and aspect >= 1.4)):
        kind = "htank"
    elif is_tank:
        kind = "vtank"
    else:
        kind = "prism"   # round non-tanks may still become steel cylinders, once their height is known
    diameter = (2.0 * math.sqrt(outline.area / math.pi)) if round_footprint else frame.width

    # Lidar statistics.
    ndsm_stats, ground, ground_min = None, None, None
    if dem:
        lat, lon = sample_points(outline, site, erode=0.0)
        g = dem.sample_lonlat(lon, lat)
        g = g[np.isfinite(g)]
        if g.size:
            ground, ground_min = float(np.median(g)), float(np.min(g))
    if msh and (dem or msh_is_height_above_ground):
        lat, lon = sample_points(outline, site)
        top = msh.sample_lonlat(lon, lat)
        if msh_is_height_above_ground:
            nd = top
        else:
            base = dem.sample_lonlat(lon, lat)
            nd = top - base
        ndsm_stats = H.ndsm_height(nd, tower_like=tags.get("man_made") == "tower")
        if ndsm_stats is None:
            flags.append("no lidar samples inside the footprint")

    hd = H.decide_height(tags, ndsm_stats, industrial_ctx, diameter=diameter,
                         tower_like=tags.get("man_made") == "tower", area_m2=float(outline.area))
    flags += hd.flags
    height, min_h = hd.height, hd.min_height
    if kind == "prism" and round_footprint and is_steel_cylinder(tags, height - min_h, diameter):
        kind = "vtank"
    if fp.height_cap is not None and fp.height_cap < height and fp.height_cap > min_h + 1.0:
        # Floating building:parts sit on this outline (Tower 2's crown): stop beneath them so
        # the two do not overlap and z-fight.
        flags.append(f"height {height:.1f} m capped at {fp.height_cap:.1f} m, under its building:part(s)")
        height = fp.height_cap

    if building in CANOPY_CLASSES and hd.min_height == 0.0:
        # Open-sided roof: a slab at the top with nothing under it.
        min_h = max(0.0, height - CANOPY_THICKNESS_M)

    # Roof shape.
    roof, rh = "flat", 0.0
    if kind == "prism":
        if roof_tag in PITCHED:
            if rect >= 0.8:
                roof = "gabled"
                if roof_tag != "gabled":
                    flags.append(f"roof:shape={roof_tag} built as gabled")
            else:
                flags.append(f"roof:shape={roof_tag} on a non-rectangular footprint ({rect:.2f}); built flat")
            rh = hd.roof_height if hd.roof_height is not None else min(0.23 * frame.width, 0.45 * (height - min_h))
        elif roof_tag == "skillion":
            roof = "skillion"
            rh = hd.roof_height if hd.roof_height is not None else min(0.1 * frame.width, 0.3 * (height - min_h))
        elif roof_tag in ("round", "dome", "onion"):
            if rect >= 0.8 and roof_tag == "round":
                roof = "barrel"
                rh = hd.roof_height if hd.roof_height is not None else min(0.5 * frame.width, 0.5 * (height - min_h))
            else:
                flags.append(f"roof:shape={roof_tag} on a non-round, non-rectangular footprint; built flat")
        elif roof_tag and roof_tag != "flat":
            flags.append(f"roof:shape={roof_tag} not supported; built flat")
    elif kind == "vtank":
        r = 0.5 * diameter
        if roof_tag in ("flat",):
            roof = "flat"
        elif roof_tag in ("cone", "pyramidal"):
            roof, rh = "cone", hd.roof_height if hd.roof_height is not None else 0.25 * r
        elif roof_tag in ("dome", "round", "onion") or is_tank:
            default = 0.6 * r if roof_tag == "dome" else 0.15 * r
            roof, rh = "dome", hd.roof_height if hd.roof_height is not None else default
        rh = min(rh, 0.5 * (height - min_h))
    else:
        roof = "round"

    if kind != "prism":
        band = uvl.TANK
    elif building == "bunker" or "bunker" in (tags.get("name") or "").lower():
        band = uvl.CONCRETE
    elif building in INDUSTRIAL_CLASSES or (building not in RESIDENTIAL_CLASSES and industrial_ctx):
        band = uvl.INDUSTRIAL
    else:
        band = uvl.RESIDENTIAL

    source = hd.source
    if kind == "htank" and source not in ("osm_height", "osm_levels"):
        # A lying tank is as tall as it is wide. The footprint says that better than a lidar
        # p90 over a tank row that was rebuilt after 2023 (it gave 2.6-9.2 m for identical tanks).
        if ndsm_stats is not None and source == "ndsm" and abs(ndsm_stats.height - frame.width) > 1.0:
            flags.append(f"horizontal tank: nDSM {ndsm_stats.height:.1f} m ignored for the footprint width")
        height, source = min_h + frame.width, "footprint"
    if ndsm_stats is not None and hd.source in ("osm_height", "osm_levels") and ndsm_stats.height >= H.NDSM_MIN_STRUCTURE_M:
        diff = ndsm_stats.height - height
        if abs(diff) > max(3.0, 0.3 * height):
            flags.append(f"OSM height {height:.1f} m vs nDSM {ndsm_stats.height:.1f} m")

    return BuildingSpec(
        key=fp.key, osm_type=fp.osm_type, osm_id=fp.osm_id, name=fp.name, building=building, tags=tags,
        outline_site=outline, centroid_ll=(c_ll.y, c_ll.x), area_m2=float(outline.area), kind=kind, roof=roof,
        height=height, min_height=min_h, roof_height=float(rh), roof_direction=H.parse_direction(tags.get("roof:direction")),
        band=band, height_source=source, ground_navd88=ground, ground_min_navd88=ground_min, ndsm=ndsm_stats,
        industrial_context=industrial_ctx, flags=flags)

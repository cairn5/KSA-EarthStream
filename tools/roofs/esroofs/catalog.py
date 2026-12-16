"""The building list: OSM footprints minus exclusions, with a processing priority.

Dropped before reconstruction, each with its reason:
  * excluded  - KSAStarship models it (exclusions.json, see exclusions.py)
  * skipped   - not an above-ground building: location=underground, a flame trench
                (construction:aeroway / aeroway=flame_trench), layer < 0 without a height, or
                building=ruins|collapsed|demolished|no (the same classes tools/buildings skips)
  * contained - 90 % or more of the outline lies inside another kept outline (e.g. small tanks
                mapped inside the 'Gas generators' building): the container is built, the
                contained one would only double the geometry

Priority (lower first), the order of value from the task brief:
  0  storage tanks, named hangars/high bays, anything tagged taller than 15 m or larger than 1500 m2
  1  everything within 600 m of the Mega Bays (the build site)
  2  everything else
"""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

import numpy as np
import shapely
from shapely.geometry import Point

from .exclusions import Exclusions
from .osm import Footprint, load_footprints

HANGAR_WORDS = ("mega bay", "megabay", "high bay", "gigabay", "starfactory", "payload processing", "hangar",
                "raptor nest", "inventory tent", "s20", "b12")
CONTAINED_FRACTION = 0.9


@dataclass
class Item:
    fp: Footprint
    priority: int
    excluded: str | None = None

    @property
    def key(self):
        return self.fp.key


def is_tank_tagged(fp: Footprint) -> bool:
    return fp.tags.get("man_made") in ("storage_tank", "silo") or "tank" in fp.name.lower()


def skip_reason(tags: dict) -> str | None:
    """Footprints that are not above-ground buildings (own rules, same classes as tools/buildings)."""
    if tags.get("location") in ("underground", "underwater"):
        return f"location={tags['location']}"
    if "flame_trench" in (tags.get("construction:aeroway"), tags.get("aeroway"), tags.get("man_made")):
        return "flame trench (below grade)"
    b = tags.get("building")
    if b in ("ruins", "collapsed", "demolished", "no"):
        return f"building={b}"
    try:
        layer = int(str(tags.get("layer", "0")).split(";")[0])
    except ValueError:
        layer = 0
    if layer < 0 and "height" not in tags:
        return f"below ground (layer={layer}, no height)"
    return None


def drop_contained(items: list[Item]) -> tuple[list[Item], list[tuple[Item, str]]]:
    """Drop outlines lying (almost) wholly inside another kept outline. The larger one is kept."""
    order = sorted(items, key=lambda it: -it.fp.polygon.area)
    polys = [it.fp.polygon for it in order]
    tree = shapely.STRtree(polys)
    dropped = {}
    for i, it in enumerate(order):
        if i in dropped:
            continue
        a = polys[i].area
        for j in tree.query(polys[i], predicate="intersects"):
            if j == i or j in dropped or polys[j].area < a:
                continue
            if j > i and polys[j].area == a:
                continue
            inter = polys[i].intersection(polys[j]).area
            if inter >= CONTAINED_FRACTION * a:
                big = order[j]
                dropped[i] = (f"contained: {inter / a:.0%} of it lies inside {big.key}"
                              f"{' (' + big.fp.name + ')' if big.fp.name else ''}, which is built instead "
                              f"(would double the geometry)")
                break
    kept = [it for i, it in enumerate(order) if i not in dropped]
    return kept, [(order[i], why) for i, why in dropped.items()]


def build_catalog(osm_path: Path, excl_path: Path, log=print) -> tuple[list[Item], list[Item], Exclusions, dict]:
    fps, stats = load_footprints(osm_path)
    if stats.get("broken"):
        log(f"WARNING catalog: footprints that could not be assembled: {stats['broken']} {stats.get('errors', '')}")
    excl = Exclusions.load(excl_path)
    outlines = [f for f in fps if not f.is_part]
    mega = [f.polygon.centroid for f in outlines if f.name.lower().startswith("mega bay")]
    bsite = Point(np.mean([p.x for p in mega]), np.mean([p.y for p in mega])) if mega else None
    items, excluded, skipped = [], [], []
    for f in outlines:
        why = excl.reason_for(f)
        name = f.name.lower()
        h = f.tag_height() or 0.0
        if is_tank_tagged(f) or any(w in name for w in HANGAR_WORDS) or h > 15 or f.polygon.area > 1500:
            pr = 0
        elif bsite is not None and f.polygon.centroid.distance(bsite) < 600:
            pr = 1
        else:
            pr = 2
        it = Item(f, pr, why)
        if why:
            excluded.append(it)
            continue
        sk = skip_reason(f.tags)
        if sk:
            it.excluded = sk
            skipped.append(it)
            continue
        items.append(it)
    items, contained = drop_contained(items)
    for it, why in contained:
        it.excluded = why
        skipped.append(it)
    items.sort(key=lambda it: (it.priority, -it.fp.polygon.area))
    stats.update({"footprints": len(fps), "parts_ignored": len(fps) - len(outlines), "kept": len(items),
                  "excluded": len(excluded), "skipped": len(skipped), "exclusions": excl.summary(),
                  "build_site_centre": None if bsite is None else [round(bsite.x, 1), round(bsite.y, 1)]})
    stats["skipped_items"] = [{"osm": it.key, "name": it.fp.name, "reason": it.excluded} for it in skipped]
    stats["part_ids"] = sorted(f.key for f in fps if f.is_part)
    return items, excluded, excl, stats

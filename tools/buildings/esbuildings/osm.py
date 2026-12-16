"""Footprints from an OSM API /map JSON extract (nodes, ways, relations).

Produces one Footprint per building way, building:part way and building
multipolygon relation, with its outline as a shapely polygon in latitude/longitude
(x = lon, y = lat). Projection into metres happens later, per site.
"""

from __future__ import annotations

import json
import logging
from dataclasses import dataclass, field
from pathlib import Path

from shapely.geometry import MultiPolygon, Polygon
from shapely.ops import unary_union
from shapely.validation import make_valid

log = logging.getLogger(__name__)

# man_made values that are structures with a footprint even without a building tag.
STRUCTURE_MAN_MADE = {"storage_tank", "silo", "tower", "water_tower", "chimney", "bunker_silo"}


@dataclass
class Footprint:
    osm_type: str          # "way" or "relation"
    osm_id: int
    tags: dict
    outline_ll: Polygon | MultiPolygon   # lon/lat
    is_part: bool = False                # building:part (a 3D piece of a larger building)
    notes: list[str] = field(default_factory=list)
    height_cap: float | None = None      # top limit when floating building:parts sit on this outline

    @property
    def key(self) -> str:
        return f"{self.osm_type}/{self.osm_id}"

    @property
    def name(self) -> str:
        return self.tags.get("name") or self.tags.get("ref") or ""


def is_building_like(tags: dict) -> bool:
    b = tags.get("building")
    if b and b != "no":
        return True
    p = tags.get("building:part")
    if p and p != "no":
        return True
    return tags.get("man_made") in STRUCTURE_MAN_MADE


def stitch_rings(segments: list[list[int]]) -> tuple[list[list[int]], int]:
    """Join way node lists end to end into closed rings.

    Multipolygon members may be split into several ways that meet at shared end
    nodes, in any direction. Returns the closed rings and how many segments could
    not be closed (broken or clipped relations).
    """
    pending = [list(s) for s in segments if len(s) >= 2]
    rings: list[list[int]] = []
    unclosed = 0
    while pending:
        ring = pending.pop(0)
        progress = True
        while ring[0] != ring[-1] and progress:
            progress = False
            for k, seg in enumerate(pending):
                if seg[0] == ring[-1]:
                    ring.extend(seg[1:])
                elif seg[-1] == ring[-1]:
                    ring.extend(reversed(seg[:-1]))
                elif seg[-1] == ring[0]:
                    ring[:0] = seg[:-1]
                elif seg[0] == ring[0]:
                    ring[:0] = list(reversed(seg[1:]))
                else:
                    continue
                pending.pop(k)
                progress = True
                break
        if ring[0] == ring[-1] and len(ring) >= 4:
            rings.append(ring)
        else:
            unclosed += 1
    return rings, unclosed


def _polygonal(geom) -> Polygon | MultiPolygon | None:
    """Keep only the area part of a (possibly repaired) geometry."""
    if geom.is_empty:
        return None
    if isinstance(geom, (Polygon, MultiPolygon)):
        return geom
    parts = [g for g in getattr(geom, "geoms", []) if isinstance(g, (Polygon, MultiPolygon))]
    if not parts:
        return None
    return unary_union(parts)


def _clean(geom, notes: list[str]):
    if not geom.is_valid:
        notes.append("repaired invalid outline")
        geom = make_valid(geom)
    return _polygonal(geom)


class OsmExtract:
    def __init__(self, data: dict):
        self.nodes: dict[int, tuple[float, float]] = {}
        self.ways: dict[int, dict] = {}
        self.relations: dict[int, dict] = {}
        for e in data["elements"]:
            t = e["type"]
            if t == "node":
                self.nodes[e["id"]] = (e["lon"], e["lat"])
            elif t == "way":
                self.ways[e["id"]] = e
            elif t == "relation":
                self.relations[e["id"]] = e
        self.bounds = data.get("bounds")

    @classmethod
    def load(cls, path: Path) -> "OsmExtract":
        with open(path, encoding="utf-8") as f:
            return cls(json.load(f))

    def ring_coords(self, node_ids: list[int]) -> list[tuple[float, float]] | None:
        try:
            return [self.nodes[n] for n in node_ids]
        except KeyError:
            return None   # the extract clipped this way

    def way_polygon(self, way: dict) -> Polygon | None:
        ids = way.get("nodes", [])
        if len(ids) < 4 or ids[0] != ids[-1]:
            return None
        coords = self.ring_coords(ids)
        return Polygon(coords) if coords else None

    def relation_polygon(self, rel: dict, notes: list[str]):
        outer, inner = [], []
        for m in rel.get("members", []):
            if m["type"] != "way" or m["ref"] not in self.ways:
                continue
            target = inner if m.get("role") == "inner" else outer
            target.append(self.ways[m["ref"]]["nodes"])
        outer_rings, bad_o = stitch_rings(outer)
        inner_rings, bad_i = stitch_rings(inner)
        if bad_o or bad_i:
            notes.append(f"{bad_o + bad_i} unclosed member ring(s) dropped")
        shells = [Polygon(c) for r in outer_rings if (c := self.ring_coords(r))]
        holes = [Polygon(c) for r in inner_rings if (c := self.ring_coords(r))]
        if not shells:
            return None
        geom = unary_union([s if s.is_valid else make_valid(s) for s in shells])
        if holes:
            geom = geom.difference(unary_union([h if h.is_valid else make_valid(h) for h in holes]))
        return geom

    def footprints(self) -> tuple[list[Footprint], dict]:
        """All building-like footprints, plus counters for the report."""
        stats = {"ways": 0, "relations": 0, "skipped_open_or_clipped": 0, "skipped_empty": 0,
                 "relation_members_tagged_separately": 0}
        out: list[Footprint] = []

        # Building relations first, so we know which of their member ways they own.
        owned_ways: set[int] = set()
        for rel in self.relations.values():
            tags = rel.get("tags", {})
            if tags.get("type") not in ("multipolygon", "building") or not is_building_like(tags):
                continue
            notes: list[str] = []
            members_with_own_tags = [m["ref"] for m in rel.get("members", [])
                                     if m["type"] == "way" and m["ref"] in self.ways
                                     and is_building_like(self.ways[m["ref"]].get("tags", {}))]
            if members_with_own_tags:
                # A member that is itself a building is generated from the way; generating the
                # relation too would double it. Keep the relation only for untagged members.
                stats["relation_members_tagged_separately"] += len(members_with_own_tags)
            geom = self.relation_polygon(rel, notes)
            if geom is None:
                stats["skipped_open_or_clipped"] += 1
                continue
            for mid in members_with_own_tags:
                wp = self.way_polygon(self.ways[mid])
                if wp is not None:
                    geom = geom.difference(wp if wp.is_valid else make_valid(wp))
            geom = _clean(geom, notes)
            if geom is None or geom.area <= 0:
                stats["skipped_empty"] += 1
                continue
            for m in rel.get("members", []):
                if m["type"] == "way":
                    owned_ways.add(m["ref"])
            out.append(Footprint("relation", rel["id"], tags, geom,
                                 is_part="building:part" in tags and "building" not in tags, notes=notes))
            stats["relations"] += 1

        for way in self.ways.values():
            tags = way.get("tags", {})
            if not is_building_like(tags):
                continue
            # Some mappers put type=multipolygon on a plain closed way (e.g. Starhopper); that is
            # still a simple outline, so it is not skipped here.
            notes: list[str] = []
            poly = self.way_polygon(way)
            if poly is None:
                stats["skipped_open_or_clipped"] += 1
                continue
            geom = _clean(poly, notes)
            if geom is None or geom.area <= 0:
                stats["skipped_empty"] += 1
                continue
            out.append(Footprint("way", way["id"], tags, geom,
                                 is_part="building:part" in tags and "building" not in tags, notes=notes))
            stats["ways"] += 1
        stats["owned_member_ways"] = len(owned_ways)
        return out, stats

    def landuse_polygons(self, values: set[str]) -> list[Polygon | MultiPolygon]:
        """landuse areas (ways and multipolygons) whose value is in `values`, in lon/lat."""
        polys = []
        for way in self.ways.values():
            if way.get("tags", {}).get("landuse") in values:
                p = self.way_polygon(way)
                if p is not None:
                    polys.append(p if p.is_valid else make_valid(p))
        for rel in self.relations.values():
            tags = rel.get("tags", {})
            if tags.get("type") == "multipolygon" and tags.get("landuse") in values:
                g = self.relation_polygon(rel, [])
                if g is not None:
                    polys.append(g)
        return polys

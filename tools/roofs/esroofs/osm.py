"""Building footprints from an OSM API /map JSON extract, as polygons in the working CRS."""

from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np
from shapely.geometry import MultiPolygon, Polygon
from shapely.ops import polygonize, unary_union
from shapely.validation import make_valid

from .geo import lonlat_to_utm


@dataclass
class Footprint:
    osm_type: str
    osm_id: int
    tags: dict
    polygon: Polygon | MultiPolygon          # EPSG:6343 metres
    is_part: bool = False
    extra: dict = field(default_factory=dict)

    @property
    def key(self) -> str:
        return f"{self.osm_type}/{self.osm_id}"

    @property
    def name(self) -> str:
        return self.tags.get("name", "")

    def tag_height(self) -> float | None:
        return parse_metres(self.tags.get("height"))


def parse_metres(text) -> float | None:
    if text is None:
        return None
    m = re.match(r"^\s*([0-9]+(?:\.[0-9]+)?)\s*(m|ft|')?\s*$", str(text))
    if not m:
        return None
    v = float(m.group(1))
    if m.group(2) in ("ft", "'"):
        v *= 0.3048
    return v


def _is_building(tags: dict) -> bool:
    if not tags:
        return False
    if tags.get("building", "no") != "no" or tags.get("man_made") in ("storage_tank", "silo", "tower"):
        return True
    return tags.get("building:part", "no") != "no"


def _ring(coords):
    if len(coords) < 4 or coords[0] != coords[-1]:
        return None
    p = Polygon(coords)
    return p if p.area > 0 else None


def _valid(geom):
    if not geom.is_valid:
        geom = make_valid(geom)
    polys = [g for g in getattr(geom, "geoms", [geom]) if isinstance(g, Polygon) and g.area > 0.5]
    if not polys:
        return None
    return polys[0] if len(polys) == 1 else MultiPolygon(polys)


def relation_rings(members):
    """Polygons from multipolygon member ways [(coords, closed)].

    A closed way is a ring on its own (two closed outers may touch: they are never merged as lines).
    Open ways are noded together (unary_union) before polygonising, so ways that meet at shared
    nodes, or cross, still close up. Returns (polygons, number of closed rings that gave a polygon).
    """
    from shapely.geometry import LineString
    polys, n_closed, lines = [], 0, []
    for c, closed in members:
        if closed:
            p = _ring(c)
            if p is not None:
                p = _valid(p)
            if p is not None:
                polys.extend(getattr(p, "geoms", [p]))
                n_closed += 1
        elif len(c) >= 2:
            lines.append(LineString(c))
    if lines:
        noded = unary_union(lines)
        polys.extend(p for p in polygonize(noded) if p.area > 0)
    return polys, n_closed


def load_footprints(path: Path) -> tuple[list[Footprint], dict]:
    data = json.loads(Path(path).read_text(encoding="utf-8"))
    nodes = {}
    ways = {}
    rels = []
    for el in data["elements"]:
        t = el["type"]
        if t == "node":
            nodes[el["id"]] = (el["lon"], el["lat"])
        elif t == "way":
            ways[el["id"]] = el
        elif t == "relation":
            rels.append(el)
    ids = np.array(list(nodes.keys()), dtype=np.int64)
    ll = np.array(list(nodes.values()), dtype=np.float64)
    e, n = lonlat_to_utm(ll[:, 0], ll[:, 1])
    utm = {int(i): (float(a), float(b)) for i, a, b in zip(ids, e, n)}

    def way_coords(w):
        try:
            return [utm[nid] for nid in w["nodes"]]
        except KeyError:
            return None

    out: list[Footprint] = []
    stats = {"ways": 0, "relations": 0, "broken": []}
    for w in ways.values():
        tags = w.get("tags", {})
        if not _is_building(tags):
            continue
        c = way_coords(w)
        poly = _ring(c) if c else None
        if poly is None:
            stats["broken"].append(f"way/{w['id']}")
            continue
        poly = _valid(poly)
        if poly is None:
            stats["broken"].append(f"way/{w['id']}")
            continue
        out.append(Footprint("way", w["id"], tags, poly, is_part="building:part" in tags and "building" not in tags))
        stats["ways"] += 1
    for r in rels:
        tags = r.get("tags", {})
        if tags.get("type") not in ("multipolygon", "building") or not _is_building(tags):
            continue
        outer, inner = [], []
        for m in r.get("members", []):
            if m["type"] != "way" or m["ref"] not in ways:
                continue
            w = ways[m["ref"]]
            c = way_coords(w)
            if not c:
                continue
            (inner if m.get("role") == "inner" else outer).append((c, w["nodes"][0] == w["nodes"][-1]))
        try:
            o, o_closed = relation_rings(outer)
            i, _ = relation_rings(inner)
        except Exception as e:
            stats["broken"].append(f"relation/{r['id']}")
            stats.setdefault("errors", []).append(f"relation/{r['id']}: {type(e).__name__}: {e}")
            continue
        geom = unary_union(o) if o else None
        if geom is not None and i:
            geom = geom.difference(unary_union(i))
        geom = _valid(geom) if geom is not None and not geom.is_empty else None
        if geom is None:
            if o_closed:
                # closed, valid member rings must give an area: anything else is a bug here, not bad data
                raise ValueError(f"relation/{r['id']} ({tags.get('name', '')}): {o_closed} closed outer ring(s) "
                                 f"produced no polygon")
            stats["broken"].append(f"relation/{r['id']}")
            continue
        out.append(Footprint("relation", r["id"], tags, geom, is_part="building:part" in tags and "building" not in tags))
        stats["relations"] += 1
    return out, stats


def landuse_polygons(path: Path, values=("industrial", "construction", "military")):
    """Landuse areas, for the residential/industrial hint used in wall texture bands."""
    data = json.loads(Path(path).read_text(encoding="utf-8"))
    nodes = {el["id"]: (el["lon"], el["lat"]) for el in data["elements"] if el["type"] == "node"}
    polys = []
    for el in data["elements"]:
        if el["type"] == "way" and el.get("tags", {}).get("landuse") in values:
            try:
                ll = np.array([nodes[i] for i in el["nodes"]])
            except KeyError:
                continue
            if len(ll) >= 4 and el["nodes"][0] == el["nodes"][-1]:
                e, n = lonlat_to_utm(ll[:, 0], ll[:, 1])
                p = Polygon(np.c_[e, n])
                if p.is_valid and p.area > 0:
                    polys.append(p)
    return unary_union(polys) if polys else None

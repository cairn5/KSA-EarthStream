"""Exclusion list: OSM objects that KSAStarship (or anything else) already models.

exclusions.json holds explicit OSM ids, each with its reason, plus zone polygons
(lat/lon) that also catch objects mapped after the list was written. A footprint
is dropped when its id is listed, or when a zone whose filter it matches contains
its centroid or more than half its area.

Every id entry names the zone or group that put it on the list. A zone's or group's
"active" flag switches its id entries too, so turning the tank-farm zone off really
brings the tanks back (the ids would otherwise keep excluding them). Groups are
switchable id lists with no polygon, e.g. the display vehicles.
"""

from __future__ import annotations

import json
import re
from dataclasses import dataclass
from pathlib import Path

from shapely.geometry import Polygon

from .osm import Footprint


_VEHICLE_TEXT = re.compile(r"\b(?:Ship|Booster|Starship|Super Heavy)\s+\d+|\bprototype\b", re.I)


def is_display_vehicle(tags: dict) -> bool:
    """A retired rocket or rocket section on display (Rocket Garden), which OSM maps as a building.

    Recognised by historic=monument|memorial, building=rocket, or a description naming a
    numbered Ship/Booster or a prototype ("HLS Nosecone" is the S22 nosecone).
    """
    if tags.get("historic") in ("monument", "memorial") or tags.get("building") == "rocket":
        return True
    return bool(_VEHICLE_TEXT.search(tags.get("description") or ""))


@dataclass
class Zone:
    name: str
    reason: str
    match: str              # "any" | "tanks_and_vaporizers"
    polygon_ll: Polygon     # lon/lat
    active: bool = True

    def matches(self, fp: Footprint) -> bool:
        if not self.active:
            return False
        if self.match == "any":
            return True
        if self.match == "tanks_and_vaporizers":
            t = fp.tags
            return t.get("man_made") == "storage_tank" or "vaporizer" in (t.get("name") or "").lower()
        raise ValueError(f"unknown zone match '{self.match}'")


class ExclusionList:
    def __init__(self, data: dict):
        self.data = data
        switches = {z["name"]: z.get("active", True) for z in data.get("zones", []) + data.get("groups", [])}
        self.ids: dict[str, dict] = {}
        for e in data.get("osm", []):
            owner = e.get("zone") or e.get("group")
            if e.get("active", True) and switches.get(owner, True):
                self.ids[f"{e['type']}/{e['id']}"] = e
        self.zones = [Zone(z["name"], z["reason"], z.get("match", "any"),
                           Polygon([(lon, lat) for lat, lon in z["polygon"]]), z.get("active", True))
                      for z in data.get("zones", [])]

    @classmethod
    def load(cls, path: Path) -> "ExclusionList":
        with open(path, encoding="utf-8") as f:
            return cls(json.load(f))

    def reason_for(self, fp: Footprint) -> str | None:
        e = self.ids.get(fp.key)
        if e:
            return f"id: {e['reason']}"
        c = fp.outline_ll.centroid
        for z in self.zones:
            if not z.matches(fp):
                continue
            if z.polygon_ll.contains(c):
                return f"zone {z.name}: {z.reason}"
            inter = z.polygon_ll.intersection(fp.outline_ll).area
            if fp.outline_ll.area > 0 and inter / fp.outline_ll.area > 0.5:
                return f"zone {z.name}: {z.reason}"
        return None

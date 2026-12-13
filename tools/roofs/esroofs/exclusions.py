"""Reads tools/buildings/exclusions.json (read-only): structures KSAStarship already models.

A footprint is excluded when its OSM id is listed under an *active* owner, or when an active
zone whose 'match' filter it passes contains its centroid or more than half of its area.

Switches (as the file's own notes describe them): every osm[] entry names the zone or group
that put it on the list; a zone or group with "active": false switches its id entries off too,
and an entry can carry its own "active": false. So an inactive group (e.g. display_vehicles)
excludes nothing, and turning the tank-farm zone off brings its tanks back.

Built-in fallback zones (Tower 1, Pad A slab around the 'Starbase OLM A' landmark) are used only
when the file is missing.
"""

from __future__ import annotations

import json
from pathlib import Path

import numpy as np
from shapely.geometry import Point, Polygon

from .geo import Tangent, lonlat_to_utm

LANDMARK = {"key": "Starbase OLM A", "lat": 25.996143841726674, "lon": -97.15441574026951}


class Exclusions:
    def __init__(self, data: dict | None, source: str):
        self.source = source
        self.data = data or {}
        self.landmark = self.data.get("landmark", LANDMARK)
        owners = {}
        for z in self.data.get("zones", []) + self.data.get("groups", []):
            owners[z["name"]] = bool(z.get("active", True))
        self.owner_active = owners
        self.ids = {}
        self.ids_inactive = {}
        for o in self.data.get("osm", []):
            owner = o.get("zone") or o.get("group")
            on = bool(o.get("active", True)) and owners.get(owner, True)
            key = f"{o['type']}/{o['id']}"
            label = f"{owner or 'listed'}: {o.get('reason', '')}"
            (self.ids if on else self.ids_inactive)[key] = label
        self.zones = []
        for z in self.data.get("zones", []):
            if not z.get("active", True):
                continue
            ll = np.array(z["polygon"], float)
            e, n = lonlat_to_utm(ll[:, 1], ll[:, 0])
            self.zones.append((z["name"], z.get("match", "any"), Polygon(np.c_[e, n]).buffer(0), z.get("reason", "")))
        if data is None:
            self._fallback()

    def _fallback(self):
        site = Tangent(self.landmark["lat"], self.landmark["lon"])

        def box(e0, n0, e1, n1):
            lat, lon = site.latlon_of(np.array([e0, e1, e1, e0]), np.array([n0, n0, n1, n1]))
            e, n = lonlat_to_utm(lon, lat)
            return Polygon(np.c_[e, n])
        self.zones = [("tower_1", "any", box(-46, -14, -18, 14), "built-in: KSAStarship Tower 1"),
                      ("pad_a_base", "any", box(-68, -43, 58, 43), "built-in: KSAStarship Pad A slab")]
        self.source += " (built-in fallback zones)"

    @classmethod
    def load(cls, path: Path | None):
        if path and Path(path).exists():
            return cls(json.loads(Path(path).read_text(encoding="utf-8")), str(path))
        return cls(None, "none")

    def summary(self) -> dict:
        return {"source": self.source, "owners": self.owner_active, "active_ids": len(self.ids),
                "inactive_ids": sorted(self.ids_inactive), "zones": [z[0] for z in self.zones]}

    @staticmethod
    def _passes(match: str, fp) -> bool:
        if match == "any":
            return True
        if match == "tanks_and_vaporizers":
            t = fp.tags
            return t.get("man_made") == "storage_tank" or "vaporizer" in t.get("name", "").lower()
        return True

    def reason_for(self, fp) -> str | None:
        if fp.key in self.ids:
            return self.ids[fp.key]
        poly = fp.polygon
        c = poly.centroid
        for name, match, zp, why in self.zones:
            if not self._passes(match, fp):
                continue
            if zp.contains(Point(c.x, c.y)) or zp.intersection(poly).area > 0.5 * poly.area:
                return f"{name}: {why}"
        return None

"""Reading the saved OSM /map extract (JSON) for named features and their outlines.

Only the local file is read; nothing here touches the network.
"""
from __future__ import annotations

import json

import numpy as np


class OsmExtract:
    def __init__(self, path: str):
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        self.nodes = {}
        self.ways = {}
        self.relations = {}
        for e in data["elements"]:
            if e["type"] == "node":
                self.nodes[e["id"]] = e
            elif e["type"] == "way":
                self.ways[e["id"]] = e
            elif e["type"] == "relation":
                self.relations[e["id"]] = e

    def way_latlon(self, way_id: int) -> np.ndarray:
        """(N, 2) array of (lat, lon) along a way; nodes missing from the extract are skipped."""
        w = self.ways[way_id]
        pts = [(self.nodes[n]["lat"], self.nodes[n]["lon"]) for n in w["nodes"] if n in self.nodes]
        return np.asarray(pts, np.float64)

    def feature_latlon(self, kind: str, osm_id: int) -> np.ndarray:
        """All vertices of a node, way or (outer members of a) relation, as (N, 2) lat/lon."""
        if kind == "node":
            n = self.nodes[osm_id]
            return np.asarray([[n["lat"], n["lon"]]])
        if kind == "way":
            return self.way_latlon(osm_id)
        rel = self.relations[osm_id]
        parts = [self.way_latlon(m["ref"]) for m in rel["members"]
                 if m["type"] == "way" and m.get("role", "outer") in ("outer", "") and m["ref"] in self.ways]
        return np.concatenate(parts) if parts else np.zeros((0, 2))

    def way_centroid(self, way_id: int) -> tuple[float, float]:
        """Area centroid of a closed way (shoelace in a local frame), else the vertex mean."""
        pts = self.way_latlon(way_id)
        w = self.ways[way_id]
        if len(pts) >= 4 and w["nodes"][0] == w["nodes"][-1]:
            lat0, lon0 = pts[:, 0].mean(), pts[:, 1].mean()
            k = np.cos(np.radians(lat0))
            x, y = (pts[:, 1] - lon0) * k, pts[:, 0] - lat0
            cr = x[:-1] * y[1:] - x[1:] * y[:-1]
            a = cr.sum() / 2
            if abs(a) > 1e-14:
                cx = ((x[:-1] + x[1:]) * cr).sum() / (6 * a)
                cy = ((y[:-1] + y[1:]) * cr).sum() / (6 * a)
                return float(lat0 + cy), float(lon0 + cx / k)
        return float(pts[:, 0].mean()), float(pts[:, 1].mean())

    def find_by_name(self, name: str):
        """[(kind, id)] of elements whose name tag equals `name`."""
        out = []
        for kind, table in (("node", self.nodes), ("way", self.ways), ("relation", self.relations)):
            for i, e in table.items():
                if e.get("tags", {}).get("name") == name:
                    out.append((kind, i))
        return out

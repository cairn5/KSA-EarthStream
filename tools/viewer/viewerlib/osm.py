"""Turn the saved OSM /map JSON extract into a small GeoJSON of footprints and context lines."""

import json

# man_made values that are physical structures worth outlining (lines like pipelines are not).
STRUCTURES = {"tower", "gantry", "silo", "water_tower", "chimney", "mast", "crane", "storage_tank",
              "lighthouse", "bunker_silo", "works"}

CATEGORY_STYLE = {
    "launchpad": "#ff4040",
    "building": "#ffb000",
    "tank": "#40e0ff",
    "structure": "#ff70ff",
    "water": "#3080ff",
    "coastline": "#00ffff",
}


def categorise(tags):
    """Viewer category for an element, or None if it is not drawn."""
    if tags.get("aeroway") == "launchpad":
        return "launchpad"
    if tags.get("man_made") == "storage_tank":
        return "tank"
    if "building" in tags or "building:part" in tags:
        return "building"
    if tags.get("man_made") in STRUCTURES or tags.get("power") == "generator":
        return "structure"
    if tags.get("natural") == "coastline":
        return "coastline"
    if tags.get("natural") == "water":
        return "water"
    return None


def stitch_rings(ways):
    """Join way node-id lists end to end into closed rings; unclosable pieces are dropped."""
    pending = [list(w) for w in ways if len(w) >= 2]
    rings = []
    while pending:
        ring = pending.pop(0)
        while ring[0] != ring[-1]:
            for i, w in enumerate(pending):
                if w[0] == ring[-1]:
                    ring += w[1:]
                elif w[-1] == ring[-1]:
                    ring += w[::-1][1:]
                else:
                    continue
                pending.pop(i)
                break
            else:
                break   # no continuation found
        if ring[0] == ring[-1] and len(ring) >= 4:
            rings.append(ring)
    return rings


def point_in_ring(pt, ring):
    """Even-odd ray cast; ring is a list of [lon, lat]."""
    x, y = pt
    inside = False
    for (x0, y0), (x1, y1) in zip(ring, ring[1:] + ring[:1]):
        if (y0 > y) != (y1 > y) and x < x0 + (y - y0) * (x1 - x0) / (y1 - y0):
            inside = not inside
    return inside


def to_geojson(osm):
    """FeatureCollection with a `category` property on every feature."""
    nodes, ways, feats = {}, {}, []
    for e in osm.get("elements", []):
        if e["type"] == "node":
            nodes[e["id"]] = (e["lon"], e["lat"])
        elif e["type"] == "way":
            ways[e["id"]] = e

    def coords(ids):
        return [list(nodes[i]) for i in ids if i in nodes]

    def feature(geom, el, cat):
        tags = el.get("tags", {})
        return {"type": "Feature", "geometry": geom,
                "properties": {"id": f"{el['type']}/{el['id']}", "category": cat, "tags": tags,
                               "name": tags.get("name") or tags.get("ref") or ""}}

    for w in ways.values():
        cat = categorise(w.get("tags", {}))
        if cat is None:
            continue
        ids = w.get("nodes", [])
        closed = len(ids) >= 4 and ids[0] == ids[-1]
        if closed and cat != "coastline":
            feats.append(feature({"type": "Polygon", "coordinates": [coords(ids)]}, w, cat))
        else:
            feats.append(feature({"type": "LineString", "coordinates": coords(ids)}, w, cat))

    for r in (e for e in osm.get("elements", []) if e["type"] == "relation"):
        tags = r.get("tags", {})
        cat = categorise(tags)
        if cat is None or tags.get("type") != "multipolygon":
            continue
        members = [m for m in r.get("members", []) if m["type"] == "way" and m["ref"] in ways]
        outer = stitch_rings(ways[m["ref"]]["nodes"] for m in members if m.get("role") != "inner")
        inner = stitch_rings(ways[m["ref"]]["nodes"] for m in members if m.get("role") == "inner")
        if not outer:
            continue
        polys = [[coords(o)] for o in outer]
        for ring in inner:
            hole = coords(ring)
            # Each hole belongs to the outer ring that contains its first vertex.
            for poly in polys:
                if hole and point_in_ring(hole[0], poly[0]):
                    poly.append(hole)
                    break
        geom = {"type": "Polygon", "coordinates": polys[0]} if len(polys) == 1 \
            else {"type": "MultiPolygon", "coordinates": polys}
        feats.append(feature(geom, r, cat))
    return {"type": "FeatureCollection", "features": feats,
            "properties": {"attribution": osm.get("copyright", "OpenStreetMap contributors, ODbL")}}


def load(path):
    with open(path, encoding="utf-8") as f:
        return to_geojson(json.load(f))

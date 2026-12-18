"""Write exclusions.json: Starbase objects KSAStarship already models, so OSM must not double them.

Reads (never writes) the game's Astronomicals.xml for the Pad A landmark, KSAStarship's
launch-site, pad-asset and vehicle files for what stands there and where, and the OSM
extract to resolve which OSM objects fall inside. Run it again when KSAStarship's site
layout changes; the committed exclusions.json is what the generator uses.

    python make_exclusions.py [--osm ...] [--starship <KSAStarship checkout>]
"""

from __future__ import annotations

import argparse
import itertools
import json
import math
import os
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from esbuildings.exclusions import ExclusionList, is_display_vehicle  # noqa: E402
from esbuildings.geo import TangentFrame  # noqa: E402
from esbuildings.osm import OsmExtract  # noqa: E402
from esbuildings.paths import DATA  # noqa: E402

HERE = Path(__file__).resolve().parent
LANDMARK = "Starbase OLM A"
TANK_FARM_WAY = 1002874668   # landuse=industrial "SpaceX Orbital Launch Pad Tank Farm"
TOWER_RADIUS_M = 15.0        # Tower 1's 18 m square base plus a margin
MOUNT_RADIUS_M = 15.0
BASE_MARGIN_M = 3.0


def landmark_latlon(astronomicals: Path, key: str) -> tuple[float, float]:
    text = astronomicals.read_text(encoding="utf-8")
    m = re.search(r'<Landmark Key="%s"[^>]*>\s*<Latitude Degrees="([-\d.]+)"\s*/>\s*<Longitude Degrees="([-\d.]+)"'
                  % re.escape(key), text)
    if not m:
        raise SystemExit(f"landmark '{key}' not found in {astronomicals}")
    return float(m.group(1)), float(m.group(2))


def _xyz(el, default=0.0):
    return np.array([float(el.get(a, default)) if el is not None else default for a in ("X", "Y", "Z")])


def _rot(axis: int, a: float) -> np.ndarray:
    c, s = math.cos(a), math.sin(a)
    i, j = [(1, 2), (2, 0), (0, 1)][axis]
    r = np.eye(3)
    r[i, i], r[i, j], r[j, i], r[j, j] = c, -s, s, c
    return r


def box_half_extents(lengths: np.ndarray, euler: np.ndarray) -> np.ndarray:
    """Axis-aligned half extents of a rotated box. The Euler order is not documented in
    the XML, so every order is tried and the envelope kept (they agree for the 90/180
    degree rotations used at Starbase)."""
    best = np.zeros(3)
    for order in itertools.permutations(range(3)):
        r = np.eye(3)
        for ax in order:
            r = _rot(ax, euler[ax]) @ r
        best = np.maximum(best, np.abs(r) @ (0.5 * lengths))
    return best


def pad_base_rect(pad_assets: Path, static_object: str):
    """Footprint of the pad slab collider in the landmark's Asmb frame (+X up, +Y east, +Z north)."""
    root = ET.parse(pad_assets).getroot()
    so = root.find(f".//StaticObject[@Id='{static_object}']")
    if so is None:
        raise SystemExit(f"{static_object} not in {pad_assets}")
    boxes = so.findall(".//Colliders/Box")
    # The slab is the widest box; the others are floodlight masts.
    best = None
    for b in boxes:
        lengths = np.array([float(b.find(f"Length{a}").get("M")) for a in "XYZ"])
        he = box_half_extents(lengths, _xyz(b.find("Collider2Asmb")))
        centre = _xyz(b.find("LocationAsmb"))
        if best is None or he[1] * he[2] > best[1][1] * best[1][2]:
            best = (centre, he, b.get("Key"))
    return best


def tower_offset(vehicle: Path, part: str) -> np.ndarray:
    root = ET.parse(vehicle).getroot()
    pr = root.find(f".//PartRef[@InstanceOf='{part}']")
    if pr is None:
        raise SystemExit(f"{part} not in {vehicle}")
    return _xyz(pr.find("Transform/Position"))


def circle_ll(frame: TangentFrame, east: float, north: float, radius: float, n: int = 24):
    a = np.linspace(0, 2 * math.pi, n, endpoint=False)
    lat, lon = frame.unproject_en(east + radius * np.cos(a), north + radius * np.sin(a))
    return [[round(float(x), 8), round(float(y), 8)] for x, y in zip(lat, lon)]


def rect_ll(frame: TangentFrame, e0, e1, n0, n1):
    lat, lon = frame.unproject_en(np.array([e0, e1, e1, e0]), np.array([n0, n0, n1, n1]))
    return [[round(float(x), 8), round(float(y), 8)] for x, y in zip(lat, lon)]


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--osm", type=Path, default=DATA / "raw/osm/starbase_osm_map_20261212.json")
    ap.add_argument("--starship", type=Path, default=Path(os.environ.get("KSA_STARSHIP") or Path.home() / "Code" / "KSAStarship"),
                    help="the KSAStarship checkout (KSA_STARSHIP, default ~/Code/KSAStarship)")
    ap.add_argument("--game", type=Path, default=Path(r"C:\Program Files\Ahwoo\Games\Kitten Space Agency"))
    ap.add_argument("--out", type=Path, default=HERE / "exclusions.json")
    ap.add_argument("--tank-farm", choices=["on", "off"], default="on",
                    help="exclude the Pad A tank farm (plan D8). KSAStarship does not model it yet; see notes")
    ap.add_argument("--display-vehicles", choices=["on", "off"], default="off",
                    help="exclude the retired rockets on display (B12, S20, Starhopper, HLS nosecone). Off: they "
                         "are generated as static steel cylinders; the entries are listed either way")
    args = ap.parse_args(argv)

    astro = args.game / "Content" / "Core" / "Astronomicals.xml"
    site_xml = args.starship / "mod" / "KSAStarbaseLaunchSite.xml"
    pad_xml = args.starship / "mod" / "KSAStarbasePadAssets.xml"
    towers_toml = args.starship / "mod" / "KSAStarbaseTowers.toml"
    vehicle_xml = args.starship / "vehicles" / "starbase" / "vehicle.xml"

    lat0, lon0 = landmark_latlon(astro, LANDMARK)
    frame = TangentFrame(lat0, lon0)
    site_text = site_xml.read_text(encoding="utf-8")
    m = re.search(r'<Landmark Key="%s"[^>]*>\s*<StaticObject Ref="([^"]+)"' % re.escape(LANDMARK), site_text)
    base_object = m.group(1) if m else "KSAStarbasePad_Prefab_BaseA"
    centre, he, box_key = pad_base_rect(pad_xml, base_object)
    towers = towers_toml.read_text(encoding="utf-8")
    tower_part = re.search(r'\[\[tower\]\]\s*part = "([^"]+)"', towers).group(1)
    mount_part = re.search(r'\[\[site\]\]\s*part = "([^"]+)"', towers).group(1)
    toff = tower_offset(vehicle_xml, tower_part)
    # The mount's axis sits on the landmark (KSAStarbase.dll SEAT TOWER); the vehicle frame's
    # +Y is east and +Z north, like the landmark's Asmb frame. Checked below against OSM.
    tower_en = (float(toff[1]), float(toff[2]))

    osm = OsmExtract.load(args.osm)
    farm = osm.ways.get(TANK_FARM_WAY)
    if farm is None:
        raise SystemExit(f"tank farm way {TANK_FARM_WAY} not in the OSM extract")
    farm_poly = [[round(osm.nodes[n][1], 8), round(osm.nodes[n][0], 8)] for n in farm["nodes"][:-1]]

    e0, e1 = centre[1] - he[1] - BASE_MARGIN_M, centre[1] + he[1] + BASE_MARGIN_M
    n0, n1 = centre[2] - he[2] - BASE_MARGIN_M, centre[2] + he[2] + BASE_MARGIN_M
    # Most specific first: an object is attributed to the first zone that catches it.
    zones = [
        {"name": "tower_1", "match": "any",
         "reason": f"KSAStarship's {tower_part} (OLIT-1 / Tower 1) stands {tower_en[0]:+.0f} m E {tower_en[1]:+.0f} m N "
                   f"of the mount axis (vehicle.xml PartRef Position)",
         "source": f"{vehicle_xml.parent.name}/{vehicle_xml.name}, {towers_toml.name} [[tower]]",
         "polygon": circle_ll(frame, tower_en[0], tower_en[1], TOWER_RADIUS_M)},
        {"name": "olm_a_mount", "match": "any",
         "reason": f"KSAStarship's {mount_part} (OLM-A launch mount) stands with its axis on the landmark",
         "source": f"{towers_toml.name} [[site]], {vehicle_xml.parent.name}/{vehicle_xml.name}",
         "polygon": circle_ll(frame, 0.0, 0.0, MOUNT_RADIUS_M)},
        {"name": "pad_a_base", "match": "any",
         "reason": f"KSAStarship's {base_object} slab ({2 * he[1]:.0f} m E-W x {2 * he[2]:.0f} m N-S, "
                   f"centre {centre[1]:+.1f} m E {centre[2]:+.1f} m N of the landmark, collider {box_key}) "
                   f"replaces the stock pad at '{LANDMARK}'; +{BASE_MARGIN_M:.0f} m margin",
         "source": f"{pad_xml.name} + {site_xml.name}",
         "polygon": rect_ll(frame, e0, e1, n0, n1)},
        {"name": "pad_a_tank_farm", "match": "tanks_and_vaporizers", "active": args.tank_farm == "on",
         "reason": "Pad A tank farm (plan D8: skip what KSAStarship models). Only storage tanks and vaporizers inside "
                   "the OSM tank-farm area are dropped; GSE buildings stay",
         "source": f"OSM way {TANK_FARM_WAY} 'SpaceX Orbital Launch Pad Tank Farm'",
         "polygon": farm_poly},
    ]
    groups = [
        {"name": "display_vehicles", "active": args.display_vehicles == "on",
         "reason": "retired Starship/Super Heavy vehicle on display, mapped as a building; a static copy could be "
                   "confused with (or clash visually with) KSAStarship's flyable vehicles. Oliver to decide"},
    ]
    data = {"version": 1, "generatedBy": "tools/buildings/make_exclusions.py",
            "landmark": {"key": LANDMARK, "lat": lat0, "lon": lon0, "source": "Content/Core/Astronomicals.xml"},
            "zones": zones, "groups": groups, "osm": []}
    excl = ExclusionList(data)
    footprints, _ = osm.footprints()
    osm_list = []
    for fp in footprints:
        why = excl.reason_for(fp)
        if why is None:
            continue
        zone = why.split(":")[0].replace("zone ", "")
        c = fp.outline_ll.centroid
        ce, cn = frame.project_en(c.y, c.x)
        osm_list.append({"type": fp.osm_type, "id": fp.osm_id, "name": fp.name,
                         "tags": {k: v for k, v in fp.tags.items()
                                  if k in ("building", "building:part", "man_made", "content", "height", "min_height")},
                         "zone": zone, "offsetFromLandmarkM": [round(float(ce), 1), round(float(cn), 1)],
                         "reason": next(z["reason"] for z in zones if z["name"] == zone).split(";")[0]})
    # Display vehicles by id (switchable as a group), with any building:part standing on one.
    listed = {(e["type"], e["id"]) for e in osm_list}
    shows = [fp for fp in footprints if is_display_vehicle(fp.tags)]
    for fp in footprints:
        if (fp.osm_type, fp.osm_id) in listed:
            continue
        on_show = fp.is_part and any(v.outline_ll.contains(fp.outline_ll.representative_point()) for v in shows)
        if not (is_display_vehicle(fp.tags) or on_show):
            continue
        c = fp.outline_ll.centroid
        ce, cn = frame.project_en(c.y, c.x)
        osm_list.append({"type": fp.osm_type, "id": fp.osm_id, "name": fp.name,
                         "tags": {k: v for k, v in fp.tags.items()
                                  if k in ("building", "building:part", "historic", "height", "min_height")},
                         "group": "display_vehicles", "offsetFromLandmarkM": [round(float(ce), 1), round(float(cn), 1)],
                         "reason": groups[0]["reason"].split(";")[0]})
    # Tower 1 by id as well, in case a remap moves its outline.
    tower_ids = {(e["type"], e["id"]) for e in osm_list if e.get("zone") == "tower_1"}
    data["osm"] = sorted(osm_list, key=lambda e: (e.get("zone") or e.get("group"), e["id"]))
    data["notes"] = [
        "Zones are lat/lon polygons ([lat, lon] pairs). A footprint is excluded if its OSM id is listed "
        "or if a zone whose 'match' filter it passes contains its centroid or over half its area.",
        "Each id entry names its 'zone' or 'group'; setting that zone's or group's 'active' to false also "
        "switches off its id entries.",
        "KSAStarship does not model the tank farm today (no tank parts in KSAStarbaseAssets.xml); it is excluded "
        "because plan decision D8 lists it. Set the zone's 'active' to false, or rerun with --tank-farm off, "
        "to generate those tanks instead.",
        "Group 'display_vehicles' (B12, S20, Starhopper, the HLS nosecone) is listed but inactive by default, so "
        "they are generated as static steel cylinders. Set its 'active' to true (or --display-vehicles on) to drop them.",
        "Tower 2 (Pad B / OLIT-2, OSM way 1207227015) and Pad 2 are not modelled by KSAStarship and are generated.",
    ]
    # Sanity check: the OSM Tower 1 outline should sit where KSAStarship puts its tower.
    t1 = [fp for fp in footprints if (fp.osm_type, fp.osm_id) in tower_ids and fp.tags.get("man_made") == "tower"]
    for fp in t1:
        c = fp.outline_ll.centroid
        ce, cn = frame.project_en(c.y, c.x)
        d = math.hypot(ce - tower_en[0], cn - tower_en[1])
        print(f"check: OSM {fp.key} '{fp.name}' is {d:.1f} m from KSAStarship's tower position")
        if d > 8.0:
            print("WARNING: OSM and KSAStarship disagree on Tower 1's position; check the frame assumption")
    args.out.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"wrote {args.out}: {len(zones)} zones, {len(groups)} group(s), {len(data['osm'])} OSM objects")
    for e in data["osm"]:
        print(f"  {e.get('zone') or e.get('group'):16s} {e['type']}/{e['id']} {e['name']!r} {e['tags']}")


if __name__ == "__main__":
    main()

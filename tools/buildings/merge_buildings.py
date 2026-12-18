"""Merge the LoD1 set (tools/buildings) and the LoD2 lidar roofs (tools/roofs) into one per-building set.

    D:\\KSAData\\venv\\Scripts\\python.exe tools\\buildings\\merge_buildings.py

Reads the same OSM and lidar inputs as build_buildings.py (it re-runs the LoD1 classification in memory, about a
minute) plus the tools/roofs output (read only), and writes manifest v2 (research 06 §2.4) to --out, by default
D:\\KSAData\\buildings\\starbase_merged2:

    tiles/<tile>.glb   every building whose anchor lies in the 250 m tile, one mesh per building per LOD
                       (EarthStream_SB_<osm>_L0 / _L1), KSA axes about the building's own anchor, x = 0 at its
                       own ground, foundations stretched down to the plinth
    manifest.json      format earthstream-buildings v2: tiles, buildings with anchors, footprints, terrain
                       sample points, LOD meshes, exclusions snapshot
    buildings.csv      one row per OSM id of either input, with its category and reason
    report.json        reconciled counts, triangle totals, validation

Nothing is fetched; everything is local.
"""

from __future__ import annotations

import argparse
import collections
import csv
import dataclasses
import json
import logging
import sys
import time
from pathlib import Path
from types import SimpleNamespace

import numpy as np
import shapely
from shapely.geometry import Polygon

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent / "roofs"))
import build_buildings as bb  # noqa: E402
from esbuildings import merge as M  # noqa: E402
from esbuildings.classify import BuildingSpec  # noqa: E402
from esbuildings.geo import EARTH_RADIUS_M, TangentFrame  # noqa: E402
from esbuildings.glb import read_glb_meshes, write_glb_meshes  # noqa: E402
from esbuildings.tiles import LOD0, LOD1, build_tile  # noqa: E402
from esbuildings.validate import validate_mesh  # noqa: E402
from esbuildings.paths import DATA  # noqa: E402
from esroofs.geo import Tangent, UtmToTile, utm_to_lonlat  # noqa: E402
from esroofs.mesh import Soup, trim_mesh  # noqa: E402

MERGE_VERSION = "2.0"
MATERIAL = "EarthStream_Buildings_Starbase"
log = logging.getLogger("merge")


@dataclasses.dataclass
class Built:
    key: str
    name: str
    choice: M.Choice
    kind: str
    anchor: TangentFrame
    ground_navd88: float | None
    lods: dict          # lod -> (positions, normals, uvs, triangles)
    outline_en: object  # shapely geometry about the anchor
    flags: list
    moved: dict         # lod -> vertices moved to the plinth


def load_lod2(lod2_dir: Path) -> tuple[dict[str, dict], dict[str, str]]:
    metas = {}
    for f in sorted((lod2_dir / "buildings").glob("*.json")):
        m = json.loads(f.read_text(encoding="utf-8"))
        metas[m["osm"]] = m
    manifest = json.loads((lod2_dir / "manifest.json").read_text(encoding="utf-8"))
    covered = {}
    for t in manifest.get("tiles", []):
        for c in t.get("lod1Covered", []):
            covered[c["osm"]] = c["by"]
    return metas, covered


def lod2_outline_ll(meta: dict) -> Polygon | None:
    polys = []
    for rings in meta.get("footprint_6343") or []:
        conv = []
        for ring in rings:
            r = np.asarray(ring, dtype=np.float64)
            lon, lat = utm_to_lonlat(r[:, 0], r[:, 1])
            conv.append(list(zip(np.atleast_1d(lon), np.atleast_1d(lat))))
        if conv and len(conv[0]) >= 3:
            polys.append(Polygon(conv[0], [h for h in conv[1:] if len(h) >= 3]))
    if not polys:
        return None
    return shapely.union_all(polys) if len(polys) > 1 else polys[0]


def spec_outline_ll(spec: BuildingSpec, site: TangentFrame):
    def inv(xy):
        lat, lon = site.unproject_en(xy[:, 0], xy[:, 1])
        return np.column_stack([lon, lat])
    return shapely.transform(spec.outline_site, inv)


def outline_about(outline_ll, anchor: TangentFrame):
    def fwd(xy):
        return np.column_stack(anchor.project_en(xy[:, 1], xy[:, 0]))
    return shapely.transform(outline_ll, fwd)


def recheck_exclusions(excl, keys, specs: dict, metas: dict, site: TangentFrame) -> dict[str, str]:
    """Exclusions applied again to every id of both inputs (ids and zones), whatever the generators did."""
    out = {}
    for key in keys:
        spec, meta = specs.get(key), metas.get(key)
        if spec is not None:
            tags, outline = spec.tags, spec_outline_ll(spec, site)
        elif meta is not None:
            tags = {k: meta.get(k) for k in ("building", "man_made", "name") if meta.get(k)}
            outline = lod2_outline_ll(meta)
        else:
            continue
        if outline is None or outline.is_empty:
            if key in excl.ids:
                out[key] = "id"
            continue
        why = excl.reason_for(SimpleNamespace(key=key, tags=tags, outline_ll=outline))
        if why:
            out[key] = why
    return out


def lod2_mesh(meta: dict, lod2_dir: Path):
    """LOD0 of a LoD2 building: its solid with the trim-band UVs, KSA axes about its centroid, x = 0 at its ground."""
    c = meta["centroid"]
    tr = meta["trim"]
    z = np.load(lod2_dir / "buildings" / f"{meta['osm'].replace('/', '_')}.npz")
    soup = Soup(list(z["pos"]), list(z["nrm"]), list(z["s"]), list(z["part"]), list(z["face"]))
    tm = trim_mesh(soup, tr["ground"], tr.get("eave", tr["ground"] + 3), tr["band"], tr["axis"], tr["origin"],
                   include_base=False, tank=tr.get("tank", False), roof_as_wall=tr.get("htank", False))
    tf = UtmToTile(Tangent(float(c["lat"]), float(c["lon"])), tr["ground"])
    return (tf.to_ksa(tm.positions), tf.dir_to_ksa(tm.normals, tm.positions), np.asarray(tm.uvs, float),
            np.asarray(tm.triangles, np.int64))


def lod1_mesh(spec: BuildingSpec, site: TangentFrame, anchor: TangentFrame, lod):
    """One building through the LoD1 tile builder, in its own frame (x = 0 at its own DEM ground)."""
    res = build_tile([spec], site, anchor, spec.ground_navd88, "relative", lod)
    if len(res.triangles) == 0:
        return None
    return res.positions, res.normals, res.uvs, res.triangles


def build_one(key: str, choice: M.Choice, spec: BuildingSpec | None, meta: dict | None, site: TangentFrame,
              lod2_dir: Path, plinth: float) -> Built:
    flags = []
    if choice.category == M.CAT_LOD2:
        c = meta["centroid"]
        anchor = TangentFrame(float(c["lat"]), float(c["lon"]))
        ground = float(meta["trim"]["ground"])
        lods = {0: lod2_mesh(meta, lod2_dir)}
        far = None
        if spec is not None:
            h = M.far_height(meta, ground)
            if h is not None and h > 0.5:
                if spec.kind == "prism":
                    far_spec = dataclasses.replace(spec, height=max(h, spec.min_height + 0.5), roof="flat", roof_height=0.0, ground_navd88=ground,
                                                   ground_min_navd88=min(ground, spec.ground_min_navd88 or ground))
                else:
                    far_spec = dataclasses.replace(spec, height=max(h, spec.min_height + 0.5), ground_navd88=ground,
                                                   ground_min_navd88=min(ground, spec.ground_min_navd88 or ground))
                far = lod1_mesh(far_spec, site, anchor, LOD1)
        else:
            flags.append("no LoD1 shape: far LOD is the LoD2 mesh")
            far = lods[0]
        if far is not None:
            lods[1] = far
        if meta.get("hybrid"):
            flags.append("hybrid")
        if meta.get("fallback"):
            flags.append("lod2 stand-in")
        name = meta.get("name") or (spec.name if spec else "")
        kind = f"lod2/{meta.get('kind')}/{meta.get('roof_type')}"
        outline = lod2_outline_ll(meta)
    else:
        if spec.path is not None:
            from esbuildings.industrial import pipe_anchor
            east, north = spec.path[pipe_anchor(spec.path), :2]
        else:
            east, north = spec.outline_site.centroid.x, spec.outline_site.centroid.y
        lat, lon = site.unproject_en(np.array([east]), np.array([north]))
        anchor = TangentFrame(float(lat[0]), float(lon[0]))
        ground = spec.ground_navd88
        lods = {}
        for lod in (LOD0, LOD1):
            m = lod1_mesh(spec, site, anchor, lod)
            if m is not None:
                lods[lod.lod] = m
        name = spec.name
        kind = f"lod1/{spec.kind}/{spec.roof}"
        outline = spec_outline_ll(spec, site)
        if any("2023" in f or "after" in f for f in spec.flags):
            flags.append("post2023")
    moved = {}
    for lod, (p, n, uv, t) in list(lods.items()):
        # Pipes stand on posts of their own.
        p2, k = (p, 0) if spec is not None and spec.path is not None else M.extend_plinth(p, plinth)
        lods[lod] = (p2, n, uv, t)
        moved[lod] = k
    if moved.get(0, 0) == 0 and 0 in lods and (spec is None or spec.path is None):
        flags.append("no foundation (floating part)")
    return Built(key, name or "", choice, kind, anchor, ground, lods, outline_about(outline, anchor) if outline else None,
                 flags, moved)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    bb.add_input_args(ap)
    ap.add_argument("--lod2", type=Path, default=DATA / "buildings/starbase_lod2")
    ap.add_argument("--out", type=Path, default=DATA / "buildings/starbase_merged2")
    ap.add_argument("--plinth", type=float, default=M.PLINTH_M, help="foundation depth below each building's ground")
    ap.add_argument("--no-materials", action="store_true",
                    help="skip texture_buildings.py (the set then draws with the plain M7a material)")
    args = ap.parse_args(argv)
    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.INFO, format="%(levelname)s %(message)s")
    t0 = time.time()

    cape = args.site == "lc39a"
    bb.site_defaults(ap, args, "lc39a")
    if cape and not args.no_materials and not all((bb.LC39A_RAW / "noaa" / name).is_file()
                                                  for name in ("pad.tif", "east.tif")):
        ap.error("Missing Milton imagery, run lc39a_surface.py first")
    material = "EarthStream_Buildings_LC39A" if cape else MATERIAL
    namespace = "LC39A" if cape else "SB"
    c = bb.collect(args)
    site, grid, lm = c.site, c.grid, c.landmark
    specs = {s.key: s for s in c.specs}
    metas, covered = ({}, {}) if cape else load_lod2(args.lod2)
    replaced = {d["key"] for d in c.report["replacedByParts"]}
    outside = {d["key"] for d in c.report["outsideDem"]}
    union = set(specs) | set(metas)
    excluded = recheck_exclusions(c.excl, union, specs, metas, site)
    choices = M.select(set(specs), metas, covered, replaced, set(excluded), outside)
    problems = M.check_reconciliation(choices, set(specs), set(metas))
    counts = collections.Counter(ch.category for ch in choices.values())
    log.info("selection: %s", dict(counts))

    out = args.out
    tiles_dir = out / "tiles"
    tiles_dir.mkdir(parents=True, exist_ok=True)
    for old in tiles_dir.glob("*.glb"):
        old.unlink()

    built: list[Built] = []
    for key in sorted(choices):
        ch = choices[key]
        if not ch.built:
            continue
        try:
            b = build_one(key, ch, specs.get(key), metas.get(key), site, args.lod2, args.plinth)
        except Exception as e:  # report and carry on; the report lists it
            log.exception("building %s failed", key)
            problems.append(f"{key}: build failed: {type(e).__name__}: {e}")
            continue
        if 0 not in b.lods:
            problems.append(f"{key}: no LOD0 mesh")
            continue
        built.append(b)

    by_tile: dict[tuple[int, int], list[Built]] = collections.defaultdict(list)
    for b in built:
        e, n = site.project_en(b.anchor.lat_deg, b.anchor.lon_deg)
        by_tile[grid.index_of(float(e), float(n))].append(b)

    manifest_tiles, manifest_buildings, validation = [], [], []
    names_seen: set[str] = set()
    tri_totals = collections.Counter()
    for (i, j), group in sorted(by_tile.items()):
        tid = grid.tile_id(args.prefix, i, j)
        tile_anchor = grid.anchor(i, j)
        meshes = []
        for b in sorted(group, key=lambda b: b.key):
            for lod, (p, n, uv, t) in sorted(b.lods.items()):
                meshes.append((M.mesh_name(b.key, lod, f"EarthStream_{namespace}_"), p, n, uv, t))
        fname = f"tiles/{tid}.glb"
        size = write_glb_meshes(out / fname, meshes, material, extras={"tile": tid, "set": args.site})
        back = {m[0]: m for m in read_glb_meshes(out / fname)}
        te, tn = site.project_en(tile_anchor.lat_deg, tile_anchor.lon_deg)
        tile_radius = 0.0
        for b in sorted(group, key=lambda b: b.key):
            p0 = b.lods[0][0]
            be, bn = site.project_en(b.anchor.lat_deg, b.anchor.lon_deg)
            radius = M.bounding_radius(p0)
            tile_radius = max(tile_radius, float(np.hypot(be - te, bn - tn)) + radius)
            mesh_entries = []
            for lod in sorted(b.lods):
                name = M.mesh_name(b.key, lod, f"EarthStream_{namespace}_")
                if name in names_seen:
                    problems.append(f"duplicate mesh name {name}")
                names_seen.add(name)
                rb = back.get(name)
                if rb is None:
                    problems.append(f"{name} missing from {fname}")
                    continue
                _, rp, rn, ruv, rt, nprim, ibytes = rb
                v = validate_mesh(rp.astype(np.float64), rn.astype(np.float64), ruv.astype(np.float64), rt)
                v.update({"mesh": name, "primitives": nprim, "indexBytes": ibytes,
                          "minX": round(float(rp[:, 0].min()), 4), "plinthMoved": b.moved.get(lod, 0)})
                # A handful of LoD2 sliver triangles disagree with their (welded) normals. Research 06 asks for at
                # least 99.8 % agreement over the set, checked once below; per mesh it is a warning.
                v["warnings"] = [p for p in v["problems"] if "wound against" in p]
                v["problems"] = [p for p in v["problems"] if "wound against" not in p]
                if nprim != 1:
                    v["problems"].append("more than one primitive")
                if ibytes != 4:
                    v["problems"].append("indices are not uint32")
                if float(rp[:, 0].min()) < -args.plinth - 1e-3:
                    v["problems"].append("vertex below the plinth")
                if b.moved.get(lod, 0) and abs(float(rp[:, 0].min()) + args.plinth) > 1e-3:
                    v["problems"].append("lowest vertex is not at the plinth")
                validation.append(v)
                tri_totals[f"L{lod}"] += int(len(rt))
                mesh_entries.append({"lod": lod, "mesh": name, "key": M.template_key(b.key, lod, namespace),
                                     "vertices": int(len(rp)), "triangles": int(len(rt)), "shadow": lod == 0})
            outline = b.outline_en
            # A pipe follows the survey from one point of the ground.
            follows = b.key in specs and specs[b.key].path is not None
            samples_en = np.zeros((1, 2)) if follows else M.sample_points_en(outline) if outline is not None else np.zeros((1, 2))
            s_lat, s_lon = b.anchor.unproject_en(samples_en[:, 0], samples_en[:, 1])
            foot = M.simplified_outline(outline) if outline is not None else np.zeros((0, 2))
            manifest_buildings.append({
                "osm": b.key, "name": b.name, "tile": tid, "source": b.choice.category, "reason": b.choice.reason,
                "kind": b.kind,
                "anchor": {"lat": round(b.anchor.lat_deg, 9), "lon": round(b.anchor.lon_deg, 9)},
                "siteEN": [round(float(be), 2), round(float(bn), 2)],
                "groundNavd88M": None if b.ground_navd88 is None else round(float(b.ground_navd88), 3),
                "heightM": round(float(p0[:, 0].max()), 2),
                "radiusM": round(radius, 2),
                "horizontalRadiusM": round(M.horizontal_radius(p0), 2),
                "areaM2": round(float(outline.area), 1) if outline is not None else 0.0,
                "footprint": [[round(float(x), 2), round(float(y), 2)] for x, y in foot],
                "terrainSamples": [[round(float(a), 8), round(float(o), 8)] for a, o in zip(s_lat, s_lon)],
                "palette": None,
                "meshes": mesh_entries,
                "flags": b.flags,
            })
        manifest_tiles.append({
            "id": tid, "i": i, "j": j,
            "anchor": {"lat": round(tile_anchor.lat_deg, 9), "lon": round(tile_anchor.lon_deg, 9)},
            "radiusM": round(tile_radius, 2), "file": fname, "bytes": size,
            "buildings": [b.key for b in sorted(group, key=lambda b: b.key)],
        })

    active_zones = [z.name for z in c.excl.zones if z.active]
    manifest = {
        "format": "earthstream-buildings", "version": 2, "mergeVersion": MERGE_VERSION, "set": args.site,
        "built": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "site": {"originLandmark": lm["key"], "origin": {"lat": lm["lat"], "lon": lm["lon"]},
                 "tileSizeM": args.tile_size, "planetRadiusM": EARTH_RADIUS_M},
        "frame": "+X up, +Y east, +Z north about each building's anchor (KSA Asmb frame, as GetAxesCcf); x = 0 at "
                 "the building's own ground; vertices include the sphere's drop below the anchor's tangent plane",
        "plinthM": args.plinth,
        "material": material,
        "uvLayout": "trim bands as tools/buildings manifest v1 (walls, tank skin, concrete, roof strips)",
        "lod": {"lod0MaxM": 1500, "hysteresis": 0.1, "minPixels": 2.0, "maxDistanceM": 40000},
        "baseRule": "datum A: sample the game terrain at terrainSamples; spread <= 2 m: base = min; else "
                    "base = min(median, min + plinthM - 1.5)",
        "exclusions": {"source": args.exclusions.name, "activeZones": active_zones,
                       "ids": sorted(c.excl.ids), "removedHere": sorted(excluded)},
        "attribution": ["(c) OpenStreetMap contributors, ODbL 1.0 (footprints, heights)",
                        "USGS 3DEP lidar (public domain) (roof shapes, heights, ground)",
                        "NOAA NGS / USDA NAIP imagery (public domain)"],
        "tiles": manifest_tiles,
        "buildings": manifest_buildings,
    }
    if cape:
        manifest["keepLandmarks"] = True
        # Launch towers are left to the vehicle. The photos still show them: prepare_site.py takes them out of the ground.
        from esbuildings.classify import _site_outline
        manifest["cleared"] = [
            {"osm": fp.key, "kind": "lod1/tower/flat", "siteEN": [0, 0], "heightM": 0, "areaM2": 0,
             "footprint": [[round(float(x), 2), round(float(y), 2)] for x, y in _site_outline(fp, site).exterior.coords]}
            for fp in c.footprints if fp.key in c.excl.ids and fp.tags.get("tower:type") == "launch_tower"]
        for entry in manifest_buildings:
            if specs[entry["osm"]].kind == "rack":
                entry["supplement"] = True
        manifest["attribution"][1:] = ["USGS 3DEP Brevard lidar and DEM", "NOAA NGS Hurricane Milton ERI, 13 Oct 2024"]
    (out / "manifest.json").write_text(json.dumps(manifest, indent=1) + "\n", encoding="utf-8")

    with open(out / "buildings.csv", "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["osm", "name", "category", "reason", "by", "in_lod1", "in_lod2", "lod2_kind", "lod2_roof"])
        for key in sorted(choices):
            ch, meta, spec = choices[key], metas.get(key), specs.get(key)
            w.writerow([key, (meta or {}).get("name") or (spec.name if spec else ""), ch.category, ch.reason,
                        ch.by or "", int(spec is not None), int(meta is not None), (meta or {}).get("kind", ""),
                        (meta or {}).get("roof_type", "")])

    built_keys = {b["osm"] for b in manifest_buildings}
    leaked = sorted(built_keys & set(c.excl.ids))
    if leaked:
        problems.append(f"excluded ids in the output: {leaked}")
    expected = counts[M.CAT_LOD2] + counts[M.CAT_LOD1]
    if len(built_keys) != expected:
        problems.append(f"{expected} buildings chosen but {len(built_keys)} written")
    bad_val = [v for v in validation if v["problems"]]
    tris = sum(v["triangles"] for v in validation)
    back = sum(v.get("backfacing", 0) for v in validation)
    if back > M.MAX_BACKFACING_SHARE * max(tris, 1):
        problems.append(f"{back} of {tris} triangles wound against their normals (more than "
                        f"{M.MAX_BACKFACING_SHARE:.1%})")
    report = {
        "mergeVersion": MERGE_VERSION, "built": manifest["built"],
        "inputs": {"lod1Specs": len(specs), "lod2Metas": len(metas), "lod2Dir": None if cape else str(args.lod2),
                   "lod1Covered": len(covered), "replacedByParts": len(replaced), "outsideDem": len(outside)},
        "heightSources": dict(collections.Counter(spec.height_source for spec in specs.values()
                                                 if spec.kind != "rack")),
        "counts": dict(counts), "union": len(union), "buildingsWritten": len(built_keys),
        "lod2Fallbacks": dict(collections.Counter(ch.reason.split(";")[0] for ch in choices.values()
                                                  if ch.category == M.CAT_LOD1 and ch.reason.startswith("lod2"))),
        "tiles": len(manifest_tiles), "triangles": dict(tri_totals),
        "bytes": sum(t["bytes"] for t in manifest_tiles),
        "windingAgreement": round(1.0 - back / max(tris, 1), 5),
        "validationProblems": bad_val[:50], "validationProblemCount": len(bad_val),
        "validationWarnings": [{"mesh": v["mesh"], "warnings": v["warnings"]} for v in validation if v.get("warnings")],
        "problems": problems,
        "excludedHere": excluded,
        "seconds": round(time.time() - t0, 1),
    }
    (out / "report.json").write_text(json.dumps(report, indent=1) + "\n", encoding="utf-8")
    log.info("buildings %d (%s), tiles %d, triangles %s, %.1f MB", len(built_keys), dict(counts), len(manifest_tiles),
             dict(tri_totals), report["bytes"] / 1e6)
    log.info("winding agreement %.4f, validation problems %d, problems %d", report["windingAgreement"], len(bad_val),
             len(problems))
    for p in problems[:20]:
        log.warning("problem: %s", p)
    log.info("wrote %s in %.1f s", out, time.time() - t0)
    if problems:
        return 1
    if not args.no_materials:
        # M7b: site atlas and atlas UVs (tools/buildings/texture_buildings.py); a failure leaves the plain set.
        import texture_buildings
        options = ["--set", str(out), "--osm", str(args.osm)]
        if cape:
            options += ["--noaa", str(bb.LC39A_RAW / "noaa"), "--naip", str(bb.LC39A_RAW / "naip")]
        return texture_buildings.main(options)
    return 0


if __name__ == "__main__":
    sys.exit(main())

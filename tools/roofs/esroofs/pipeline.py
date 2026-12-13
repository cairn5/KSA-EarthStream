"""Batch steps: build (per building, multiprocessing), tiles (merged KSA-frame glbs + manifest),
validate (numbers + glb read-back)."""

from __future__ import annotations

import json
import math
import os
import time
from concurrent.futures import ProcessPoolExecutor, as_completed
from pathlib import Path

import numpy as np

from . import config
from .catalog import build_catalog
from .geo import Grid, Tangent, UtmToTile, utm_to_lonlat
from .mesh import Mesh, read_glb, trim_mesh, write_glb

SITE = {"key": "Starbase OLM A", "lat": 25.996143841726674, "lon": -97.15441574026951}
MATERIAL = "EarthStream_BuildingTrim_Material"


def safe(key: str) -> str:
    return key.replace("/", "_")


def site_grid() -> Grid:
    return Grid(Tangent(SITE["lat"], SITE["lon"]))


# ----------------------------------------------------------------------------------------- build

_C = {}


def _init(work, out, ortho, neighbours):
    import warnings
    warnings.filterwarnings("ignore")
    import shapely
    from .reconstruct import Context
    _C["ctx"] = Context.open(Path(work))
    _C["ctx"].set_neighbours((k, shapely.from_wkb(w), t) for k, w, t in neighbours)
    _C["out"] = Path(out)
    _C["ortho"] = ortho


def _faces_json(faces):
    out = []
    for poly, pl in faces or []:
        out.append({"abc": [float(v) for v in pl],
                    "exterior": np.round(np.asarray(poly.exterior.coords), 3).tolist(),
                    "holes": [np.round(np.asarray(r.coords), 3).tolist() for r in poly.interiors]})
    return out


def _work(job):
    from .reconstruct import reconstruct
    key, wkb, tags, priority = job
    import shapely
    poly = shapely.from_wkb(wkb)
    t0 = time.time()
    try:
        res = reconstruct(key, poly, tags, _C["ctx"])
    except Exception as e:  # keep the batch going; report it
        import traceback
        return {"osm": key, "error": f"{type(e).__name__}: {e}", "trace": traceback.format_exc()[-1500:]}
    meta = res.meta
    meta["priority"] = priority
    meta["seconds"] = round(time.time() - t0, 2)
    out = _C["out"]
    name = safe(key)
    meta["faces"] = _faces_json(res.faces) if res.faces and meta.get("kind") in ("building", "hangar") else None
    c = poly.centroid
    lon, lat = utm_to_lonlat(c.x, c.y)
    meta["centroid"] = {"e": round(c.x, 3), "n": round(c.y, 3), "lat": float(lat), "lon": float(lon)}
    if res.soup is not None:
        pos, nrm, s, part, face = res.soup.arrays()
        arr = {"pos": pos, "nrm": nrm, "s": s, "part": part, "face": face}
        for pn, m in res.parts.items():
            arr[f"{pn}_positions"] = m.positions
            arr[f"{pn}_normals"] = m.normals
            arr[f"{pn}_uvs"] = m.uvs
            arr[f"{pn}_triangles"] = m.triangles
        if res.points is not None and res.residual is not None:
            k = np.flatnonzero(~np.isnan(res.residual))
            if len(k) > 40000:
                k = np.sort(np.random.default_rng(0).choice(k, 40000, replace=False))
            arr["pts"] = res.points[k].astype(np.float64)
            arr["pts_res"] = res.residual[k].astype(np.float32)
        np.savez_compressed(out / "buildings" / f"{name}.npz", **arr)
        meta["trim"] = res.trim
        # per-building parts glb, KSA axes at the building's own anchor (centroid on the sphere, z = ground)
        try:
            tf = UtmToTile(Tangent(float(lat), float(lon)), res.trim["ground"])
            items = []
            for pn in ("roof", "walls", "base"):
                m = res.parts[pn]
                if len(m.triangles) == 0:
                    continue
                items.append((Mesh(tf.to_ksa(m.positions), tf.dir_to_ksa(m.normals, m.positions), m.uvs, m.triangles),
                              f"{name}_{pn}", f"EarthStream_Roofs_{pn}"))
            write_glb(out / "parts" / f"{name}.glb", None, "", "", extras={"osm": key, "anchor": {"lat": float(lat), "lon": float(lon)},
                                                                        "groundNavd88M": res.trim["ground"]}, meshes=items)
        except Exception as e:
            meta["notes"].append(f"parts glb failed: {e}")
        # roof ortho crop for draping (roof UVs map onto it)
        if _C["ortho"]:
            try:
                from PIL import Image
                e0, n0, e1, n1 = meta["ortho_window_6343"]
                rgb, have = _C["ctx"].rasters.ortho_rgb(e0, n0, e1, n1, 0.25, config.ORTHO_URLS if _C["ortho"] == "remote" else None)
                if have.any():
                    Image.fromarray(rgb).save(out / "roof_ortho" / f"{name}.jpg", quality=90)
                    meta["roof_ortho"] = f"roof_ortho/{name}.jpg"
            except Exception as e:
                meta["notes"].append(f"ortho crop failed: {e}")
    (out / "buildings" / f"{name}.json").write_text(json.dumps(meta, indent=1, default=_jd))
    return {k: meta.get(k) for k in ("osm", "name", "kind", "roof_type", "fallback", "priority", "seconds")} | \
        {"rmse": (meta.get("fit") or {}).get("rmse_m"), "watertight": (meta.get("solid") or {}).get("watertight")}


def _jd(o):
    if isinstance(o, (np.floating,)):
        return float(o)
    if isinstance(o, (np.integer,)):
        return int(o)
    if isinstance(o, np.ndarray):
        return o.tolist()
    if isinstance(o, (np.bool_,)):
        return bool(o)
    raise TypeError(type(o))


def build(args, log):
    items, excluded, excl, stats = build_catalog(args.osm, args.exclusions, log)
    if args.only:
        want = set(args.only.split(","))
        items = [it for it in items if it.key in want]
    if args.limit:
        items = items[:args.limit]
    out = Path(args.out)
    for d in ("buildings", "parts", "roof_ortho", "tiles"):
        (out / d).mkdir(parents=True, exist_ok=True)
    ortho = "local" if any(Path(config.ORTHO_DIR).glob("*.tif")) else ("remote" if args.network else None)
    jobs = [(it.key, it.fp.polygon.wkb, it.fp.tags, it.priority) for it in items]
    all_items, _, _, _ = build_catalog(args.osm, args.exclusions, lambda *a: None) if (args.only or args.limit) else (None, None, None, None)
    nb_src = (all_items or items) + excluded
    neighbours = [(it.key, it.fp.polygon.wkb, it.fp.tags) for it in nb_src]
    log(f"build: {len(jobs)} buildings, {args.workers} workers, ortho={ortho}")
    t0 = time.time()
    rows = []
    with ProcessPoolExecutor(max_workers=args.workers, initializer=_init, initargs=(str(args.work), str(out), ortho, neighbours)) as ex:
        futs = {ex.submit(_work, j): j[0] for j in jobs}
        for k, f in enumerate(as_completed(futs)):
            r = f.result()
            rows.append(r)
            if r.get("error"):
                log(f"  ERROR {r['osm']}: {r['error']}\n{r.get('trace', '')}")
            if (k + 1) % 50 == 0 or k + 1 == len(jobs):
                log(f"  {k + 1}/{len(jobs)} ({time.time() - t0:.0f}s)")
    if not (args.only or args.limit):
        (out / "excluded.json").write_text(json.dumps([{"osm": e.key, "name": e.fp.name, "reason": e.excluded} for e in excluded], indent=1))
        (out / "catalog.json").write_text(json.dumps({"stats": stats, "built": sorted(r["osm"] for r in rows if not r.get("error"))}, indent=1, default=_jd))
        # stale per-building files (footprints now excluded, skipped or merged) would leak into tiles
        keep = {safe(it.key) for it in items}
        for f in (out / "buildings").glob("*.json"):
            if f.stem not in keep:
                for ext in (".json", ".npz"):
                    f.with_suffix(ext).unlink(missing_ok=True)
                (out / "parts" / f"{f.stem}.glb").unlink(missing_ok=True)
                (out / "roof_ortho" / f"{f.stem}.jpg").unlink(missing_ok=True)
                log(f"  removed stale outputs of {f.stem}")
    import collections
    log("build: " + str(collections.Counter(r.get("roof_type") for r in rows)))
    return rows


# ----------------------------------------------------------------------------------------- tiles

def footprint_geom(m):
    """The footprint stored in a building's metadata (all polygons, with holes) as a shapely geometry."""
    from shapely.geometry import MultiPolygon, Polygon
    ps = [Polygon(rings[0], rings[1:]) for rings in m.get("footprint_6343") or []]
    return ps[0] if len(ps) == 1 else MultiPolygon(ps)


def footprint_rings(m):
    return [r for rings in m.get("footprint_6343") or [] for r in rings]


def _band_violations(uv):
    """Triangles whose three v values do not lie inside one trim band."""
    from .mesh import BANDS
    v = uv[:, :, 1]
    ok = np.zeros(len(v), bool)
    for v0, v1 in BANDS.values():
        ok |= ((v >= v0 - 1e-4) & (v <= v1 + 1e-4)).all(axis=1)
    return int((~ok).sum())


def _load_all(out: Path):
    metas = {}
    for f in sorted((out / "buildings").glob("*.json")):
        m = json.loads(f.read_text())
        metas[m["osm"]] = m
    return metas


ANCHOR_RADIUS_M = 5.0
ANCHOR_MIN_SAMPLES = 10


def anchor_ground(dem, anchor: Tangent, radius=ANCHOR_RADIUS_M):
    """Median bare-earth DEM height (NAVD88) within `radius` m of the tile anchor, on the anchor's tangent
    plane; None when the DEM has fewer than ANCHOR_MIN_SAMPLES values there. This is what x = 0 means
    under groundMode 'relative' (the game terrain at the anchor), the same quantity tools/buildings uses."""
    if not dem:
        return None
    g = np.arange(-math.floor(radius), math.floor(radius) + 1, 1.0)
    E, N = np.meshgrid(g, g)
    m = E * E + N * N <= radius * radius
    lat, lon = anchor.latlon_of(E[m], N[m])
    from .geo import lonlat_to_utm
    e, n = lonlat_to_utm(lon, lat)
    v = dem.sample(np.asarray(e), np.asarray(n))
    v = v[np.isfinite(v)]
    return float(np.median(v)) if len(v) >= ANCHOR_MIN_SAMPLES else None


def lod1_coverage(out: Path, metas: dict, lod1_tiles: dict, args):
    """What a consumer must keep from the LoD1 tiles: per LoD1 tile, the OSM ids LoD2 does not provide.

    covered   - a building:part (or a footprint dropped as contained) lying inside a LoD2 building:
                the LoD2 mesh stands for it, drop it
    keep      - LoD2 has nothing for it (excluded/skipped here but built by LoD1, or failed): keep LoD1
    elsewhere - LoD2 builds it, but in another tile (tile assignment differs)"""
    import shapely
    from .osm import load_footprints
    fps, _ = load_footprints(Path(args.osm))
    poly_of = {f.key: f.polygon for f in fps}
    lod2_tile = {}
    for k, m in metas.items():
        lod2_tile[k] = m.get("_tile")
    built_keys = [k for k in metas if metas[k].get("trim")]
    built_polys = [poly_of[k] for k in built_keys if k in poly_of]
    built_keys = [k for k in built_keys if k in poly_of]
    tree = shapely.STRtree(built_polys) if built_polys else None
    skipped = {}
    cat = out / "catalog.json"
    if cat.exists():
        for e in json.loads(cat.read_text()).get("stats", {}).get("skipped_items", []):
            skipped[e["osm"]] = e["reason"]
    res = {}
    for tid, t in lod1_tiles.items():
        keep, covered, elsewhere = [], [], []
        for k in t.get("osm", []):
            if k in lod2_tile and lod2_tile[k] is not None:
                if lod2_tile[k] != tid:
                    elsewhere.append({"osm": k, "lod2Tile": lod2_tile[k]})
                continue
            p = poly_of.get(k)
            by = None
            if p is not None and tree is not None:
                for j in tree.query(p, predicate="intersects"):
                    if built_polys[j].intersection(p).area >= 0.5 * p.area:
                        by = built_keys[j]
                        break
            if by is not None:
                covered.append({"osm": k, "by": by, "reason": skipped.get(k, "building:part / inside a LoD2 building")})
            else:
                keep.append({"osm": k, "reason": skipped.get(k, "not built by tools/roofs")})
        res[tid] = {"keep": keep, "covered": covered, "elsewhere": elsewhere}
    return res


def tiles(args, log):
    from .rasters import Rasters
    out = Path(args.out)
    metas = _load_all(out)
    grid = site_grid()
    lod1 = {}
    lod1_manifest_time = None
    if config.LOD1_MANIFEST.exists():
        lod1_manifest_time = time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(config.LOD1_MANIFEST.stat().st_mtime))
        for t in json.loads(config.LOD1_MANIFEST.read_text()).get("tiles", []):
            lod1[t["id"]] = t
    dem = Rasters(config.DEM_DIR, None, None).dem
    groups = {}
    for key, m in metas.items():
        if not m.get("trim"):
            continue
        c = m["centroid"]
        e, n = grid.site.en_of(c["lat"], c["lon"])
        ij = grid.index(float(e), float(n))
        groups.setdefault(ij, []).append(key)
        m["_tile"] = grid.tile_id(*ij)
    tdir = out / "tiles"
    tdir.mkdir(parents=True, exist_ok=True)
    for old in tdir.glob("*.glb"):
        old.unlink()
    tiles_out = []
    for (i, j), keys in sorted(groups.items()):
        tid = grid.tile_id(i, j)
        anchor = grid.anchor(i, j)
        lt = lod1.get(tid)
        lod1_ref = (lt or {}).get("groundRef", {}).get("navd88M")
        lod1_src = (lt or {}).get("groundRef", {}).get("source")
        g_anchor = anchor_ground(dem, anchor)
        if lod1_ref is not None:
            # the same tile in tools/buildings: use its value so both sets sit on the same x = 0
            gref, gsrc = float(lod1_ref), lod1_src or "anchor"
        elif g_anchor is not None:
            gref, gsrc = g_anchor, "anchor"
        else:
            gref = float(np.median([metas[k]["ground"]["navd88_m"] for k in keys]))
            gsrc = "buildings"
        tf = UtmToTile(anchor, gref)
        merged = Mesh.empty()
        nb = 0
        for k in sorted(keys):
            m = metas[k]
            z = np.load(out / "buildings" / f"{safe(k)}.npz")
            from .mesh import Soup
            soup = Soup(list(z["pos"]), list(z["nrm"]), list(z["s"]), list(z["part"]), list(z["face"]))
            tr = m["trim"]
            tm = trim_mesh(soup, tr["ground"], tr.get("eave", tr["ground"] + 3), tr["band"], tr["axis"], tr["origin"],
                           include_base=False, tank=tr.get("tank", False), roof_as_wall=tr.get("htank", False))
            if len(tm.triangles) == 0:
                continue
            tm = Mesh(tf.to_ksa(tm.positions), tf.dir_to_ksa(tm.normals, tm.positions), tm.uvs, tm.triangles)
            merged = merged.extend(tm)
            nb += 1
        if nb == 0:
            continue
        fname = f"tiles/{tid}_LOD2.glb"
        mesh_name = f"EarthStream_StarbaseRoofs_{tid}_LOD2"
        nbytes = write_glb(out / fname, merged, mesh_name, MATERIAL, extras={"tile": tid})
        p = merged.positions
        se, sn = (i + 0.5) * grid.size, (j + 0.5) * grid.size
        gr = {"navd88M": round(gref, 3), "source": gsrc,
              "takenFrom": "tools/buildings manifest (same tile)" if lod1_ref is not None else "DEM at the anchor, sampled here",
              "demAtAnchorHereNavD88M": None if g_anchor is None else round(g_anchor, 3)}
        if lod1_ref is not None:
            gr["lod1NavD88M"] = lod1_ref
            gr["matchesLod1"] = bool(abs(lod1_ref - round(gref, 3)) <= 0.005)
        tiles_out.append({"id": tid, "i": i, "j": j, "anchor": {"lat": anchor.lat, "lon": anchor.lon},
                          "siteOffsetM": {"east": se, "north": sn},
                          "groundRef": gr,
                          "bounds": {"min": np.round(p.min(0), 3).tolist(), "max": np.round(p.max(0), 3).tolist()},
                          "radiusM": round(float(np.linalg.norm(p, axis=1).max()), 2), "buildingCount": nb,
                          "lods": [{"lod": 0, "file": fname, "mesh": mesh_name, "vertices": int(len(p)),
                                    "triangles": int(len(merged.triangles)), "buildings": nb, "bytes": nbytes}],
                          "osm": sorted(keys)})
        if lod1_ref is not None and not gr["matchesLod1"]:
            log(f"  WARNING {tid}: groundRef {gref:.3f} differs from the LoD1 manifest's {lod1_ref:.3f}")
        log(f"  {tid}: {nb} buildings, {len(merged.triangles)} triangles, groundRef {gref:.3f} ({gsrc}; own DEM sample "
            f"{'n/a' if g_anchor is None else f'{g_anchor:.3f}'})")
    cov = lod1_coverage(out, metas, lod1, args)
    ids_out = {t["id"] for t in tiles_out}
    for t in tiles_out:
        c = cov.get(t["id"], {"keep": [], "covered": [], "elsewhere": []})
        t["lod1Keep"] = c["keep"]
        t["lod1Covered"] = c["covered"]
        t["lod1BuiltInOtherTile"] = c["elsewhere"]
        t["replacesLod1TileWhole"] = not c["keep"] and not c["elsewhere"] and t["id"] in lod1
    missing_tiles = sorted(tid for tid in lod1 if tid not in ids_out)
    manifest = {
        "format": "earthstream-buildings", "version": 1, "builder": "tools/roofs (LoD2 from lidar)",
        "site": {"name": "starbase", "originLandmark": SITE["key"], "origin": {"lat": SITE["lat"], "lon": SITE["lon"]},
                 "tileSizeM": grid.size, "planetRadiusM": 6371000.0,
                 "tileGrid": "same grid and ids as tools/buildings: tile (i, j) covers east [i*size, (i+1)*size), north [j*size, (j+1)*size) on the origin's orthographic tangent plane; anchor = tile centre on the sphere"},
        "frame": {"axes": "+X up, +Y east, +Z north (KSA Asmb frame)", "origin": "tile anchor on the sphere at groundRef; vertices include the sphere's curvature drop",
                  "winding": "CCW front faces", "units": "metres"},
        "groundMode": "relative", "heightDatum": "NAVD88 (USGS 3DEP lidar / DEM)",
        "groundRefMeaning": "groundRef.navd88M is the bare-earth DEM at the tile anchor (median within 5 m; source 'anchor'), the same "
                            "quantity as the tools/buildings manifest, so x = 0 goes on the game terrain at the anchor. When tools/buildings "
                            "has the same tile its value is used verbatim (takenFrom); otherwise it is sampled here from the DEM "
                            "(demAtAnchorHereNavD88M, which agrees with tools/buildings to a few cm where both exist). Source 'buildings' "
                            "(no DEM at the anchor): the median ground of the tile's buildings; place by datum. The tools/buildings "
                            "manifest was read at " + str(lod1_manifest_time) + "; rerun 'run_roofs.py tiles' after it changes "
                            "('validate' reports any drift).",
        "material": {"name": MATERIAL, "uvLayout": "identical to tools/buildings manifest material.uvLayout (trim bands); "
                                                   "walls one row per storey (wall height / round(height/3 m)), foundation rows below grade in the concrete band, "
                                                   "roofs in 8 m strips across the building's long axis, tank walls (and lying tanks' upper shells) in tank_skin 3 m rings"},
        "lodSuggestion": [{"lod": 0, "maxDistanceM": 1500, "note": "this file set"},
                          {"lod": 1, "maxDistanceM": 8000, "note": "use tools/buildings LOD1 tiles beyond LOD0 range"}],
        "replaces": "per building, not per tile: a tile here replaces the LoD1 meshes of the buildings listed under its osm. "
                    "Swap a whole tools/buildings LOD0 tile for this one only when replacesLod1TileWhole is true; otherwise the "
                    "LoD1 buildings under lod1Keep (and lod1BuiltInOtherTile, if that tile is not swapped too) must stay. "
                    "lod1Covered lists LoD1 pieces (building:parts, footprints inside a bigger one) that a LoD2 building already stands for. "
                    "Lattice structures (Tower 2, cranes) are included as their LoD1 prisms.",
        "lod1TilesWithoutLod2": missing_tiles,
        "perBuilding": {"metadata": "buildings/<type>_<id>.json", "arrays": "buildings/<type>_<id>.npz",
                        "partsGlb": "parts/<type>_<id>.glb (meshes roof/walls/base, KSA axes at the building's centroid anchor, z=0 at its ground)",
                        "roofOrtho": "roof_ortho/<type>_<id>.jpg (NOAA 2022 25 cm crop of ortho_window_6343; roof part UVs map onto it)"},
        "attribution": ["(c) OpenStreetMap contributors, ODbL 1.0 (footprints)",
                        "USGS 3DEP lidar TX_LowerRioGrande_2_D22 (2023), public domain (roof shapes, heights)",
                        "NOAA NGS 2022 Brownsville ortho (14632), public domain (roof textures)"],
        "tiles": tiles_out}
    (out / "manifest.json").write_text(json.dumps(manifest, indent=1))
    log(f"tiles: {len(tiles_out)} tiles written; whole-tile swap safe for "
        f"{sum(t['replacesLod1TileWhole'] for t in tiles_out)}; LoD1 tiles without LoD2: {missing_tiles}")
    return manifest


# ----------------------------------------------------------------------------------------- validate

def _consistency_checks(out: Path, metas: dict, args, log) -> dict:
    """Cross-checks against tools/buildings and within the build: exclusions, groundRef, overlaps,
    watertightness at several weld tolerances, low roofs, hybrid buildings."""
    import shapely
    from .catalog import build_catalog
    from .mesh import Soup, watertight
    res = {}
    # 1. exclusions: the set excluded here must be the LoD1 report's excluded set minus building:part ids
    items, excluded, excl, stats = build_catalog(args.osm, args.exclusions, lambda *a: None)
    mine = {e.key for e in excluded}
    parts = set(stats.get("part_ids", []))
    lod1_rep = config.LOD1_DIR / "report.json"
    if lod1_rep.exists():
        lr = json.loads(lod1_rep.read_text())
        l1 = {e["key"] for e in lr.get("excluded", [])} - parts
        res["exclusions_match_lod1"] = {"equal": mine == l1, "lod2_excluded": len(mine), "lod1_excluded_outlines": len(l1),
                                        "only_lod1": sorted(l1 - mine), "only_lod2": sorted(mine - l1),
                                        "lod1_report_built": lr.get("built")}
        l1_skipped = {e["key"] for e in lr.get("skipped", [])}
        my_skipped = {e["osm"] for e in stats.get("skipped_items", []) if not e["reason"].startswith("contained")}
        res["skipped_match_lod1"] = {"equal": l1_skipped == my_skipped, "only_lod1": sorted(l1_skipped - my_skipped),
                                     "only_lod2": sorted(my_skipped - l1_skipped)}
        if mine != l1:
            log(f"  WARNING exclusions differ from LoD1: only LoD1 {sorted(l1 - mine)}, only LoD2 {sorted(mine - l1)}")
    built = set(metas)
    res["built_matches_catalog"] = {"equal": built == {it.key for it in items},
                                    "missing": sorted({it.key for it in items} - built), "extra": sorted(built - {it.key for it in items})}
    # 2. groundRef against the LoD1 manifest as it is now
    man = out / "manifest.json"
    if man.exists() and config.LOD1_MANIFEST.exists():
        l1t = {t["id"]: t for t in json.loads(config.LOD1_MANIFEST.read_text()).get("tiles", [])}
        diffs = []
        for t in json.loads(man.read_text()).get("tiles", []):
            lt = l1t.get(t["id"])
            if lt and lt.get("groundRef", {}).get("navd88M") is not None:
                diffs.append((t["id"], round(t["groundRef"]["navd88M"] - lt["groundRef"]["navd88M"], 3)))
        bad = [d for d in diffs if abs(d[1]) > 0.005]
        res["groundref_vs_lod1"] = {"tiles_compared": len(diffs), "max_abs_diff_m": max([abs(d[1]) for d in diffs], default=None),
                                    "mismatched": bad}
        tl = json.loads(man.read_text()).get("tiles", [])
        res["tile_swap"] = {"whole_tile_swap_safe": [t["id"] for t in tl if t.get("replacesLod1TileWhole")],
                            "needs_lod1_pieces": {t["id"]: [k["osm"] for k in t.get("lod1Keep", [])] + [k["osm"] for k in t.get("lod1BuiltInOtherTile", [])]
                                                  for t in tl if not t.get("replacesLod1TileWhole")}}
    # 3. footprints overlapping each other (geometry built twice)
    keys = [k for k in metas if metas[k].get("footprint_6343")]
    geoms = [footprint_geom(metas[k]) for k in keys]
    tree = shapely.STRtree(geoms)
    over = []
    for i, gi in enumerate(geoms):
        for j in tree.query(gi, predicate="intersects"):
            if j <= i:
                continue
            a = gi.intersection(geoms[j]).area
            if a > 0.05 * min(gi.area, geoms[j].area):
                over.append({"a": keys[i], "b": keys[j], "overlap_m2": round(a, 2)})
    res["overlapping_footprints"] = over
    # 4. watertightness at three weld tolerances (0.1 mm, 1 mm, 5 mm) on every solid
    wt = {}
    for tol in (1e-4, 1e-3, 5e-3):
        bad = []
        for k in keys:
            f = out / "buildings" / f"{safe(k)}.npz"
            if not f.exists():
                continue
            z = np.load(f)
            soup = Soup(list(z["pos"]), list(z["nrm"]), list(z["s"]), list(z["part"]), list(z["face"]))
            if not watertight(soup, tol)["watertight"]:
                bad.append(k)
        wt[f"{tol * 1000:g}mm"] = {"not_watertight": len(bad), "keys": bad}
    res["watertight_by_weld"] = wt
    # 5. plausibility: buildings with roof faces under 2 m (should be none) and hybrid buildings
    low = []
    for k, m in metas.items():
        if m.get("kind") in ("building", "hangar") and m.get("roof_type") not in ("fallback",):
            h = m.get("heights") or {}
            if h.get("ridge_above_ground_m", 99) < 2.5 or h.get("roof_min_above_ground_m", 99) < 1.99:
                low.append({"osm": k, "ridge": h.get("ridge_above_ground_m"), "roof_min": h.get("roof_min_above_ground_m")})
    res["low_roofs"] = low
    res["hybrid"] = [{"osm": k, "name": m.get("name"), **m["hybrid"]} for k, m in metas.items() if m.get("hybrid")]
    return res


def validate(args, log):
    from .rasters import Rasters
    import shapely
    from shapely.geometry import Polygon
    out = Path(args.out)
    metas = _load_all(out)
    R = Rasters(config.DEM_DIR, config.MSH_DIR, None)
    # MSH meaning: compare with the DEM at lidar ground points around buildings
    gp_e, gp_n, gp_z = [], [], []
    for m in list(metas.values())[:200]:
        c = m["centroid"]
        gp_e.append(c["e"] + 20)
        gp_n.append(c["n"] + 20)
    gp_e, gp_n = np.array(gp_e), np.array(gp_n)
    dem = R.dem.sample(gp_e, gp_n) if R.dem else np.full(len(gp_e), np.nan)
    mode = R.detect_msh_mode(gp_e, gp_n, dem)
    log(f"validate: MSH mode {mode}")
    rows = []
    datum = []
    for key, m in metas.items():
        r = {"osm": key, "name": m.get("name"), "kind": m.get("kind"), "roof_type": m.get("roof_type"),
             "fallback": m.get("fallback"), "fallback_code": m.get("fallback_code"), "priority": m.get("priority"), "area_m2": m.get("area_m2"),
             "points": (m.get("points") or {}).get("used"), "rmse_m": (m.get("fit") or {}).get("rmse_m"),
             "rmse_inlier_m": (m.get("fit") or {}).get("rmse_inlier_m"), "within_0_5m": (m.get("fit") or {}).get("within_0_5m"),
             "watertight": (m.get("solid") or {}).get("watertight")}
        g = m.get("ground") or {}
        if g.get("dem_navd88_m") is not None and g.get("source") == "lidar_class2":
            datum.append(g["navd88_m"] - g["dem_navd88_m"])
        h = m.get("heights")
        if h and R.msh and m.get("kind") not in ("lattice",):
            fp = footprint_geom(m)
            inner = fp.buffer(-0.75)
            if inner.is_empty or inner.area < 2:
                inner = fp
            e0, n0, e1, n1 = inner.bounds
            gx, gy = np.meshgrid(np.arange(math.floor(e0) + 0.5, e1, 1.0), np.arange(math.floor(n0) + 0.5, n1, 1.0))
            gx, gy = gx.ravel(), gy.ravel()
            ins = shapely.contains_xy(inner, gx, gy)
            if ins.sum() >= 3:
                v = R.msh_elevation(gx[ins], gy[ins], np.full(ins.sum(), g.get("navd88_m", 0.0)))
                v = v[~np.isnan(v)]
                if len(v) >= 3:
                    r["msh_p98"] = float(np.percentile(v, 98))
                    r["ridge_minus_msh_p98"] = round(h["ridge_navd88_m"] - r["msh_p98"], 3)
                # eave band: 0.5-1.5 m inside the outline
                band = fp.buffer(-0.5).difference(fp.buffer(-1.5))
                if not band.is_empty:
                    bi = shapely.contains_xy(band, gx, gy)
                    if bi.sum() >= 3:
                        vb = R.msh_elevation(gx[bi], gy[bi], np.full(bi.sum(), g.get("navd88_m", 0.0)))
                        vb = vb[~np.isnan(vb)]
                        if len(vb) >= 3 and h.get("eave_navd88_m") is not None:
                            r["eave_minus_msh_band_p50"] = round(h["eave_navd88_m"] - float(np.median(vb)), 3)
        rows.append(r)
    import collections
    built = [r for r in rows if r["kind"] != "lattice"]
    lattice = [r for r in rows if r["kind"] == "lattice"]
    types = collections.Counter(r["roof_type"] for r in rows)
    n = len(rows)

    def pct(c):
        return {k: {"count": v, "percent": round(100 * v / max(n, 1), 1)} for k, v in sorted(c.items(), key=lambda kv: -kv[1])}

    fitted = [r for r in built if r["rmse_m"] is not None and r["roof_type"] != "fallback"]

    def dist(vals):
        v = np.array([x for x in vals if x is not None], float)
        if len(v) == 0:
            return None
        return {"n": int(len(v)), "median": round(float(np.median(v)), 3), "mean": round(float(v.mean()), 3),
                "p90": round(float(np.percentile(v, 90)), 3), "max": round(float(v.max()), 3)}
    ridge = [r.get("ridge_minus_msh_p98") for r in built if r["roof_type"] != "fallback"]
    eave = [r.get("eave_minus_msh_band_p50") for r in built if r["roof_type"] != "fallback"]
    # glb read-back
    glb_checks = []
    for f in sorted((out / "tiles").glob("*.glb")):
        js, ms = read_glb(f)
        mm = ms[0]
        nl = np.linalg.norm(mm["nrm"], axis=1)
        tri = mm["idx"]
        p = mm["pos"]
        gn = np.cross(p[tri[:, 1]] - p[tri[:, 0]], p[tri[:, 2]] - p[tri[:, 0]])
        vn = mm["nrm"][tri].sum(axis=1)
        agree = float(np.mean(np.einsum("ij,ij->i", gn, vn) > 0))
        band_bad = _band_violations(mm["uv"][tri])
        glb_checks.append({"file": f.name, "meshes": len(js["meshes"]), "primitives": len(js["meshes"][0]["primitives"]),
                           "attributes": sorted(js["meshes"][0]["primitives"][0]["attributes"]),
                           "stride": js["bufferViews"][0].get("byteStride"), "nodes_with_transform": sum(1 for nd in js["nodes"] if any(k in nd for k in ("matrix", "translation", "rotation", "scale"))),
                           "index_ok": bool(tri.max() < len(p)), "unit_normals": bool(np.allclose(nl, 1, atol=1e-3)),
                           "winding_agrees_with_normals": round(agree, 4), "triangles": int(len(tri)),
                           "uv_v_in_0_1": bool(((mm["uv"][:, 1] >= -1e-4) & (mm["uv"][:, 1] <= 1 + 1e-4)).all()),
                           "triangles_straddling_trim_bands": band_bad})
    checks = _consistency_checks(out, metas, args, log)
    rep = {
        "buildings": n, "excluded_by_ksastarship": len(json.loads((out / "excluded.json").read_text())) if (out / "excluded.json").exists() else None,
        "roof_types": pct(types),
        "kinds": dict(collections.Counter(r["kind"] for r in rows)),
        "fallback_codes": dict(collections.Counter(r["fallback_code"] for r in rows if r["fallback_code"])),
        "fallback_codes_by_kind": {f"{k[0]}/{k[1]}": v for k, v in collections.Counter((r["kind"], r["fallback_code"]) for r in rows if r["fallback_code"]).items()},
        "rmse_m_fitted": dist([r["rmse_m"] for r in fitted]),
        "rmse_inlier_m_fitted": dist([r["rmse_inlier_m"] for r in fitted]),
        "within_0_5m_fitted": dist([r["within_0_5m"] for r in fitted]),
        "rmse_by_type": {t: dist([r["rmse_m"] for r in fitted if r["roof_type"] == t]) for t in sorted({r["roof_type"] for r in fitted})},
        "watertight_fraction": round(float(np.mean([bool(r["watertight"]) for r in built if r["watertight"] is not None])), 4),
        "watertight_weld_m": 1e-3,
        "not_watertight": [r["osm"] for r in built if r["watertight"] is False],
        "watertight_by_weld": checks.pop("watertight_by_weld"),
        "lattice_prisms": [{"osm": r["osm"], "name": r["name"]} for r in lattice],
        "checks": checks,
        "msh": mode,
        "lidar_ground_minus_dem_m": dist(datum),
        "ridge_minus_msh_p98_m": dist(ridge), "ridge_abs_diff_m": dist([abs(x) for x in ridge if x is not None]),
        "eave_minus_msh_band_m": dist(eave), "eave_abs_diff_m": dist([abs(x) for x in eave if x is not None]),
        "glb": glb_checks,
        "per_building": sorted(rows, key=lambda r: (r["priority"] if r["priority"] is not None else 9, r["osm"])),
    }
    (out / "report.json").write_text(json.dumps(rep, indent=1, default=_jd))
    # CSV for quick inspection
    import csv
    cols = ["osm", "name", "kind", "roof_type", "fallback_code", "priority", "area_m2", "points", "rmse_m", "rmse_inlier_m", "within_0_5m",
            "watertight", "ridge_minus_msh_p98", "eave_minus_msh_band_p50", "fallback"]
    with open(out / "buildings.csv", "w", newline="", encoding="utf-8") as fh:
        w = csv.DictWriter(fh, cols, extrasaction="ignore")
        w.writeheader()
        for r in rep["per_building"]:
            w.writerow(r)
    log("validate: " + json.dumps({k: rep[k] for k in ("buildings", "roof_types", "rmse_m_fitted", "watertight_fraction",
                                                         "watertight_by_weld", "ridge_abs_diff_m", "eave_abs_diff_m",
                                                         "lidar_ground_minus_dem_m", "checks")}, default=_jd))
    return rep

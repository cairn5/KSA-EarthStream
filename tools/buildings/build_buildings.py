"""Generate Starbase building tiles (glb, 2 LODs) from OSM footprints and USGS lidar.

    D:\\KSAData\\venv\\Scripts\\python.exe build_buildings.py            # defaults: Starbase, D:\\KSAData
    ... build_buildings.py --ground-mode flat                         # bases at 0 (plateau datum A)
    ... build_buildings.py --keep-outside-dem                         # also build footprints with no DEM under them

Outputs in --out (default D:\\KSAData\\buildings\\starbase):
    tiles/<tile>_LOD0.glb, tiles/<tile>_LOD1.glb   one mesh each, KSA axes, tile-local
    manifest.json                                  tiles, anchors, ground refs, LOD files (see README.md)
    buildings.csv                                  one row per generated building with its height source
    report.json                                    counts, skips, exclusions, validation, flags
Rasters still downloading (*.part) are ignored; rerun when they land and heights fill in.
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

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from esbuildings import uvlayout  # noqa: E402
from esbuildings.classify import (BuildingSpec, classify, skip_reason,  # noqa: E402
                                  suppress_outlines_with_parts)
from esbuildings.exclusions import ExclusionList  # noqa: E402
from esbuildings.geo import EARTH_RADIUS_M, TangentFrame, TileGrid  # noqa: E402
from esbuildings.glb import read_glb, write_glb  # noqa: E402
from esbuildings.osm import OsmExtract  # noqa: E402
from esbuildings.rasters import Grid, RasterSet, bounds_in_crs  # noqa: E402
from esbuildings.tiles import GROUND_AT_ANCHOR, LODS, base_height, build_tile, tile_ground_ref  # noqa: E402
from esbuildings.validate import validate_mesh  # noqa: E402

HERE = Path(__file__).resolve().parent
BUILDER_VERSION = "0.1"
MATERIAL = "EarthStream_BuildingTrim_Material"
log = logging.getLogger("buildings")


def detect_msh_mode(msh: Grid, dem: Grid, site: TangentFrame, half_extent: float = 3000.0,
                    raised_m: float = 1.5) -> dict:
    """Is the max-surface-height raster an elevation (DSM) or a height above ground?

    On open ground a DSM matches the DEM while a height raster is near zero. Starbase is
    mostly tidal flats within a metre of NAVD88 zero, where both hypotheses fit about
    equally (and water returns sit ~0.4 m above the hydro-flattened DEM), so only ground
    at least `raised_m` above or below zero is used to decide, when there is enough of it.
    """
    g = np.linspace(-half_extent, half_extent, 121)
    ee, nn = np.meshgrid(g, g)
    lat, lon = site.unproject_en(ee.ravel(), nn.ravel())
    m = msh.sample_lonlat(lon, lat)
    d = dem.sample_lonlat(lon, lat) if dem else np.full_like(m, np.nan)
    ok = np.isfinite(m) & np.isfinite(d)
    raised = ok & (np.abs(d) >= raised_m)
    use = raised if raised.sum() >= 50 else ok
    if use.sum() < 50:
        return {"mode": "unknown", "samples": int(use.sum())}
    dsm_err = float(np.median(np.abs(m[use] - d[use])))
    hag_err = float(np.median(np.abs(m[use])))
    mode = "elevation" if dsm_err < hag_err else "height_above_ground"
    return {"mode": mode, "samples": int(use.sum()), "raisedGroundOnly": bool(use is raised),
            "median_abs(msh-dem)": round(dsm_err, 3), "median_abs(msh)": round(hag_err, 3),
            "median_dem": round(float(np.median(d[use])), 3)}


def load_lidar(msh_set: RasterSet, dem_set: RasterSet, footprints, site: TangentFrame, probe_m: float = 3000.0):
    """Mosaic the MSH and DEM over the footprints' extent and decide how to read the MSH."""
    if not footprints or not (msh_set or dem_set):
        return None, None, {"mode": "unavailable"}
    lon_min, lat_min, lon_max, lat_max = (np.inf, np.inf, -np.inf, -np.inf)
    for fp in footprints:
        b = fp.outline_ll.bounds
        lon_min, lat_min = min(lon_min, b[0]), min(lat_min, b[1])
        lon_max, lat_max = max(lon_max, b[2]), max(lat_max, b[3])
    # Include the open ground the MSH-mode probe samples around the site origin.
    lat_p, lon_p = site.unproject_en(np.array([-probe_m, probe_m]), np.array([-probe_m, probe_m]))
    lon_min, lon_max = min(lon_min, float(lon_p.min())), max(lon_max, float(lon_p.max()))
    lat_min, lat_max = min(lat_min, float(lat_p.min())), max(lat_max, float(lat_p.max()))
    crs = (dem_set or msh_set).first_crs
    bounds = bounds_in_crs(lon_min, lat_min, lon_max, lat_max, crs)
    dem = dem_set.mosaic(crs, bounds) if dem_set else None
    msh = msh_set.mosaic(crs, bounds) if msh_set else None
    mode = detect_msh_mode(msh, dem, site, half_extent=probe_m) if msh and dem else {"mode": "unavailable"}
    log.info("max surface height raster mode: %s", mode)
    if mode["mode"] == "unknown":
        log.warning("could not tell whether the MSH raster is an elevation or a height; assuming elevation")
    mode["mosaicCrs"] = crs.to_string()
    mode["mosaicBounds"] = [round(v, 1) for v in bounds]
    mode["coverage"] = {"msh": round(msh.coverage, 3) if msh else 0.0, "dem": round(dem.coverage, 3) if dem else 0.0}
    return msh, dem, mode


def add_input_args(ap: argparse.ArgumentParser) -> None:
    """The inputs shared by build_buildings.py and merge_buildings.py."""
    ap.add_argument("--osm", type=Path, default=Path(r"D:\KSAData\raw\osm\starbase_osm_map_20261212.json"))
    ap.add_argument("--msh-dir", type=Path, default=Path(r"D:\KSAData\raw\elevation\usgs_msh"))
    ap.add_argument("--dem-dir", type=Path, default=Path(r"D:\KSAData\raw\elevation\usgs_1m"))
    ap.add_argument("--exclusions", type=Path, default=HERE / "exclusions.json")
    ap.add_argument("--site", default="starbase")
    ap.add_argument("--prefix", default="sb", help="tile id prefix")
    ap.add_argument("--tile-size", type=float, default=250.0)
    ap.add_argument("--keep-outside-dem", action="store_true",
                    help="build footprints with no DEM under them (at Starbase: sheds south of the Rio Grande, "
                         "in Mexico, outside USGS 3DEP coverage) instead of skipping them")
    ap.add_argument("-v", "--verbose", action="store_true")


@dataclasses.dataclass
class Collected:
    """Everything between the OSM extract and the per-building specs (shared with merge_buildings.py)."""

    excl: ExclusionList
    landmark: dict
    site: TangentFrame
    grid: TileGrid
    footprints: list
    specs: list
    report: dict
    replaced_by_parts: list
    dem: object = None       # the 1 m DEM mosaic (rasters.Grid) or None
    msh: object = None


LC39A_RAW = Path(r"D:\KSAData\raw\lc39a")


def site_defaults(ap, args, output_name):
    """Give both builders the same inputs without mixing their output formats."""
    if args.site == "lc39a":
        if args.out == ap.get_default("out"):
            args.out = args.out.parent / output_name
        raw = LC39A_RAW.parent
        for arg, path in dict(osm=raw / "osm/lc39a.json", msh_dir=raw / "lc39a/msh",
                              dem_dir=raw / "lc39a/dem", exclusions=Path(__file__).with_name("lc39a.json"),
                              prefix="lc39a").items():
            if getattr(args, arg) == ap.get_default(arg):
                setattr(args, arg, path)
        for folder in (args.dem_dir, args.msh_dir):
            if not any(folder.glob("*.tif")):
                ap.error(f"Missing LC-39A raster in {folder}")


def collect(args) -> Collected:
    """Footprints, skips, exclusions, building:part replacement, lidar statistics and classification."""
    excl = ExclusionList.load(args.exclusions)
    # What the site's own settings leave out: launch towers and mounts, which the vehicle brings.
    settings = HERE / "sitegen/sites" / f"{args.site}.json"
    if settings.exists():
        removed = json.loads(settings.read_text(encoding="utf-8")).get("removedWays", {})
        for kind in ("way", "relation"):
            for i in removed.get(kind + "s", []):
                excl.ids.setdefault(f"{kind}/{i}", {"type": kind, "id": i, "reason": removed["why"]})
    lm = excl.data["landmark"]
    site = TangentFrame(lm["lat"], lm["lon"])
    grid = TileGrid(site, args.tile_size)
    osm = OsmExtract.load(args.osm)
    msh_set = RasterSet.from_glob(args.msh_dir, "*.tif", "usgs_msh")
    dem_set = RasterSet.from_glob(args.dem_dir, "*.tif", "usgs_1m_dem")

    footprints, osm_stats = osm.footprints()
    # The site's own corrections of the map, where it is wrong about a shape: tags that replace the map's.
    if settings.exists():
        shapes = json.loads(settings.read_text(encoding="utf-8")).get("structureTags", {})
        for fp in footprints:
            if fp.key in shapes:
                fp.tags.update({k: v for k, v in shapes[fp.key].items() if k != "why"})
    if args.site == "lc39a":
        from esbuildings import industrial as industrial_shapes
        footprints.extend(industrial_shapes.pipe_footprints(osm, site))
    report = {"builderVersion": BUILDER_VERSION, "built": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
              "inputs": {"osm": str(args.osm), "mshTiles": len(msh_set.tiles), "demTiles": len(dem_set.tiles),
                         "exclusions": str(args.exclusions)},
              "osm": osm_stats, "skipped": [], "excluded": [], "replacedByParts": [], "outsideDem": []}

    kept = []
    for fp in footprints:
        why = skip_reason(fp)
        if why:
            report["skipped"].append({"key": fp.key, "name": fp.name, "reason": why})
            continue
        why = excl.reason_for(fp)
        if why:
            report["excluded"].append({"key": fp.key, "name": fp.name, "reason": why})
            continue
        kept.append(fp)
    kept, dropped = suppress_outlines_with_parts(kept, site)
    report["replacedByParts"] = [{"key": f.key, "name": f.name, "reason": r} for f, r in dropped]

    # One in-memory 1 m grid per source over the buildings' extent (plus the MSH-mode probe area),
    # in the DEM's projected CRS; every footprint then samples it by index.
    msh, dem, msh_mode = load_lidar(msh_set, dem_set, kept, site)
    report["inputs"]["mshMode"] = msh_mode

    pipes = {}
    if args.site == "lc39a":
        pipes = industrial_shapes.pipe_paths(osm, site, lambda lat, lon: dem.sample_lonlat(lon, lat))
    industrial = osm.landuse_polygons({"industrial", "construction", "railway", "military"})
    specs: list[BuildingSpec] = []
    for fp in kept:
        spec = classify(fp, site, msh, dem, industrial,
                        msh_is_height_above_ground=msh_mode["mode"] == "height_above_ground")
        if args.site == "lc39a":
            if fp.key in ("way/153125071", "way/153125073"):
                spec.kind, spec.roof = "sphere", "round"
            elif fp.tags.get("tower:type") == "launch_tower":
                spec.kind = "tower"
            elif fp.tags.get("man_made") == "pipeline":
                spec.kind = "rack"
                spec.path = pipes.get((fp.osm_id, fp.osm_type))
                if spec.path is None:
                    continue
                spec.ground_navd88 = spec.ground_min_navd88 = float(spec.path[industrial_shapes.pipe_anchor(spec.path), 3])
            elif spec.building == "hangar":
                spec.kind = "hangar"
                if fp.key == "way/475501780":
                    # Brevard roof transect: 24.3 m ridge, 22.9 m at the east eave.
                    spec.roof, spec.roof_height = "gabled", 1.4
        if dem is not None and spec.ground_navd88 is None and not args.keep_outside_dem:
            # No bare earth under it: outside the lidar survey (at Starbase, across the border).
            report["outsideDem"].append({"key": spec.key, "name": spec.name,
                                         "lat": round(spec.centroid_ll[0], 6), "lon": round(spec.centroid_ll[1], 6),
                                         "reason": "no DEM under the footprint (outside USGS 3DEP coverage)"})
            continue
        c = spec.outline_site.centroid
        spec.tile = grid.index_of(c.x, c.y)
        specs.append(spec)
    log.info("%d footprints -> %d buildings (%d skipped, %d excluded, %d outlines replaced by parts, "
             "%d outside the DEM)", len(footprints), len(specs), len(report["skipped"]), len(report["excluded"]),
             len(dropped), len(report["outsideDem"]))
    return Collected(excl, lm, site, grid, footprints, specs, report, dropped, dem, msh)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    add_input_args(ap)
    ap.add_argument("--out", type=Path, default=Path(r"D:\KSAData\buildings\starbase"))
    ap.add_argument("--ground-mode", choices=["relative", "flat"], default="relative",
                    help="relative: each building sits at its DEM ground relative to the DEM ground at the tile "
                         "anchor (real-elevation datum B); flat: every base at 0 (levelled plateau, datum A)")
    args = ap.parse_args(argv)
    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.INFO, format="%(levelname)s %(message)s")
    t0 = time.time()
    site_defaults(ap, args, "lc39a_lod1")
    c = collect(args)
    lm, site, grid, footprints, specs, report, dropped = (
        c.landmark, c.site, c.grid, c.footprints, c.specs, c.report, c.replaced_by_parts)
    dem = c.dem

    tiles_dir = args.out / "tiles"
    tiles_dir.mkdir(parents=True, exist_ok=True)
    for old in tiles_dir.glob("*.glb"):
        old.unlink()   # stale tiles from an earlier run with a different layout
    by_tile: dict[tuple[int, int], list[BuildingSpec]] = collections.defaultdict(list)
    for s in specs:
        by_tile[s.tile].append(s)

    manifest_tiles, validation, shapes = [], [], {}
    for (i, j), tspecs in sorted(by_tile.items()):
        tid = grid.tile_id(args.prefix, i, j)
        anchor = grid.anchor(i, j)
        ground_ref, ground_src = tile_ground_ref(dem, anchor, [s.ground_navd88 for s in tspecs])
        if ground_src != GROUND_AT_ANCHOR:
            log.warning("%s: no DEM at the anchor; groundRef from %s", tid, ground_src)
        lods = []
        bounds_min, bounds_max = np.full(3, np.inf), np.full(3, -np.inf)
        for lod in LODS:
            res = build_tile(tspecs, site, anchor, ground_ref, args.ground_mode, lod, shapes)
            mesh_name = f"EarthStream_{args.site.capitalize()}_{tid}_LOD{lod.lod}"
            fname = f"{tid}_LOD{lod.lod}.glb"
            size = write_glb(tiles_dir / fname, mesh_name, MATERIAL, res.positions, res.normals, res.uvs, res.triangles)
            p, n, uv, t, name = read_glb(tiles_dir / fname)
            v = validate_mesh(p, n, uv, t)
            v.update({"tile": tid, "lod": lod.lod, "flipped_while_building": res.flipped, "name_ok": name == mesh_name})
            validation.append(v)
            if len(p):
                bounds_min = np.minimum(bounds_min, p.min(axis=0))
                bounds_max = np.maximum(bounds_max, p.max(axis=0))
            lods.append({"lod": lod.lod, "file": f"tiles/{fname}", "mesh": mesh_name, "vertices": int(len(p)),
                         "triangles": int(len(t)), "buildings": res.buildings, "bytes": size})
        e0, n0 = i * args.tile_size, j * args.tile_size
        bases = [base_height(s, ground_ref, args.ground_mode)[0] for s in tspecs]
        manifest_tiles.append({
            "id": tid, "i": i, "j": j,
            "anchor": {"lat": round(anchor.lat_deg, 9), "lon": round(anchor.lon_deg, 9)},
            "siteOffsetM": {"east": e0 + 0.5 * args.tile_size, "north": n0 + 0.5 * args.tile_size},
            "groundRef": {"navd88M": None if ground_ref is None else round(ground_ref, 3), "source": ground_src},
            "baseRangeM": [round(min(bases), 2), round(max(bases), 2)],
            "bounds": {"min": [round(float(x), 3) for x in bounds_min], "max": [round(float(x), 3) for x in bounds_max]},
            "radiusM": round(float(np.linalg.norm(np.maximum(np.abs(bounds_min), np.abs(bounds_max)))), 2),
            "buildingCount": len(tspecs),
            "lods": lods,
            "osm": [s.key for s in tspecs],
        })

    manifest = {
        "format": "earthstream-buildings", "version": 1, "builderVersion": BUILDER_VERSION,
        "site": {"name": args.site, "originLandmark": lm["key"], "origin": {"lat": lm["lat"], "lon": lm["lon"]},
                 "tileSizeM": args.tile_size, "planetRadiusM": EARTH_RADIUS_M,
                 "tileGrid": "tile (i, j) covers east [i*size, (i+1)*size), north [j*size, (j+1)*size) on the "
                             "origin's orthographic tangent plane; anchor = tile centre taken back to the sphere"},
        "frame": {"axes": "+X up, +Y east, +Z north (KSA Asmb frame, as LandmarkReference.GetAxesCcf)",
                  "origin": "the anchor on the sphere, at height groundRef; vertices already follow the sphere's "
                            "curvature",
                  "winding": "CCW front faces, glTF convention", "units": "metres"},
        "groundMode": args.ground_mode,
        "heightDatum": "NAVD88 (USGS 3DEP 1 m bare earth). groundRef.navd88M is the DEM ground at the anchor "
                       "(median within 5 m; source 'anchor'), or the median ground of the tile's buildings when "
                       "the anchor has no DEM (source 'buildings').",
        "placement": {
            "relative": "datum B (real elevation): put x = 0 at the game terrain at the anchor, which matches "
                        "the DEM there, or equivalently at R + groundRef + siteDatumOffset along the anchor's up "
                        "axis. For tiles with groundRef.source 'buildings' use the datum form, not the terrain.",
            "flat": "datum A (levelled plateau, plan D3): every base is at x = 0; put x = 0 on the plateau "
                    "surface at the anchor. Do not use 'relative' tiles on a plateau: their bases are up to "
                    "a few metres off it (see tiles[].baseRangeM)."},
        "material": {"name": MATERIAL, "uvLayout": uvlayout.describe()},
        "lodSuggestion": [{"lod": 0, "maxDistanceM": 1500}, {"lod": 1, "maxDistanceM": 8000}],
        "attribution": ["(c) OpenStreetMap contributors, ODbL 1.0 (footprints, heights)",
                        "USGS 3DEP lidar-derived rasters, public domain (heights, ground)"],
        "tiles": manifest_tiles,
    }
    (args.out / "manifest.json").write_text(json.dumps(manifest, indent=1) + "\n", encoding="utf-8")
    write_csv(args.out / "buildings.csv", specs, grid, args.prefix, shapes)

    src = collections.Counter(s.height_source for s in specs)
    kinds = collections.Counter(shapes.get(s.key, s.kind) for s in specs)
    report.update({
        "counts": {"footprints": len(footprints), "buildings": len(specs), "tiles": len(manifest_tiles),
                   "skipped": len(report["skipped"]), "excluded": len(report["excluded"]),
                   "replacedByParts": len(dropped), "outsideDem": len(report["outsideDem"])},
        "heightSources": dict(src), "shapes": dict(kinds),
        "lodTotals": {f"LOD{lod.lod}": {"vertices": sum(t["lods"][lod.lod]["vertices"] for t in manifest_tiles),
                                        "triangles": sum(t["lods"][lod.lod]["triangles"] for t in manifest_tiles)}
                      for lod in LODS},
        "validation": validation,
        "validationProblems": [v for v in validation if v["problems"]],
        "flagged": [{"key": s.key, "name": s.name, "flags": s.flags} for s in specs if s.flags],
        "seconds": round(time.time() - t0, 1),
    })
    (args.out / "report.json").write_text(json.dumps(report, indent=1) + "\n", encoding="utf-8")
    log.info("height sources: %s", dict(src))
    log.info("shapes: %s", dict(kinds))
    log.info("tiles: %d, LOD totals: %s", len(manifest_tiles), report["lodTotals"])
    log.info("validation problems: %d tile-LODs", len(report["validationProblems"]))
    log.info("wrote %s in %.1f s", args.out, time.time() - t0)
    return 0


def write_csv(path: Path, specs: list[BuildingSpec], grid: TileGrid, prefix: str, shapes: dict):
    cols = ["osm", "name", "building", "man_made", "tile", "lat", "lon", "area_m2", "kind", "shape_built",
            "height_m", "min_height_m", "roof_height_m", "height_source", "osm_height_tag", "osm_levels_tag",
            "ndsm_count", "ndsm_p50", "ndsm_p90", "ndsm_p98", "ndsm_max", "ndsm_rejected", "ground_navd88",
            "band", "industrial_area", "flags"]
    with open(path, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(cols)
        for s in sorted(specs, key=lambda s: (s.tile, s.key)):
            nd = s.ndsm
            w.writerow([s.key, s.name, s.building, s.tags.get("man_made", ""), grid.tile_id(prefix, *s.tile),
                        f"{s.centroid_ll[0]:.7f}", f"{s.centroid_ll[1]:.7f}", f"{s.area_m2:.1f}", s.kind,
                        shapes.get(s.key, ""), f"{s.height:.2f}", f"{s.min_height:.2f}", f"{s.roof_height:.2f}",
                        s.height_source, s.tags.get("height", ""), s.tags.get("building:levels", ""),
                        nd.count if nd else "", f"{nd.p50:.2f}" if nd else "", f"{nd.p90:.2f}" if nd else "",
                        f"{nd.p98:.2f}" if nd else "", f"{nd.max:.2f}" if nd else "", nd.rejected if nd else "",
                        f"{s.ground_navd88:.2f}" if s.ground_navd88 is not None else "", s.band.name,
                        int(s.industrial_context), " | ".join(s.flags)])


if __name__ == "__main__":
    sys.exit(main())

"""Give the merged Starbase buildings their materials: the site atlas (research 06 §5.3, milestone M7b).

    D:\\KSAData\\venv\\Scripts\\python.exe tools\\buildings\\texture_buildings.py

merge_buildings.py runs this at its end; run it alone to redo only the materials. It reads the merged set
(--set, default D:\\KSAData\\buildings\\starbase_merged2) and writes, in place:

    trim/<tile>.glb       the merge's own tiles with their trim-band UVs, kept as the source of every rerun
    tiles/<tile>.glb      the same meshes with UVs into the site atlas (vertices split where classes meet)
    materials/            EarthStream_Buildings_Starbase_{Diffuse,Normal,AoRoughMetal}.ktx2 (RGBA8 UNORM, full mip
                          chain, diffuse sRGB-encoded), the same as .png (level 0, the run-time fallback),
                          materials.json (what the mod loads), atlas_preview.jpg
    manifest.json         gains "uvLayout", "materials" and per building "palette" and "material"
    report_materials.json lean estimates, roof sources, wall choices, packing, UV checks

Roof colour comes from the NOAA 2022 25 cm ortho, shifted by the photo's relief displacement (estimated from the
tall buildings' roof edges), or from NAIP 2024 60 cm for buildings put up after the NOAA flight. Walls are a
procedural trim set chosen from the OSM tags, the shape and the roof's brightness (esbuildings/materials.py).
Nothing is fetched.
"""

from __future__ import annotations

import argparse
import collections
import json
import logging
import shutil
import sys
import time
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from esbuildings import atlas as A  # noqa: E402
from esbuildings import materials as MT  # noqa: E402
from esbuildings import trims as TR  # noqa: E402
from esbuildings.geo import TangentFrame  # noqa: E402
from esbuildings.glb import read_glb_meshes, write_glb_meshes  # noqa: E402
from esbuildings.ktx2 import write_ktx2_rgba8  # noqa: E402
from esbuildings.paths import DATA  # noqa: E402
from esbuildings.roofortho import (LeanField, LeanSample, Mosaic, RoofCrop, estimate_lean, luminance,  # noqa: E402
                                   oriented_rect, probe_roof)

UV_LAYOUT = "earthstream-site-atlas-1"
MATERIALS_FORMAT = "earthstream-building-materials"
log = logging.getLogger("texture")

LEAN_MIN_HEIGHT_M = 12.0
LEAN_MIN_AREA_M2 = 150.0
LEAN_MIN_CONTRAST = 2.5
LEAN_MAX_ZERO_RATIO = 0.45
LEAN_OWN_TOLERANCE = 0.12      # own estimate kept when within this of the field (m/m), or the building is tall
LEAN_OWN_HEIGHT_M = 40.0
CROP_MARGIN_M = 1.0
LOD1_CROP_MIN_PX = 96          # far-LOD roofs use the crop only when it is at least this many texels on its short side
MIN_VALID_SHARE = 0.6          # of the roof's pixels, for the photo to count


def tile_is_atlas(path: Path) -> bool:
    import pygltflib as g
    try:
        gl = g.GLTF2().load_binary(str(path))
    except Exception:
        return False
    extras = gl.extras or {}
    return isinstance(extras, dict) and extras.get("uvLayout") == UV_LAYOUT


def stage_sources(set_dir: Path, manifest: dict) -> dict[str, Path]:
    """Per tile, the glb with trim-band UVs. Fresh merge output is copied to trim/ first."""
    trim_dir = set_dir / "trim"
    trim_dir.mkdir(exist_ok=True)
    out = {}
    for t in manifest["tiles"]:
        tile = set_dir / t["file"]
        keep = trim_dir / Path(t["file"]).name
        if tile.exists() and not tile_is_atlas(tile):
            shutil.copy2(tile, keep)
        if not keep.exists():
            raise SystemExit(f"{tile} already has atlas UVs and {keep} is missing: rerun merge_buildings.py")
        out[t["id"]] = keep
    return out


def load_osm_tags(path: Path) -> dict[str, dict]:
    data = json.loads(path.read_text(encoding="utf-8"))
    return {f"{e['type']}/{e['id']}": e.get("tags") or {} for e in data.get("elements", []) if e.get("tags")}


def load_override_polygons(path: Path):
    from shapely.geometry import Polygon
    if not path.exists():
        return []
    data = json.loads(path.read_text(encoding="utf-8"))
    return [(p["name"], Polygon(p["ring_lonlat"])) for p in data.get("polygons", []) if len(p.get("ring_lonlat", [])) >= 3]


def wants_naip(b: dict, overrides) -> str | None:
    """Why a building's roof should come from NAIP 2024 (built after the NOAA flight), or None."""
    from shapely.geometry import Point
    if "post2023" in (b.get("flags") or []):
        return "post2023"
    if "2023" in (b.get("reason") or ""):
        return b["reason"]
    pt = Point(b["anchor"]["lon"], b["anchor"]["lat"])
    for name, poly in overrides:
        if poly.contains(pt):
            return f"inside NAIP override '{name}'"
    return None


# A tall building the 2023 lidar barely saw (LoD1 by "low_lidar_coverage") was not finished when the photos were
# flown: NOAA 2022 shows a car park or a slab where Mega Bay 2 and the Gigabay now stand. Its roof gets a plain colour.
UNPHOTOGRAPHED_MIN_HEIGHT_M = 30.0


def unphotographed(b: dict) -> str | None:
    """Why no photo shows this building's finished roof, or None."""
    if (b.get("source") == "lod1" and "low_lidar_coverage" in (b.get("reason") or "")
            and (b.get("heightM") or 0.0) >= UNPHOTOGRAPHED_MIN_HEIGHT_M):
        return f"{b['heightM']:.0f} m tall but barely in the 2023 lidar: built after the photos"
    return None


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--set", type=Path, default=DATA / "buildings/starbase_merged2")
    ap.add_argument("--osm", type=Path, default=DATA / "raw/osm/starbase_osm_map_20261212.json")
    ap.add_argument("--noaa", type=Path, default=DATA / "raw/imagery/noaa_14632")
    ap.add_argument("--naip", type=Path, default=DATA / "raw/imagery/naip_2024")
    ap.add_argument("--naip-overrides", type=Path,
                    default=HERE.parent / "baker" / "config" / "naip_override_polygons.json")
    ap.add_argument("--review", type=Path, help="Per-building source decisions from prepare_site.py")
    ap.add_argument("--ground", type=Path, help="The site's ground plate (albedo.png of sitegen): the LC-39A deck takes its colours")
    ap.add_argument("--target-mpp", type=float, default=0.25, help="roof crop metres per texel to aim for")
    ap.add_argument("--max-crop-px", type=int, default=1600, help="longest side of one roof crop, texels")
    ap.add_argument("--no-ktx2", action="store_true", help="write PNG only")
    ap.add_argument("-v", "--verbose", action="store_true")
    args = ap.parse_args(argv)
    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.INFO, format="%(levelname)s %(message)s")
    return run(args)


def run(args) -> int:
    t0 = time.time()
    set_dir: Path = args.set
    manifest = json.loads((set_dir / "manifest.json").read_text(encoding="utf-8"))
    material_id = manifest.get("material") or "EarthStream_Buildings_Starbase"
    review = json.loads(args.review.read_text(encoding="utf-8")) if args.review else {}
    sources = stage_sources(set_dir, manifest)
    tags = load_osm_tags(args.osm) if args.osm.exists() else {}
    overrides = load_override_polygons(args.naip_overrides)
    cape = manifest.get("set") == "lc39a"
    noaa = Mosaic("milton2024" if cape else "noaa2022", sorted(p for p in args.noaa.glob("*.tif")))
    naip = Mosaic("naip2024", sorted(p for p in args.naip.glob("*.tif")))
    log.info("imagery: NOAA %d file(s), NAIP %d file(s); %d NAIP override polygons", len(noaa.rasters),
             len(naip.rasters), len(overrides))

    # ---- meshes, by building -----------------------------------------------------------------------------------
    meshes: dict[str, tuple] = {}
    for tid, path in sources.items():
        for name, p, n, uv, t, _, _ in read_glb_meshes(path):
            meshes[name] = (p.astype(np.float64), n.astype(np.float64), uv.astype(np.float64), t)
    buildings = manifest["buildings"]
    problems: list[str] = []

    # ---- per building: imagery source, wall band, roof points ---------------------------------------------------
    info: dict[str, dict] = {}
    for b in buildings:
        key = b["osm"]
        frame = TangentFrame(b["anchor"]["lat"], b["anchor"]["lon"])
        lods = {m["lod"]: meshes.get(m["mesh"]) for m in b["meshes"]}
        if any(v is None for v in lods.values()):
            problems.append(f"{key}: a mesh is missing from the trim tiles")
            continue
        p0, _, uv0, t0_ = lods[0]
        band, cls = MT.triangle_classes(uv0, t0_)
        walls = band[cls == MT.CLS_WALL]
        src_wall = A.SRC_BAND_NAMES[int(np.bincount(walls).argmax())] if len(walls) else None
        if src_wall is None and (cls == MT.CLS_TANK).any():
            src_wall = "tank_skin"
        if src_wall is None and (cls == MT.CLS_CONCRETE).sum() > 0.5 * len(cls):
            src_wall = "concrete"
        shape = b["kind"].split("/")[1]
        tank_like = shape in ("vtank", "htank", "cylinder", "sphere", "rack") or src_wall == "tank_skin"
        rule = review.get(key, {})
        roof_pts = np.concatenate([MT.roof_points(*[lods[l][i] for i in (0, 2, 3)]) for l in lods])
        info[key] = dict(rule=rule, b=b, frame=frame, lods=lods, src_wall=src_wall, tank_like=tank_like, mosaic=None,
                         naip_why=wants_naip(b, overrides), roof_pts=roof_pts, k=(0.0, 0.0), lean={}, probes={})

    # ---- relief displacement, per photo ------------------------------------------------------------------------
    mosaics = [m for m in (noaa, naip) if m.rasters]
    fields = {}
    lean_rows = []
    for mosaic in mosaics:
        samples = []
        for key, d in info.items():
            b = d["b"]
            if (d["rule"].get("skipRoof") or "/tower/" in b["kind"] or len(d["roof_pts"]) < 3
                    or d["rule"].get("only", mosaic.name) != mosaic.name):
                continue
            if d["tank_like"] or b["heightM"] < LEAN_MIN_HEIGHT_M or b["areaM2"] < LEAN_MIN_AREA_M2:
                continue
            if mosaic is noaa and d["naip_why"]:
                continue                  # not there yet when NOAA flew
            if "no foundation (floating part)" in (b.get("flags") or []) or "lattice" in (b.get("reason") or ""):
                continue
            if not bool(mosaic.covers(b["anchor"]["lat"], b["anchor"]["lon"])[0]):
                continue
            est = estimate_lean(mosaic, d["frame"], np.asarray(b["footprint"], float), b["heightM"])
            if est is None:
                continue
            good = est.accepted and est.contrast >= LEAN_MIN_CONTRAST and est.zero_score <= LEAN_MAX_ZERO_RATIO * est.score
            d["lean"][mosaic.name] = est
            lean_rows.append({"osm": key, "name": b["name"], "source": mosaic.name, "heightM": b["heightM"],
                              "k": [round(est.k[0], 4), round(est.k[1], 4)],
                              "shiftM": [round(est.shift_m[0], 2), round(est.shift_m[1], 2)],
                              "contrast": round(est.contrast, 2), "zeroRatio": round(est.zero_score / max(est.score, 1e-9), 2),
                              "used": bool(good)})
            if good:
                samples.append(LeanSample(b["siteEN"][0], b["siteEN"][1], est.k,
                                          min(est.contrast, 6.0) * min(b["heightM"] / 20.0, 3.0)))
        fld = LeanField(samples).robust()
        fields[mosaic.name] = fld
        kept = {(s.east, s.north) for s in fld.samples}
        for row in lean_rows:
            if row["source"] == mosaic.name and row["used"]:
                b = info[row["osm"]]["b"]
                row["inField"] = (b["siteEN"][0], b["siteEN"][1]) in kept
        log.info("lean %s: %d estimates, %d in the field, median k = (%.3f, %.3f)", mosaic.name,
                 sum(1 for r in lean_rows if r["source"] == mosaic.name), len(fld.samples), *fld.global_k)

    def k_for(d: dict, mosaic: Mosaic) -> tuple[float, float]:
        b = d["b"]
        shift = d["rule"].get("shift", {}).get(mosaic.name)
        if shift is not None:
            return tuple(x / b["heightM"] for x in shift)
        k = fields[mosaic.name].at(*b["siteEN"])
        est = d["lean"].get(mosaic.name)
        if est is not None and est.accepted and est.contrast >= LEAN_MIN_CONTRAST:
            close = np.hypot(est.k[0] - k[0], est.k[1] - k[1]) <= LEAN_OWN_TOLERANCE
            if (close or b["heightM"] >= LEAN_OWN_HEIGHT_M) and (b["siteEN"][0], b["siteEN"][1]) in \
                    {(s.east, s.north) for s in fields[mosaic.name].samples}:
                k = est.k
        return k

    # ---- which photo shows each roof ---------------------------------------------------------------------------
    for key, d in info.items():
        if d["tank_like"] or len(d["roof_pts"]) < 3:
            d["source_why"] = "tank: trim"
            continue
        b = d["b"]
        if d["rule"].get("skipRoof"):
            d["source_why"] = d["rule"]["reason"]
            continue
        if not d["rule"].get("only") and (late := unphotographed(b)) is not None:
            d["source_why"] = late
            continue
        order = [naip, noaa] if d["naip_why"] else [noaa, naip]
        fp = np.asarray(b["footprint"], float)
        why = []
        for mosaic in order:
            if d["rule"].get("only", mosaic.name) != mosaic.name:
                continue
            if not mosaic.rasters or not bool(mosaic.covers(b["anchor"]["lat"], b["anchor"]["lon"])[0]):
                continue
            k = k_for(d, mosaic)
            top = MT.displaced_en(np.column_stack([np.full(len(fp), b["heightM"]), fp]), k)
            pr = probe_roof(mosaic, d["frame"], fp, top)
            d["probes"][mosaic.name] = pr
            if pr.no_roof:
                why.append(f"{mosaic.name}: {pr.why}")
                continue
            d["mosaic"], d["k"] = mosaic, k
            why.append(f"{mosaic.name}" + (f" ({d['naip_why']})" if d["naip_why"] and mosaic is naip else ""))
            break
        if d["mosaic"] is None and not why:
            why.append("no imagery")
        d["source_why"] = "; ".join(why)

    # ---- crops: sizes, packing, rendering -----------------------------------------------------------------------
    crops: dict[str, RoofCrop] = {}
    for key, d in info.items():
        if d["mosaic"] is None:
            continue
        disp = MT.displaced_en(d["roof_pts"], d["k"])
        origin, ax, size = oriented_rect(disp, CROP_MARGIN_M)
        crops[key] = RoofCrop(origin, ax, size)

    from esbuildings import cape_plate
    with_plate = cape and bool(args.review)

    def layout(mpp: float):
        slots = [A.Slot(cape_plate.ID, *cape_plate.SLOT)] if with_plate else []
        for key, c in crops.items():
            native = info[key]["mosaic"].native_m
            c.mpp = max(mpp, max(c.size_m) / args.max_crop_px, 0.75 * native)
            w, h = c.px
            slots.append(A.Slot(key, w, h))
        return slots, A.pack_skyline(slots)

    mpp = args.target_mpp
    for _ in range(60):
        slots, ok = layout(mpp)
        if ok:
            break
        mpp *= 1.03
    else:
        raise SystemExit("roof crops do not fit the atlas even at %.2f m/texel" % mpp)
    slot_by_key = {s.key: s for s in slots}
    used = sum(s.outer[0] * s.outer[1] for s in slots)
    log.info("roof crops: %d packed at %.3f m/texel (cap %d texels per side), %.0f%% of the roof region including site artwork",
             len(crops), mpp, args.max_crop_px, 100.0 * used / (A.WIDTH * (A.HEIGHT - A.ROOF_ROW0)))

    palette = A.Palette()
    img = A.AtlasImages.blank()
    A.draw_trims(img)
    rows = []
    for key, d in info.items():
        b = d["b"]
        c = crops.get(key)
        roof_rgb, roof_lum, valid_share = None, None, 0.0
        if c is not None:
            c.render(d["mosaic"], d["frame"])
            pr = d["probes"][d["mosaic"].name]
            roof_rgb, valid_share = pr.rgb, pr.valid_share
            roof_lum = float(luminance(roof_rgb))
        choice = MT.choose(key, b["name"], tags.get(key, {}), b["kind"], b["heightM"], b["areaM2"], d["src_wall"],
                           roof_lum)
        if b["kind"] == "custom/hangar/flat":
            choice.wall, choice.tank = "panel_white", "corr_dark"
        rough, metal = MT.ROOF_ORM[choice.roof_kind]
        if roof_rgb is None:
            roof_rgb = np.asarray(MT.DEFAULT_ROOF_RGB.get(choice.category, (0.6, 0.6, 0.6)))
        cell = palette.add(roof_rgb, rough, metal)
        d.update(choice=choice, cell=cell, roof_rgb=roof_rgb, rough=rough, metal=metal)
        if c is not None:
            A.place_crop(img, slot_by_key[key], c.image.astype(np.float32), c.valid, roof_rgb, rough, metal)
        elif key in slot_by_key:
            s = slot_by_key[key]
            A.place_crop(img, s, np.zeros((s.h, s.w, 3), np.float32), np.zeros((s.h, s.w), bool), roof_rgb, rough, metal)
        rows.append({"osm": key, "name": b["name"], "kind": b["kind"], "wall": choice.wall, "tank": choice.tank,
                     "roof": "trim" if d["tank_like"] else ("crop" if c is not None else "palette"),
                     "roofKind": choice.roof_kind, "category": choice.category,
                     "roofSource": d["mosaic"].name if c is not None else None, "sourceWhy": d["source_why"],
                     "roofRgb": [round(float(x), 3) for x in roof_rgb],
                     "roofLuminance": None if roof_lum is None else round(roof_lum, 3),
                     "validShare": round(valid_share, 3), "k": [round(d["k"][0], 4), round(d["k"][1], 4)],
                     "cropMpp": round(c.mpp, 3) if c is not None else None, "reasons": choice.reasons})
    A.draw_palette(img, palette)

    # ---- remap and write tiles ----------------------------------------------------------------------------------
    by_tile = collections.defaultdict(list)
    for b in buildings:
        by_tile[b["tile"]].append(b)
    uv_problems = []
    tri_counts = collections.Counter()
    slots_list = list(slot_by_key.values())
    for t in manifest["tiles"]:
        out_meshes = []
        for b in sorted(by_tile[t["id"]], key=lambda b: b["osm"]):
            d = info.get(b["osm"])
            if d is None:
                continue
            for m in b["meshes"]:
                p, n, uv, tri = d["lods"][m["lod"]]
                c = crops.get(b["osm"])
                extent = max(b.get("horizontalRadiusM") or 10.0, 1.0)
                if d["tank_like"]:
                    roof = MT.RoofMapping("trim", trim=d["choice"].tank, extent_m=extent)
                elif c is not None and (m["lod"] == 0 or min(slot_by_key[b["osm"]].w, slot_by_key[b["osm"]].h) >= LOD1_CROP_MIN_PX):
                    roof = MT.RoofMapping("crop", crop=c, slot=slot_by_key[b["osm"]], k=d["k"], extent_m=extent)
                else:
                    roof = MT.RoofMapping("palette", palette_uv=palette.uv(d["cell"]), extent_m=extent)
                np_, nn, nuv, nt, counts = MT.remap(p, n, uv, tri, d["choice"], roof)
                for cls, cnt in counts.items():
                    tri_counts[f"L{m['lod']}:{cls}"] += cnt
                probs = MT.uv_region_problems(nuv, nt, slots_list)
                if probs:
                    uv_problems.append({"mesh": m["mesh"], "problems": probs})
                out_meshes.append((m["mesh"], np_, nn, nuv, nt))
                m["vertices"] = int(len(np_))
        if out_meshes:
            size = write_glb_meshes(set_dir / t["file"], out_meshes, material_id,
                                    extras={"tile": t["id"], "set": manifest.get("set"), "uvLayout": UV_LAYOUT},
                                    generator="EarthStream buildings materials")
            t["bytes"] = size
    if uv_problems:
        problems.append(f"{len(uv_problems)} meshes with UVs outside one atlas region")

    # ---- textures -----------------------------------------------------------------------------------------------
    if with_plate:
        ground = None
        if args.ground:
            from PIL import Image
            ground = np.asarray(Image.open(args.ground).convert("RGB"))
        cape_plate.add_plate(set_dir, manifest, slot_by_key[cape_plate.ID], img, ground)
    mat_dir = set_dir / "materials"
    mat_dir.mkdir(exist_ok=True)
    files = {}
    planes = {
        "diffuse": (img.diffuse, "srgb", 1),
        "normal": (img.normal, "normal", A.AUX_DIVISOR),
        "aoRoughMetal": (img.orm, "linear", A.AUX_DIVISOR),
    }
    names = {"diffuse": "Diffuse", "normal": "Normal", "aoRoughMetal": "AoRoughMetal"}
    from PIL import Image
    for plane, (data, kind, div) in planes.items():
        level0 = A.reduce(data, div) if div > 1 else data
        levels = A.mip_chain(level0, kind)
        stem = f"{material_id}_{names[plane]}"
        entry = {"width": int(levels[0].shape[1]), "height": int(levels[0].shape[0]), "levels": len(levels),
                 "encoding": {"srgb": "sRGB values in UNORM (the shader linearises)", "normal": "tangent-space XY in RG",
                              "linear": "R = AO, G = roughness, B = metallic"}[kind]}
        png = mat_dir / f"{stem}.png"
        Image.fromarray(levels[0]).save(png, optimize=False, compress_level=6)
        entry["png"] = png.name
        if not args.no_ktx2:
            k2 = mat_dir / f"{stem}.ktx2"
            entry["ktx2Bytes"] = write_ktx2_rgba8(k2, levels)
            entry["ktx2"] = k2.name
        files[plane] = entry
    prev = Image.fromarray(np.clip(np.round(img.diffuse * 255), 0, 255).astype(np.uint8)).resize((A.WIDTH // 2, A.HEIGHT // 2))
    prev.save(mat_dir / "atlas_preview.jpg", quality=88)

    built = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
    materials = {
        "format": MATERIALS_FORMAT, "version": 1, "built": built, "material": material_id, "uvLayout": UV_LAYOUT,
        "textures": files,
        "atlas": {"width": A.WIDTH, "height": A.HEIGHT, "bandPx": TR.BAND_PX, "trims": [t.key for t in TR.TRIMS],
                  "paletteRow0": A.PALETTE_ROW0, "cellPx": A.CELL_PX, "roofRow0": A.ROOF_ROW0,
                  "wallMetresPerU": A.WALL_METRES_PER_U, "roofMetresPerTexel": round(mpp, 4)},
        "attribution": manifest["attribution"][-1:] if cape else ["NOAA Office for Coastal Management / NGS 2022-23 orthoimagery (public domain)",
                        "USDA NAIP 2024 (public domain)"],
    }
    (mat_dir / "materials.json").write_text(json.dumps(materials, indent=1) + "\n", encoding="utf-8")

    chosen = {r["osm"]: r for r in rows}
    for b in buildings:
        d = info.get(b["osm"])
        if d is None:
            continue
        b["palette"] = [round(x, 6) for x in palette.uv(d["cell"])]
        r = chosen[b["osm"]]
        b["material"] = {"wall": r["wall"], "roof": r["roof"], "roofSource": r["roofSource"]}
    manifest["uvLayout"] = UV_LAYOUT
    manifest["materials"] = {"file": "materials/materials.json", "uvLayout": UV_LAYOUT, "built": built}
    if not cape and not any("NAIP" in a for a in manifest.get("attribution", [])):
        manifest.setdefault("attribution", []).append("NOAA NGS / USDA NAIP imagery (public domain)")
    (set_dir / "manifest.json").write_text(json.dumps(manifest, indent=1) + "\n", encoding="utf-8")

    report = {
        "built": built, "uvLayout": UV_LAYOUT, "seconds": round(time.time() - t0, 1),
        "buildings": len(rows), "crops": len(crops), "roofMetresPerTexel": round(mpp, 4),
        "paletteCells": len(palette.cells),
        "walls": dict(collections.Counter(r["wall"] for r in rows)),
        "roofs": dict(collections.Counter(r["roof"] for r in rows)),
        "roofSources": dict(collections.Counter(r["roofSource"] or "none" for r in rows)),
        "triangles": dict(tri_counts),
        "leanFields": {name: {"samples": len(f.samples), "medianK": [round(x, 4) for x in f.global_k]}
                       for name, f in fields.items()},
        "lean": lean_rows,
        "uvProblems": uv_problems[:50], "uvProblemCount": len(uv_problems),
        "problems": problems,
        "perBuilding": rows,
    }
    (set_dir / "report_materials.json").write_text(json.dumps(report, indent=1) + "\n", encoding="utf-8")
    noaa.close()
    naip.close()
    log.info("walls %s", report["walls"])
    log.info("roofs %s, sources %s", report["roofs"], report["roofSources"])
    log.info("wrote %s in %.1f s; %d problems", set_dir, time.time() - t0, len(problems))
    for p in problems[:10]:
        log.warning("problem: %s", p)
    return 0 if not problems else 1


if __name__ == "__main__":
    sys.exit(main())

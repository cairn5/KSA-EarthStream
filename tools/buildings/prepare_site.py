"""Offline site photo corrections. Originals, game terrain and page caches are never written."""
import argparse
import csv
import hashlib
import json
from pathlib import Path
import shutil
import sys

import numpy as np
from shapely.geometry import Polygon
from scipy import ndimage as ndi
from shapely import contains_xy

from esbuildings.starbase import HALLS, production_hall
from esbuildings.geo import TangentFrame
from esbuildings.rasters import RasterSet, bounds_in_crs
from esbuildings.roofortho import Mosaic
from esbuildings.paths import DATA
import texture_buildings as textures

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "baker"))
from esbaker import cubemap, pages, pack
from esbuildings.ground import make_patch, write_comparison, REGIONS, STEP

ROOT = DATA
# Measured photo displacements (east, north metres) from the Dec 16 comparisons.
# The ground mosaic and the atlas may use different flights over the same object.
CONTROLS = {
    "way/475501780": ("milton2024", [10, 3.5]),      # integration hangar
    "way/984432804": ("naip2024", [-35, 0]),        # Mega Bay
    "way/1174313744": ("naip2024", [-37.5, 1]),       # Mega Bay 2, absent in NOAA
    "relation/20322867": ("naip2024", [-4, -2]),     # more complete Starfactory
}
NO_ROOF = {
    "way/1413320503": "Gigabay missing from both flights",
    "way/1445875980": "open integration tower",
    "way/1445875981": "tower cap",
    "way/569088673": "open service tower",
    "way/1207227015": "Pad B lattice tower",
    "way/1307055677": "Pad B tower cap",
}


def review_site(buildings, raw, cape):
    folders = ("lc39a/msh", "lc39a/dem") if cape else ("elevation/usgs_msh", "elevation/usgs_1m")
    surfaces = [RasterSet.from_glob(raw / folder, "*.tif", folder) for folder in folders]
    if not all(surfaces):
        raise ValueError("Both surface and bare-earth rasters are required")
    lon, lat = np.array([(b["anchor"]["lon"], b["anchor"]["lat"]) for b in buildings]).T
    crs = surfaces[1].first_crs
    bounds = bounds_in_crs(lon.min()-.003, lat.min()-.003, lon.max()+.003, lat.max()+.003, crs)
    top, base = [r.mosaic(crs, bounds) for r in surfaces]
    _, (w, s, e, n), flight = next(r for r in REGIONS["starbase"] if r[0] == "factory")
    decisions = {}
    for b in buildings:
        key = b["osm"]
        if b.get("supplement"):
            continue
        poly = Polygon(b["footprint"]).buffer(0)
        x0, y0, x1, y1 = poly.bounds
        x, y = np.meshgrid(np.arange(x0+.5, x1, 1), np.arange(y0+.5, y1, 1))
        sel = contains_xy(poly.buffer(-.5), x, y)
        frame = TangentFrame(b["anchor"]["lat"], b["anchor"]["lon"])
        lat, lon = frame.unproject_en(x[sel], y[sel])
        z = top.sample_lonlat(lon, lat) - base.sample_lonlat(lon, lat)
        measured = None
        if len(z) >= 8 and np.isfinite(z).mean() >= .8:
            measured = round(float(np.nanpercentile(z, 90)), 2)
        rule = {"lidar90": measured, "reason": "automatic roof probe"}
        if key in CONTROLS:
            photo, shift = CONTROLS[key]
            rule.update(only=photo, shift={photo: shift}, reason="reviewed photo edges")
        elif key in NO_ROOF:
            rule.update(skipRoof=True, reason=NO_ROOF[key])
        elif measured is not None and measured < 3 and b["heightM"] >= 6:
            rule.update(reason="older survey lacks structure; require photo evidence")
        if not cape:
            x, y = b["siteEN"]
            if w < x < e and s < y < n:
                if rule.get("only", flight) != flight:
                    raise ValueError(f"{key}: roof control conflicts with {flight} ground")
                rule["only"] = flight
                if key not in CONTROLS and measured is not None and measured < 3 and b["heightM"] >= 6:
                    rule.update(skipRoof=True, reason=NO_ROOF.get(key, "absent in lidar, no reviewed roof"))
        decisions[key] = rule
    return decisions


def rebuild(work, manifest, body):
    from esbuildings.glb import read_glb_meshes, write_glb_meshes
    from esbuildings.industrial import tower
    from esbuildings.meshbuilder import MeshBuilder, to_ksa
    from esbuildings.validate import validate_mesh
    from esbuildings.geo import curvature_drop

    hall = body["osm"] in HALLS
    tile = next(t for t in manifest["tiles"] if t["id"] == body["tile"])
    path = work / tile["file"]
    variants = {m["mesh"]: m for m in body["meshes"]}
    result = []
    for name, pos, normal, uv, tris, *_ in read_glb_meshes(path):
        if name in variants:
            entry = variants[name]
            mesh = MeshBuilder()
            poly = Polygon(body["footprint"])
            if hall:
                production_hall(mesh, body["osm"], poly, -manifest["plinthM"], body["heightM"], entry["lod"] > 0)
            else:
                tower(mesh, poly, -manifest["plinthM"], 0, body["heightM"], entry["lod"] > 0)
            p, n, uv, tris = mesh.arrays()
            pos, normal = to_ksa(p, n, -curvature_drop(p[:, 0], p[:, 1]))
            pos[:, 0] = np.maximum(pos[:, 0], -manifest["plinthM"])
            problems = validate_mesh(pos, normal, uv, tris)["problems"]
            if problems:
                raise ValueError(problems)
            entry.update(triangles=len(tris), vertices=len(pos))
        result.append((name, pos, normal, uv, tris))
    body["kind"] = "custom/hangar/flat" if hall else "lod1/tower/flat"
    write_glb_meshes(path, result, manifest["material"], extras={"tile": tile["id"], "set": manifest["set"]})


def prepare(site, root=ROOT, raw=None):
    raw = raw if raw is not None else root / "raw"
    src = root / "buildings" / site
    original = (src / "manifest.json").read_bytes()
    manifest = json.loads(original)
    cape = manifest["set"] == "lc39a"
    digest = hashlib.sha256(original).hexdigest().upper()
    dest = src / "prepared" / ("v3" if cape else "v2") / digest
    work = dest.with_name(digest + ".building")
    if dest.exists():
        raise FileExistsError(f"Already prepared: {dest}")
    for folder in ("tiles", "trim"):
        (work / folder).mkdir(exist_ok=True, parents=True)
    for t in manifest["tiles"]:
        name = Path(t["file"]).name
        shutil.copyfile(src / "trim" / name, work / "tiles" / name)
    if not cape:
        for body in manifest["buildings"]:
            if body["osm"] in HALLS or (body["osm"] == "way/1207227015" and "/prism/" in body["kind"]):
                rebuild(work, manifest, body)
    (work / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    rules = review_site(manifest["buildings"], raw, cape)
    rules.update({b["osm"]: {"lidar90": None, "skipRoof": True, "roof": None, "k": [0, 0], "reason": "tower left to the vehicle"}
                  for b in manifest.get("cleared", [])})
    review = work / "review.json"
    review.write_text(json.dumps(rules, indent=1), encoding="utf-8")
    noaa = raw / ("lc39a/noaa" if cape else "imagery/noaa_14632")
    naip = raw / ("lc39a/naip" if cape else "imagery/naip_2024")
    osm = raw / "osm" / ("lc39a.json" if cape else "starbase_osm_map_20261212.json")
    if not any(noaa.glob("*.tif")) or (not cape and not any(naip.glob("*.tif"))):
        raise ValueError("Missing source aerials")
    options = ["--set", str(work), "--osm", str(osm), "--noaa", str(noaa), "--naip", str(naip), "--review", str(review)]
    if cape:
        seed = json.loads((HERE / "sitegen/sites/lc39a.json").read_text(encoding="utf-8"))["seed"]
        ground = root / f"sitegen/lc39a/pbr-{seed}/albedo.png"
        if not ground.exists():
            raise ValueError(f"Bake the ground plate first (tools/buildings/sitegen): {ground}")
        options += ["--ground", str(ground)]
    if textures.main(options):
        raise ValueError("Texture validation failed")
    report = json.loads((work / "report_materials.json").read_text(encoding="utf-8"))
    if report["uvProblemCount"]:
        raise ValueError("Invalid texture coordinates")
    for row in report["perBuilding"]:
        if row["osm"] in rules:
            rules[row["osm"]].update(roof=row["roofSource"], k=row["k"])
    return work, dest, manifest, rules, noaa, naip


def page_range(frame, patch, level):
    left, top = patch.west, patch.north
    bottom, right = top - STEP*patch.alpha.shape[0], left + STEP*patch.alpha.shape[1]
    lat, lon = frame.unproject_en(np.array([left, right, right, left]), np.array([top, top, bottom, bottom]))
    face, u, v = cubemap.latlon_to_face_uv(lat, lon)
    if not np.all(face == face[0]):
        raise ValueError("A site region must fit on one cube face")
    def extent(axis):
        edge = 1 << level
        pad = pages.GUTTER/pages.PAYLOAD
        return range(int(axis.min()*edge-pad), int(axis.max()*edge+pad)+1)
    for y in extent(v):
        for x in extent(u):
            yield pages.Page(int(face[0]), level, x, y)


def sample_page(frame, patch, page, premul, step):
    """Every gutter uses the same geodetic sample points as the adjoining payload."""
    u, v = pages.texel_centre_uv(page)
    lat, lon = cubemap.face_uv_to_latlon(page.face, u, v)
    east, north = frame.project_en(lat, lon)
    indices = [(patch.north-north)/step-.5, (east-patch.west)/step-.5]
    a = ndi.map_coordinates(premul[..., 3], indices, order=1)
    if not np.any(a >= .5/255):
        return None
    result = np.empty((*a.shape, 4), np.float32)
    result[..., 3] = a
    for c in range(3):
        result[..., c] = ndi.map_coordinates(premul[..., c], indices, order=1)
    return result


def pyramid(frame, patches, folder, first=13, last=18):
    """Box filter premultiplied linear RGB and alpha before cube reprojection."""
    mip = [np.dstack((np.power(p.rgb, 2.2)*p.alpha[..., None], p.alpha)) for p in patches]
    count = 0
    step = STEP
    for level in range(last, first-1, -1):
        while step*2 <= pages.texel_size_at_centre_m(level):
            for i, data in enumerate(mip):
                h, w = data.shape[:2]
                data = np.pad(data, ((0, h%2), (0, w%2), (0, 0)))
                mip[i] = data.reshape((h+1)//2, 2, (w+1)//2, 2, 4).mean(axis=(1, 3))
            step *= 2
        candidates = {}
        for i, p in enumerate(patches):
            for page in page_range(frame, p, level):
                candidates.setdefault(page, []).append(i)
        groups = {}
        for page, indices in candidates.items():
            total = None
            for i in indices:
                layer = sample_page(frame, patches[i], page, mip[i], step)
                if layer is not None:
                    total = layer if total is None else total + layer
            if total is None:
                continue
            total[..., :3] = np.power(total[..., :3]/np.maximum(total[..., 3:], 1e-6), 1/2.2)
            rgba = np.clip(np.rint(255*total), 0, 255).astype('uint8')
            rgba[rgba[..., 3] == 0] = 0
            groups.setdefault(page.face, {})[page.key] = pack.encode_page(rgba)
        for face, blobs in groups.items():
            path = folder / f"f{face}/L{level}.pack"
            entries = [(key, len(b), flags) for key, (b, flags) in blobs.items()]
            pack.write_pack(str(path), entries, blobs.__getitem__)
            with pack.PackReader(str(path)) as reader:
                for key in reader.keys():
                    if not reader.page(key)[..., 3].any():
                        raise ValueError(f"empty page {key}")
            print(f"{path.name}: {len(entries)} pages", flush=True)
            count += len(entries)
    if not count:
        raise ValueError("No site imagery corrections")
    return count


def finish(work, dest, manifest, rules, noaa, naip):
    site = manifest["set"]
    frame = TangentFrame(manifest["site"]["origin"]["lat"], manifest["site"]["origin"]["lon"])
    patches = []
    for name, region, source in REGIONS[site]:
        path = naip if source == "naip2024" else noaa
        photo = Mosaic(source, sorted(path.glob("*.tif")))
        try:
            patch = make_patch(frame, manifest["buildings"] + manifest.get("cleared", []), rules, name, region, photo)
        finally:
            photo.close()
        write_comparison(patch, work / (name + ".jpg"))
        patches.append(patch)
        for key in patch.keys:
            rules[key].update(ground=name, groundSource=source)
    (work / "review.json").write_text(json.dumps(rules, indent=1), encoding="utf-8")
    with (work / "review.csv").open("w", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["OSM", "Name", "Model m", "Lidar P90 m", "Roof flight", "Shift E m", "Shift N m",
                         "Ground region", "Ground flight", "Decision"])
        for b in manifest["buildings"]:
            rule = rules.get(b["osm"])
            if rule is None:
                continue
            writer.writerow([b["osm"], b["name"], b["heightM"], rule["lidar90"], rule["roof"],
                             *(round(k*b["heightM"], 2) for k in rule["k"]), rule.get("ground"),
                             rule.get("groundSource"), rule["reason"]])
    ground = work / "ground"
    count = pyramid(frame, patches, ground)
    layer = dict(kind="albedo", name=site + "_ground", minLevel=13, maxLevel=18,
                 attribution="; ".join(manifest["attribution"]), pages=count)
    (ground / "layer.json").write_text(json.dumps(layer, indent=2), encoding="utf-8")
    from compare_sites import compare
    compare(dest.parents[2], work, noaa.parents[1])
    work.rename(dest)
    print(dest, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", choices=["lc39a", "starbase_merged2"])
    parser.add_argument("--root", type=Path, default=ROOT)
    parser.add_argument("--raw", type=Path, help="read surveys and photos from here instead of <root>/raw")
    args = parser.parse_args()
    finish(*prepare(args.site, args.root, args.raw))

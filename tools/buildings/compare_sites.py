"""Compare actual before/after tiles and textures using the offline flat-ground renderer."""
import hashlib
import json
import os
from pathlib import Path
import sys

import numpy as np
from PIL import Image
from shapely import contains_xy

from preview_materials import (Mosaic, View, load_scene, render, srgb_to_linear, linear_to_srgb)
from texture_buildings import load_override_polygons
from esbuildings.paths import prepared_key

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "baker"))
from esbaker import cubemap, pack, pages


def scene_data(folder):
    scene = load_scene(folder, stock_pad=True)
    path = folder / "materials"
    tex = json.loads((path / "materials.json").read_text(encoding="utf-8"))["textures"]
    def plane(key):
        return np.asarray(Image.open(path / tex[key]["png"]).convert("RGB"), np.float32) / 255
    return scene, srgb_to_linear(plane("diffuse")), plane("aoRoughMetal")


def sample_pack(reader, lat, lon, rgb, level):
    """Read the nearest texel from each payload, never sampling a neighbour's gutter."""
    _, u, v = cubemap.latlon_to_face_uv(lat, lon)
    n = 1 << level
    x, y = (np.floor(a*n*pages.PAYLOAD).astype(int) for a in (u, v))
    keys = (y//pages.PAYLOAD)*n + x//pages.PAYLOAD
    for key in reader.keys():
        page = pages.Page.from_key(key)
        mask = keys == page.y*n + page.x
        if not mask.any():
            continue
        data = reader.page(key)[y[mask]%pages.PAYLOAD+pages.GUTTER, x[mask]%pages.PAYLOAD+pages.GUTTER] / 255
        a = data[:, 3:]
        rgb[mask] = linear_to_srgb(srgb_to_linear(rgb[mask])*(1-a) + srgb_to_linear(data[:, :3])*a)


def compare(original, prepared, raw, width=800):
    import matplotlib.pyplot as plt
    before, after = scene_data(original), scene_data(prepared)
    frame = before[0][1]
    cape = before[0][0]["set"] == "lc39a"
    views = ([
        View("Integration hangar", (116, -558, 142), (6, -465, 9), 54),
        View("East pad", (557, -237, 285), (305, 6, 61), 52),
        View("Western tank farm", (-295, 149, 105), (-387, 224, 7), 53)
    ] if cape else [
        View("Mega Bay", (-3610, -1105, 128), (-3405, -1040, 48), 55),
        View("Starfactory", (-2950, -1445, 500), (-3200, -955, 38), 54),
        View("Gigabay", (-3510, -1390, 200), (-3304, -1164, 59), 47)
    ])
    noaa = Mosaic("noaa", sorted((raw / ("lc39a/noaa" if cape else "imagery/noaa_14632")).glob("*.tif")))
    naip = Mosaic("naip", [] if cape else sorted((raw / "imagery/naip_2024").glob("*.tif")))
    overrides = [] if cape else load_override_polygons(HERE.parent / "baker/config/naip_override_polygons.json")
    fig, axes = plt.subplots(len(views), 2, figsize=(14, 12.7), layout="constrained")
    try:
        with pack.PackReader(str(prepared / "ground/f3/L16.pack")) as reader:
            for row, view in enumerate(views):
                cx, cy, _ = view.target
                size = (width, width*9//16)
                reach = 950 if view.eye[2] > 350 else 565
                bounds = (cx-reach, cy-reach, cx+reach, cy+reach)
                mpp = 1 if reach > 600 else .75
                x, y = np.meshgrid(np.arange(cx-reach, cx+reach, mpp), np.arange(cy+reach, cy-reach, -mpp))
                lat, lon = frame.unproject_en(x, y)
                rgb, good = noaa.sample(lat, lon)
                if overrides:
                    use = ~good
                    for _, poly in overrides:
                        use |= contains_xy(poly, lon, lat)
                    pixels, valid = naip.sample(lat[use], lon[use])
                    rgb[use] = np.where(valid[:, None], pixels, rgb[use])
                    good[use] |= valid
                rgb[~good] = .55
                for col, scene in enumerate([before, after]):
                    if col:
                        sample_pack(reader, lat, lon, rgb, 16)
                    # Matched light for both sides. Keep white aerial roofs below clipping
                    # (upward diffuse is 0.55 ambient plus 0.82 times the sun gain).
                    img = render(view, *scene, rgb, bounds, mpp, size, ss=1, sun_gain=.65)
                    ax = axes[row, col]
                    ax.imshow(img)
                    ax.set_title(view.name + ("  /  prepared" if col else "  /  original"), fontsize=12)
                    ax.axis("off")
                print(view.name, flush=True)
    finally:
        noaa.close()
        naip.close()
    fig.supxlabel("Offline, flat terrain, no live shadows  |  NOAA NGS / USDA NAIP / USGS 3DEP / (c) OpenStreetMap contributors (ODbL)", fontsize=10)
    fig.savefig(prepared / "comparison.jpg", dpi=120, pil_kwargs={"quality": 94})
    plt.close(fig)


if __name__ == "__main__":
    root = Path(os.environ.get("EARTHSTREAM_DATA") or "D:/KSAData")
    for site in sys.argv[1:] or ["lc39a", "starbase_merged2"]:
        original = root / "buildings" / site
        key = prepared_key((original / "manifest.json").read_bytes())
        compare(original, original / "prepared" / ("v3" if original.name == "lc39a" else "v2") / key, root / "raw")

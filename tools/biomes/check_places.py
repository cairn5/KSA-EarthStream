"""Says what would stand at real places: biome from mod/Biomes/biome_map.png, heights from the Meta/WRI canopy map (CC BY
4.0), open ground from ESA WorldCover 2021 (CC BY 4.0). Reads about 1 MB a place over the network.

    python tools/biomes/check_places.py            prints a markdown table

Counts are places on the mod's plant grids (trees every 10 m, shrubs every 4 m) in a square of --size metres.
"""
import argparse
import math
import tomllib
from pathlib import Path

import numpy as np
import rasterio
from PIL import Image
from rasterio.windows import Window

HERE = Path(__file__).parent
CHM = "/vsicurl/https://dataforgood-fb-data.s3.amazonaws.com/forests/v1/alsgedi_global_v6_float/chm/{}.tif"
WC = "/vsicurl/https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/ESA_WorldCover_10m_2021_v200_{}_Map.tif"
CLASSES = {10: "trees", 20: "shrub", 30: "grass", 40: "crops", 50: "built", 60: "bare", 70: "snow", 80: "water", 90: "marsh",
           95: "mangrove", 100: "moss", 0: "no data"}
OPEN = (20, 30, 90, 95, 100)      # open ground that may carry low scrub
TREE_GRID, SHRUB_GRID = 10.0, 4.0
PLACES = [("Boca Chica", 25.996, -97.154), ("Boca Chica, 5 km inland", 25.98, -97.21), ("Cape Canaveral, LC-39A", 28.608, -80.604),
          ("Merritt Island, 6 km inland", 28.60, -80.67), ("London (Hyde Park)", 51.508, -0.163), ("Houston (Memorial Park)", 29.765, -95.44),
          ("Vandenberg, SLC-4", 34.632, -120.611), ("Amazon", -3.5, -62.0), ("Sahara", 23.0, 10.0), ("Finland", 64.05, 27.1),
          ("Kourou, ELA-3", 5.239, -52.768),
          ("Ocala National Forest", 29.15, -81.65), ("Piney Woods (Sam Houston forest)", 30.55, -95.35), ("Kagoshima, south Japan", 31.70, 130.45)]


def canopy(lat, lon, half):
    n = 2 ** 25
    x = (lon + 180) / 360 * n
    y = (0.5 - math.log(math.tan(math.pi / 4 + math.radians(lat) / 2)) / (2 * math.pi)) * n
    tx, ty = int(x) // 65536, int(y) // 65536
    key = "".join(str((tx >> i & 1) + 2 * (ty >> i & 1)) for i in range(8, -1, -1))
    r = int(half / (40075016.7 / n * math.cos(math.radians(lat))))
    with rasterio.open(CHM.format(key)) as d:
        return d.read(1, window=Window(int(x) % 65536 - r, int(y) % 65536 - r, 2 * r, 2 * r), boundless=True, fill_value=0)


def cover(lat, lon, half, shape):
    la, lo = math.floor(lat / 3) * 3, math.floor(lon / 3) * 3
    name = f"{'N' if la >= 0 else 'S'}{abs(la):02d}{'E' if lo >= 0 else 'W'}{abs(lo):03d}"
    dy, dx = half / 111320, half / 111320 / math.cos(math.radians(lat))
    with rasterio.open(WC.format(name)) as d:
        w = rasterio.windows.from_bounds(lon - dx, lat - dy, lon + dx, lat + dy, d.transform)
        return d.read(1, window=w, out_shape=shape, boundless=True, fill_value=0)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--size", type=float, default=2000)
    half = ap.parse_args().size / 2
    table = tomllib.loads((HERE / "biomes.toml").read_text(encoding="utf-8"))
    ids = np.array(Image.open(HERE.parents[1] / "mod" / "Biomes" / "biome_map.png"))
    area = (2 * half) ** 2
    print("| Place | Biome | Land cover | Low scrub | Trees | Plants that would stand there |\n|---|---|---|---:|---:|---|")
    for place, lat, lon in PLACES:
        biome = table["biome"][str(ids[int((90 - lat) * 20), int((lon + 180) * 20)])]
        h = canopy(lat, lon, half)
        c = cover(lat, lon, half, h.shape)
        low, small, tall = (h >= 1) & (h < 3), (h >= 3) & (h < 8), h >= 8
        wet = c == table["mangrove"]["worldcover"]
        ground = (h < 1) & np.isin(c, OPEN)
        plants, n = {}, {"low": 0, "small": 0, "tall": 0}
        for b, m in ((biome, ~wet), (table["biome"][str(table["mangrove"]["biome"])], wet)):
            here = {"low": area / SHRUB_GRID ** 2 * ((low & m).mean() + b["ground"] * (ground & m).mean()),
                    "small": area / TREE_GRID ** 2 * (small & m).mean(), "tall": area / TREE_GRID ** 2 * (tall & m).mean()}
            for kind, count in here.items():
                total = sum(b[kind].values())
                n[kind] += count if total else 0
                for p, share in b[kind].items():
                    plants[p] = plants.get(p, 0) + count * share / total
        v, k = np.unique(c, return_counts=True)
        top = ", ".join(f"{CLASSES[int(a)]} {100 * b / c.size:.0f} %" for b, a in sorted(zip(k, v), reverse=True)[:3])
        what = ", ".join(f"{p.replace('_', ' ')} {m:,.0f}" for p, m in sorted(plants.items(), key=lambda q: -q[1]) if m >= 1)
        print(f"| {place} | {biome['name']} | {top} | {n['low']:,.0f} | {n['small'] + n['tall']:,.0f} | {what or 'nothing'} |")


main()

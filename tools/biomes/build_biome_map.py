"""Makes mod/Biomes/biome_map.png and biomes.json from the RESOLVE Ecoregions 2017 shapefile and biomes.toml.

    python tools/biomes/build_biome_map.py --shp D:/KSAData/biomes/ecoregions/x/Ecoregions2017.shp

Source: https://storage.googleapis.com/teow2016/Ecoregions2017.zip (CC BY 4.0; every record says so in its LICENSE field).
The map is 7200 x 3600, 0.05 degrees a cell, north up from (-180, 90), one byte a cell: the biome id of biomes.toml. Sea
and the regions marked -1 take the biome of the nearest land, so a coast never falls between two cells.
"""
import argparse
import json
import re
import tomllib
from pathlib import Path

import numpy as np
from PIL import Image
from scipy.ndimage import distance_transform_edt

from ecoregions import rasterize, read_dbf

HERE = Path(__file__).parent
OUT = HERE.parents[1] / "mod" / "Biomes"
PER_DEGREE = 20
COLOURS = [(235, 235, 235), (90, 150, 70), (40, 95, 80), (190, 200, 110), (170, 140, 60), (20, 110, 40), (215, 175, 80),
           (235, 215, 165), (230, 110, 160), (70, 150, 170), (170, 180, 200), (200, 90, 60), (45, 125, 95), (130, 175, 60)]


def classify(table, records, index):
    """Ecoregion record index grid -> biome id grid, -1 at sea and where a neighbour decides."""
    h, w = index.shape
    lat = 90 - (np.arange(h) + 0.5) / PER_DEGREE
    lon = (np.arange(w) + 0.5) / PER_DEGREE - 180
    number = [int(float(r["BIOME_NUM"])) for r in records]
    base = np.array([table["resolve"][str(n)] for n in number] + [-1])     # index -1 reads the last entry: sea
    out = base[index]
    for rule in table["rule"]:
        hit = [("resolve" not in rule or number[i] == rule["resolve"])
               and ("name" not in rule or re.search(rule["name"], r["ECO_NAME"]) is not None) for i, r in enumerate(records)]
        if not any(hit):
            raise SystemExit(f"rule matches no ecoregion: {rule}")
        m = np.array(hit + [False])[index]
        (a, b), (c, d) = rule.get("lat", (-90, 90)), rule.get("lon", (-180, 180))
        m &= ((lat >= a) & (lat <= b))[:, None] & ((lon >= c) & (lon <= d))[None, :]
        out[m] = rule["biome"]
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--shp", required=True)
    shp = Path(ap.parse_args().shp)
    table = tomllib.loads((HERE / "biomes.toml").read_text(encoding="utf-8"))
    records = read_dbf(shp.with_suffix(".dbf"))
    assert {r["LICENSE"] for r in records} == {"CC-BY 4.0"}
    biome = classify(table, records, rasterize(shp, list(range(len(records))), PER_DEGREE))
    land = biome >= 0
    _, (r, c) = distance_transform_edt(~land, return_indices=True)
    ids = biome[r, c].astype(np.uint8)
    OUT.mkdir(parents=True, exist_ok=True)
    im = Image.fromarray(ids, "P")
    im.putpalette([v for rgb in COLOURS for v in rgb])
    im.save(OUT / "biome_map.png", optimize=True)
    (OUT / "biomes.json").write_text(json.dumps({
        "source": f"RESOLVE Ecoregions 2017 (Dinerstein et al. 2017, doi:10.1093/biosci/bix014), CC BY 4.0, changed: grouped into {len(table['biome'])} biomes",
        "map": {"file": "biome_map.png", "cellsPerDegree": PER_DEGREE, "west": -180, "north": 90},
        "plants": table["plants"],
        "mangrove": table["mangrove"],
        "biomes": table["biome"],
    }, indent=1) + "\n", encoding="utf-8")
    area = np.cos(np.radians(90 - (np.arange(ids.shape[0]) + 0.5) / PER_DEGREE))[:, None] * land
    for k, b in table["biome"].items():
        print(f"{k:>2} {b['name']:34} {100 * (area * (ids == int(k))).sum() / area.sum():5.1f} % of land")
    print((OUT / "biome_map.png").stat().st_size // 1024, "KB")


main()

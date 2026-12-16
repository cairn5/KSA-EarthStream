"""python -m pytest tools/biomes    (no network, no source data: checks what is in the repository)"""
import json
import re
import struct
import tomllib
from pathlib import Path

import numpy as np
import pytest
from PIL import Image

HERE = Path(__file__).parent
MOD = HERE.parents[1] / "mod"
TABLE = tomllib.loads((HERE / "biomes.toml").read_text(encoding="utf-8"))
MAP = np.array(Image.open(MOD / "Biomes" / "biome_map.png"))


def biome(lat, lon):
    return int(MAP[int((90 - lat) * 20), int((lon + 180) * 20)])


@pytest.mark.parametrize("place, lat, lon, expected", [
    ("Boca Chica", 25.996, -97.154, 11), ("LC-39A", 28.608, -80.604, 8), ("London", 51.5, -0.12, 1), ("Houston", 29.76, -95.37, 12),
    ("Vandenberg", 34.742, -120.57, 4), ("Amazon", -3.5, -62, 5), ("Sahara", 23, 10, 7), ("Finland", 64, 27, 2), ("Kourou", 5.239, -52.768, 5),
    ("Serengeti", -2.3, 34.8, 6), ("South Pole", -89.9, 0, 0)])
def test_places(place, lat, lon, expected):
    assert biome(lat, lon) == expected, place


def test_palms_only_in_florida_and_always_few():
    for k, b in TABLE["biome"].items():
        for kind in ("low", "small", "tall"):
            share = b[kind].get("palm", 0) / (sum(b[kind].values()) or 1)
            assert share == 0 or (k == "8" and share <= 0.2)
    rows, cols = np.nonzero(MAP == 8)
    assert 24 <= 90 - rows.max() / 20 and 90 - rows.min() / 20 <= 31 and cols.max() / 20 - 180 < -70


def test_table_names_real_plants_and_json_matches():
    sheet = json.loads((MOD / "Biomes" / "biomes.json").read_text(encoding="utf-8"))
    assert sheet["biomes"] == TABLE["biome"] and sheet["plants"] == TABLE["plants"]
    used = {p for b in TABLE["biome"].values() for kind in ("low", "small", "tall") for p in b[kind]}
    assert used == set(TABLE["plants"])
    assert set(np.unique(MAP)) <= {int(k) for k in TABLE["biome"]}
    ids = re.findall(r'<ClutterObject Id="EarthStream_(\w+)"', (MOD / "BiomePlantsAssets.xml").read_text(encoding="utf-8"))
    assert set(ids) == set(TABLE["plants"])


def test_every_plant_has_four_meshes_each_lighter_than_the_last():
    b = (MOD / "Meshes" / "Biomes" / "BiomePlants.glb").read_bytes()
    doc = json.loads(b[20:20 + struct.unpack("<I", b[12:16])[0]])
    count = {m["name"]: doc["accessors"][m["primitives"][0]["indices"]]["count"] // 3 for m in doc["meshes"]}
    for p in TABLE["plants"]:
        n = [count[f"EarthStream_{p}_Lod{k}"] for k in range(4)]
        assert n == sorted(n, reverse=True) and n[0] <= 1500 and n[3] == 8

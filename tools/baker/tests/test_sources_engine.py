"""Source decoders (Landsat crop, GIBS tiles) and the engine's incremental bake."""
import json
import os

import numpy as np
import pytest
import rasterio
from affine import Affine
from PIL import Image

from esbaker import engine, pack
from esbaker.layers import Layer, discover_sources
from esbaker.pages import page_key
from esbaker.sources import GibsTileSource, ReflectanceSource


def write_landsat_tile(d, lon0, lat0, px=0.0025, overlap=2, value=1000, nodata=0):
    """A 1x1 degree tile with `overlap` extra pixels on every side, like the OLM tiles."""
    n = int(round(1 / px)) + 2 * overlap
    t = Affine(px, 0, lon0 - overlap * px, 0, -px, lat0 + 1 + overlap * px)
    os.makedirs(d, exist_ok=True)
    data = np.full((n, n), value, np.uint16)
    data[:, : n // 4] = nodata           # western quarter is "water"
    for band, scale in (("red", 1.0), ("green", 0.8), ("blue", 0.6)):
        with rasterio.open(os.path.join(d, f"{band}.tif"), "w", driver="GTiff", width=n, height=n, count=1,
                           dtype="uint16", crs="EPSG:4326", transform=t, nodata=nodata) as ds:
            ds.write((data * scale).astype(np.uint16), 1)
    return n


def test_landsat_overlap_is_cropped_to_the_degree_cell(tmp_path):
    d = str(tmp_path / "098W_25N")
    write_landsat_tile(d, -98.0, 25.0)
    src = ReflectanceSource("098W_25N", [os.path.join(d, f"{b}.tif") for b in ("red", "green", "blue")], 1e-4)
    assert (src.width, src.height) == (400, 400)
    lon0, lat0 = src.transform @ (0, 0)
    lon1, lat1 = src.transform @ (src.width, src.height)
    assert (lon0, lat0, lon1, lat1) == pytest.approx((-98.0, 26.0, -97.0, 25.0), abs=1e-9)
    px = src.read(0, 0, 4, 0, 400)
    assert np.all(px[:, :98, 3] == 0)                       # nodata -> transparent
    assert px[0, 200, 3] == 1 and px[0, 200, 0] == pytest.approx(0.1)


def test_gibs_tile_georeference_and_decode(tmp_path):
    row, col = 26, 36
    arr = np.zeros((512, 512), np.uint8)
    arr[100, 200] = 255
    path = tmp_path / f"{row}_{col}.png"
    Image.fromarray(arr).save(path)
    src = GibsTileSource("t", str(path), row, col)
    lon_w, lat_n = src.transform @ (0, 0)
    assert lon_w == pytest.approx(-180 + col * 2.25) and lat_n == pytest.approx(90 - row * 2.25)
    lon_e, lat_s = src.transform @ (512, 512)
    assert lon_e - lon_w == pytest.approx(2.25) and lat_n - lat_s == pytest.approx(2.25)
    px = src.read(0, 100, 101, 199, 202)
    assert px[0, 1, 0] == pytest.approx(1.0) and px[0, 0, 0] == 0 and np.all(px[..., 3] == 1)
    # Discovery parses row_col names and ignores partial downloads.
    (tmp_path / "26_37.png.part").write_bytes(b"")
    found = discover_sources("n", {"source_type": "gibs", "glob": "*.png"}, {"raw": str(tmp_path)})
    assert [s.name for s in found] == ["gibs_26_36"]


def test_coverage_rects_exactly_cover_keys():
    pts = {(3, 3), (4, 3), (5, 3), (3, 4), (4, 4), (5, 4), (9, 4), (4, 5)}
    keys = [page_key(3, 10, x, y) for x, y in pts]
    rects = engine.coverage_rects(keys)
    covered = set()
    for r in rects:
        for y in range(r["y0"], r["y1"] + 1):
            for x in range(r["x0"], r["x1"] + 1):
                assert (x, y) not in covered
                covered.add((x, y))
    assert covered == pts
    assert {"level": 10, "face": 3, "x0": 3, "y0": 3, "x1": 5, "y1": 4} in rects


def test_incremental_bake(tmp_path):
    """Second run reuses everything; a new tile only rebakes pages that can see it."""
    raw = tmp_path / "raw"
    paths = {"raw": str(raw), "pyramid": str(tmp_path / "pyr"), "work": str(tmp_path / "work"),
             "previews": str(tmp_path / "prev")}
    cfg = {"kind": "albedo", "encoding": "reflectance", "source_type": "reflectance",
           "glob": "tiles/*", "bands": ["red", "green", "blue"], "scale": 1e-4,
           "min_level": 4, "max_level": 6, "priority": 10, "attribution": "t", "licence": "t", "max_sub": 4,
           "tone": {"gain": 3.0, "black": [0, 0, 0], "knee": 0.8, "exposure_gamma": 1.0}}
    write_landsat_tile(str(raw / "tiles" / "098W_25N"), -98.0, 25.0, px=0.01)

    def run():
        layer = Layer("t", cfg, paths, sources=discover_sources("t", cfg, paths))
        return engine.bake_layer(layer, workers=2)

    r1 = run()
    assert r1["baked"] > 0 and r1["pages"] > 0
    r2 = run()
    assert r2["baked"] == 0 and r2["reused"] == r1["pages"]
    write_landsat_tile(str(raw / "tiles" / "090W_25N"), -90.0, 25.0, px=0.01)   # far to the east
    r3 = run()
    assert 0 < r3["baked"] < r1["planned"] + r3["planned"]
    assert r3["reused"] > 0
    meta = json.load(open(tmp_path / "pyr" / "t" / "layer.json"))
    assert meta["format"] == "rgba8-deflate" and meta["pageSize"] == 256 and meta["gutter"] == 8
    cov = json.load(open(tmp_path / "pyr" / "t" / "coverage.json"))
    n_cov = sum((c["x1"] - c["x0"] + 1) * (c["y1"] - c["y0"] + 1) for c in cov)
    assert n_cov == r3["pages"]
    # Every page decodes, and water (nodata) came out transparent somewhere.
    saw_transparent = False
    for f in os.listdir(tmp_path / "pyr" / "t" / "f3"):
        with pack.PackReader(str(tmp_path / "pyr" / "t" / "f3" / f)) as r:
            for k in r.keys():
                page = r.page(k)
                saw_transparent |= bool((page[..., 3] == 0).any())
    assert saw_transparent

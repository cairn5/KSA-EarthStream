"""Offline tests for the clutter mask baker (research 05 section 7, item 3)."""
import os

import numpy as np
import pytest
import rasterio
from affine import Affine
from rasterio.crs import CRS

from esbaker import cubemap
from esbaker.sources import RGB8Source
from esclutter import bake, maskfile, preview, rasters, vegindex
from esclutter import grid as mg


def test_smoothstep_matches_glsl():
    x = np.array([-1.0, 0.1, 0.2, 0.35, 0.5, 2.0], np.float32)
    s = vegindex.smoothstep(0.1, 0.5, x)
    t = np.clip((x - 0.1) / 0.4, 0, 1)
    assert np.allclose(s, t * t * (3 - 2 * t))
    assert s[0] == 0 and s[-1] == 1


def test_ndvi_water_and_vegetation():
    red = np.array([40, 60, 200], np.uint8)
    nir = np.array([10, 180, 210], np.uint8)
    n = vegindex.ndvi(red, nir)
    assert n[0] < 0          # water: NIR below red
    assert n[1] > 0.4        # vegetation
    assert abs(n[2]) < 0.05  # bright sand / roof
    p = rasters.IndexParams(kind="ndvi", lo=0.08, hi=0.28)
    v = p.veg(n)
    assert v[0] == 0 and v[2] == 0 and v[1] == 1


def test_block_mean_handles_partial_blocks():
    a = np.arange(10, dtype=np.float32).reshape(2, 5)
    m = vegindex.block_mean(a, 2)
    assert m.shape == (1, 3)
    assert np.allclose(m[0], [(0 + 1 + 5 + 6) / 4, (2 + 3 + 7 + 8) / 4, (4 + 9) / 2])


def test_quantile_fit_recovers_linear_map():
    rng = np.random.default_rng(1)
    x = rng.normal(-0.2, 0.3, 50_000)
    g, o = vegindex.quantile_fit(x, 1.1 * x + 0.17)
    assert abs(g - 1.1) < 1e-3 and abs(o - 0.17) < 1e-3


def test_mask_file_round_trip(tmp_path):
    rng = np.random.default_rng(2)
    data = rng.integers(0, 256, (21, 37, 2), dtype=np.uint8)
    m = maskfile.Mask(3, 14, 1717983, 999529, data)
    p = str(tmp_path / "clutter_L14.esmk")
    size = maskfile.write_mask(p, m)
    assert size == os.path.getsize(p)
    with open(p, "rb") as f:
        head = f.read(36)
    assert head[:4] == b"ESCM"
    back = maskfile.read_mask(p)
    assert (back.face, back.level, back.x0, back.y0, back.width, back.height) == (3, 14, 1717983, 999529, 37, 21)
    assert np.array_equal(back.data, data)


def test_mask_file_rejects_bad_rectangles(tmp_path):
    with pytest.raises(ValueError):
        maskfile.write_mask(str(tmp_path / "x.esmk"), maskfile.Mask(3, 2, 958, 0, np.zeros((4, 4, 2), np.uint8)))
    with pytest.raises(ValueError):
        maskfile.write_mask(str(tmp_path / "y.esmk"), maskfile.Mask(3, 2, 0, 0, np.zeros((4, 4, 3), np.uint8)))


def test_olm_a_lands_in_the_expected_texel():
    # format.md test vector: OLM-A on face 3 at about (0.437, 0.254).
    face, u, v = cubemap.latlon_to_face_uv(25.9967, -97.1544)
    assert int(face) == 3
    n = 240 << 14
    i, j = int(np.floor(float(u) * n)), int(np.floor(float(v) * n))
    g = mg.Grid(3, 14, i - 5, j - 7, 20, 20)
    lat, lon = g.latlon(5, 7)
    back = cubemap.latlon_to_face_uv(lat, lon)
    assert abs(float(back[1]) * n - (i + 0.5)) < 1e-6 and abs(float(back[2]) * n - (j + 0.5)) < 1e-6
    # The texel centre is within half a texel (~1.4 m) of OLM-A.
    assert abs(float(u) * n - (i + 0.5)) <= 0.5 and abs(float(v) * n - (j + 0.5)) <= 0.5


def test_control_interpolation_is_exact_for_linear_fields():
    cy = mg.control_positions(20)
    cx = mg.control_positions(30)
    ctrl = 3.0 * cy[:, None] + 2.0 * cx[None, :] + 1.0
    py = np.linspace(-0.4, 19.4, 13)
    px = np.linspace(-0.4, 29.4, 17)
    out = mg.interp_control(ctrl, cy, cx, py, px)
    assert np.allclose(out, 3.0 * py[:, None] + 2.0 * px[None, :] + 1.0)


def _synthetic_aerial(path, width=64, height=64):
    """A 4-band WGS84 GeoTIFF near Starbase: left half water, right half vegetation, top-right quarter sand."""
    red = np.full((height, width), 60, np.uint8)
    nir = np.full((height, width), 20, np.uint8)        # water
    nir[:, width // 2:] = 200                           # vegetation
    red[: height // 2, width // 2:] = 200               # sand: red ~ nir
    nir[: height // 2, width // 2:] = 205
    t = Affine.translation(-97.16, 26.0) @ Affine.scale(1e-5, -1e-5)  # ~1 m pixels
    with rasterio.open(path, "w", driver="GTiff", width=width, height=height, count=4, dtype="uint8",
                       crs=CRS.from_epsg(4326), transform=t) as ds:
        ds.write(red, 1)
        ds.write(red, 2)
        ds.write(red, 3)
        ds.write(nir, 4)
    return t


def test_density_of_synthetic_tile(tmp_path):
    path = str(tmp_path / "synthetic.tif")
    t = _synthetic_aerial(path)
    src = RGB8Source("synthetic", path)
    params = rasters.IndexParams(kind="ndvi", lo=0.08, hi=0.28, k=2)
    vr = rasters.build(src, params, str(tmp_path / "work"), log=lambda *_: None)
    # Bottom-right quadrant (rows 32..64, cols 32..64) is vegetation, left half water, top-right sand.
    v, c = vr.sample(np.array([48.0, 16.0, 48.0, 32.0]), np.array([48.0, 48.0, 16.0, 48.0]))
    assert c[0] == pytest.approx(1.0) and v[0] == pytest.approx(1.0)
    assert v[1] == pytest.approx(0.0)
    assert v[2] == pytest.approx(0.0)
    assert v[3] == pytest.approx(0.5, abs=0.01)   # on the water/vegetation boundary: half vegetated
    # Outside the raster: no coverage.
    v, c = vr.sample(np.array([-10.0]), np.array([10.0]))
    assert c[0] == 0 and v[0] == 0
    # A mask grid over the tile: density and coverage through the full sampling path.
    lat_c, lon_c = 26.0 - 48e-5, -97.16 + 48e-5          # inside the vegetated quadrant
    f, u, vv = cubemap.latlon_to_face_uv(lat_c, lon_c)
    n = 240 << 16                                         # L16 ~0.7 m texels
    i, j = int(float(u) * n), int(float(vv) * n)
    g = mg.Grid(int(f), 16, i - 2, j - 2, 5, 5)
    frac, cov = bake.density(g, [vr], sub=3, log=lambda *_: None)
    assert cov[2, 2] == pytest.approx(1.0) and frac[2, 2] == pytest.approx(1.0, abs=1e-3)


def test_part_files_are_skipped(tmp_path):
    from esbaker import layers as bl
    d = tmp_path / "imagery"
    d.mkdir()
    _synthetic_aerial(str(d / "a.tif"))
    (d / "b.tif.part").write_bytes(b"partial")
    srcs = bl.discover_sources("x", {"source_type": "rgb8", "glob": "imagery/*.tif*"}, {"raw": str(tmp_path)})
    assert [s.name for s in srcs] == ["a"]


def test_layer_strength_and_keep_fraction():
    cfg = {"index": "grndi", "lo": -0.08, "hi": 0.04, "level": 7, "strength": 0.4}
    spec = bake.LayerSpec.from_cfg("gulf", cfg)
    assert spec.strength == 0.4
    assert bake.LayerSpec.from_cfg("x", {k: v for k, v in cfg.items() if k != "strength"}).strength == 1.0
    with pytest.raises(ValueError):
        bake.LayerSpec.from_cfg("bad", dict(cfg, strength=1.5))
    r = np.array([0.0, 1.0, 0.0], np.float32)
    g = np.array([1.0, 1.0, 0.0], np.float32)
    k = preview.keep_fraction(r, g, preview.TREE, 0.4)
    # bare ground keeps 1 - 0.4, full vegetation 1 - 0.4 * (1 - cap), uncovered ground stays stock
    assert np.allclose(k, [0.6, 1 - 0.4 * 0.7, 1.0])
    assert np.allclose(preview.keep_fraction(r, g, preview.TREE, 1.0), [0.0, 0.3, 1.0])


def test_two_tier_density_keeps_grass_and_drops_pines():
    green = np.array([0.0, 0.3, 0.6, 1.0, 1.0], np.float32)
    tall = np.array([0.0, 0.0, 0.0, 0.0, 1.0], np.float32)
    r = vegindex.two_tier(green, tall, 0.6)
    assert np.allclose(r, [0.0, 0.3, 0.6, 0.6, 1.0])
    assert np.allclose(vegindex.two_tier(green, 0.0, 1.0), green)      # cap 1: the plain density
    g = np.ones(1, np.float32)
    # On green ground without tall vegetation: grass and shrubs in full, pines about 1 % of stock.
    for policy, lo, hi in ((preview.GRASS, 1.0, 1.0), ((0.20, 0.60, 1.0), 1.0, 1.0), (preview.TREE, 0.0, 0.015)):
        k = preview.keep_fraction(vegindex.two_tier(g, 0.0, 0.6), g, policy)
        assert lo - 1e-6 <= k[0] <= hi + 1e-6


def test_woody_needs_green_and_dark():
    red = np.array([0.06, 0.10, 0.20, 0.04], np.float32)
    green = np.array([0.07, 0.12, 0.17, 0.06], np.float32)
    w = vegindex.woody(red, green, 0.02, 0.06, 0.055, 0.08)
    assert w[3] > 0.9            # dark green canopy
    assert w[1] < 0.2            # as green but bright: grass or crops
    assert w[2] == 0             # brown, bright: bare
    assert 0 < w[0] < 1


def test_window_grid_and_feathered_coverage():
    bbox = (25.84, 26.45, -97.75, -97.02)
    g = bake.window_grid(bbox, 10)
    assert g.face == 3 and g.level == 10
    lat, lon = g.latlon(np.array([0.0, g.width - 1.0]), np.array([0.0, g.height - 1.0]))
    assert bbox[0] - 0.01 < lat.min() and lat.max() < bbox[1] + 0.01
    G = bake.window_coverage(g, bbox, 4000.0)
    assert G[g.height // 2, g.width // 2] == pytest.approx(1.0)
    assert G[0].max() < 0.05 and G[:, 0].max() < 0.05          # zero at the box edge
    assert np.all(np.diff(G[g.height // 2, : g.width // 2]) >= -1e-6)


def test_window_counts_nodata_as_bare_ground(monkeypatch):
    grid = mg.Grid(3, 10, 0, 0, 2, 1)
    # density() returns (R / C, C): texel 0 is half water (C 0.5) and its land fully green; texel 1 all land.
    calls = iter([(np.array([[1.0, 0.5]], np.float32), np.array([[0.5, 1.0]], np.float32)),
                  (np.array([[1.0, 0.0]], np.float32), np.array([[0.5, 1.0]], np.float32))])
    monkeypatch.setattr(bake, "density", lambda *a, **k: next(calls))
    r, cov = bake.window_density(grid, ["green"], ["tall"], 3, 0.6, True)
    # water-bare: green 0.5 (capped 0.5) + 0.4 * tall 0.5 on texel 0; texel 1 unchanged 0.5 + 0.
    assert np.allclose(r, [[0.7, 0.5]])
    calls = iter([(np.array([[1.0, 0.5]], np.float32), np.array([[0.5, 1.0]], np.float32))])
    r2, _ = bake.window_density(grid, ["green"], [], 3, 0.6, False)
    assert np.allclose(r2, [[0.6, 0.5]])


def test_window_spec_from_config():
    layer = {"index": "grndi", "lo": -0.08, "hi": 0.04, "k": 6, "level": 7, "strength": 0.4,
             "windows": [{"name": "starbase", "bbox": [25.84, 26.45, -97.75, -97.02], "level": 10, "k": 2,
                          "feather_m": 4000.0, "strength": 1.0, "water": "bare", "green_cap": 0.6, "lo": -0.08,
                          "hi": 0.02, "tall_lo": 0.02, "tall_hi": 0.06, "dark_lo": 0.055, "dark_hi": 0.08}]}
    spec = bake.LayerSpec.from_cfg("gulf_landsat202507", layer, 2.5e-5)
    assert spec.strength == 0.4 and spec.green_cap == 1.0
    w = spec.windows[0]
    assert w.strength == 1.0 and w.water_bare and w.green_cap == 0.6
    assert w.green.kind == "grndi" and w.green.k == 2 and w.green.hi == 0.02
    assert w.tall.kind == "woody" and w.tall.scale == 2.5e-5
    assert w.file_name == "clutter_starbase_L10.esmk"
    assert w.green.key() != spec.params.key() != w.tall.key()
    bad = dict(layer, windows=[dict(layer["windows"][0], bbox=[26.0, 25.0, -97.0, -98.0])])
    with pytest.raises(ValueError):
        bake.LayerSpec.from_cfg("x", bad)

"""Height layer (design 09, section 3): codec twin, float32 resampling, water carving, coverage, pages, and the baked data."""
import json
import os

import numpy as np
import pytest

from esbaker import cubemap, fields, heightbuild, heightcodec as hc, heights, layers, pack, waterclass as wc
from esbaker.pages import GUTTER, PAGE_SIZE, PAYLOAD, Page, page_for_latlon

PAD = (25.996143841726674, -97.15441574026951)      # OLM-A landmark, Astronomicals.xml
PYRAMID = "D:/KSAData/pyramid_h1/starbase_heights"
real = pytest.mark.skipif(not os.path.exists(os.path.join(PYRAMID, "layer.json")), reason="height layer not baked")


# ---- codec ------------------------------------------------------------------------------------------------

@pytest.mark.parametrize("h,c,expected", [(g[0], g[1], g[2]) for g in hc.GOLDEN])
def test_codec_golden_vectors(h, c, expected):
    # The same three vectors the C# twin carries (design 3.2); bytes in file order.
    assert hc.encode(np.array([h]), np.array([c]))[0].tobytes() == expected


def test_codec_literal_vectors():
    assert bytes(hc.encode(2.67, 1.0)).hex().upper() == "D693E1FF"
    assert bytes(hc.encode(-0.30, 0.5)).hex().upper() == "84912180"
    assert bytes(hc.encode(0.0, 0.0)).hex().upper() == "C0912100"


def test_codec_round_trip_negative_and_clamp():
    h = np.array([-95.0, -0.3, 0.0, 0.15, 3.0, 110.0, -20000.0, 20000.0])
    out, cov = hc.decode(hc.encode(h, np.full(h.shape, 0.25)))
    assert np.allclose(out[:6], h[:6], atol=0.0025 + 1e-9)
    assert out[6] == pytest.approx(-11000.0, abs=0.01) and out[7] == pytest.approx(9971.515, abs=0.01)
    assert (cov == 256).all()


def test_coverage_dither_is_unbiased_and_pure():
    u = heights.hash01(3, 12, np.arange(-400, 400)[None, :], np.arange(-300, 300)[:, None])
    assert u.min() >= 0 and u.max() < 1 and abs(u.mean() - 0.5) < 0.01
    assert np.array_equal(u, heights.hash01(3, 12, np.arange(-400, 400)[None, :], np.arange(-300, 300)[:, None]))
    c = np.full(u.shape, 0.3003)
    code = hc.coverage_to_code(c, u)
    assert abs(code.mean() - 0.3003 * 1023) < 0.05            # dithered quantisation is unbiased
    assert (hc.coverage_to_code(np.ones(5), np.linspace(0, 0.99, 5)) == 1023).all()
    assert (hc.coverage_to_code(np.zeros(5), np.linspace(0, 0.99, 5)) == 0).all()


# ---- float32 resampling ---------------------------------------------------------------------------------------

def test_resample_f32_plane_with_negative_values():
    yy, xx = np.mgrid[0:200, 0:300].astype(np.float64)
    plane = (-40.0 + 150.0 * (xx + yy) / (299 + 199)).astype(np.float32)        # -40 .. +110 m
    rng = np.random.default_rng(1)
    col = rng.uniform(5, 290, 5000)
    row = rng.uniform(5, 190, 5000)
    truth = -40.0 + 150.0 * (col + row) / (299 + 199)
    for kernel in ("catmull", "bilinear"):
        got = heights.resample_f32(plane, col, row, kernel)
        assert got.dtype == np.float32
        assert np.abs(got - truth).max() < 0.002, kernel
    assert heights.resample_f32(plane, np.array([0.0]), np.array([0.0]))[0] == pytest.approx(-40.0, abs=0.002)
    assert (heights.resample_f32(plane, col, row) < 0).any()                    # negative values survive


def test_resample_f32_cubic_does_not_ring_across_nodata():
    a = np.full((40, 40), 100.0, np.float32)
    a[:, 20:] = np.nan                                           # a hard nodata edge
    col = np.linspace(14.0, 25.0, 200)
    out = heights.resample_f32(a, col, np.full(200, 20.0))
    valid = np.isfinite(out)
    assert valid.any() and (~valid).any()
    assert np.allclose(out[valid], 100.0, atol=1e-4)             # no overshoot next to the edge
    step = np.zeros((40, 40), np.float32)
    step[:, 20:] = 50.0
    ring = heights.resample_f32(step, np.linspace(17, 22, 100), np.full(100, 20.0))
    assert ring.min() < -0.5 or ring.max() > 50.5                # ... while an ordinary step does ring: the test has teeth


def test_resample_f32_edges_clamp():
    a = np.arange(16, dtype=np.float32).reshape(4, 4)
    out = heights.resample_f32(a, np.array([-3.0, 7.0]), np.array([-3.0, 7.0]))
    assert out[0] == a[0, 0] and out[1] == a[3, 3]


# ---- water and carving ---------------------------------------------------------------------------------------------

def test_flat_water_keeps_the_lidar_waterline():
    rng = np.random.default_rng(3)
    h = (1.0 + rng.normal(0, 0.05, (300, 300))).astype(np.float32)
    h[:, :140] = 0.0                                              # hydro-flattened water, exactly flat
    h[:20, :] = np.nan                                            # nodata edge must not read as flat
    h[100:120, 200:230] = 0.0                                     # a pad-sized flat patch (600 px) ... below 0.6: water too
    h[150:158, 250:258] = 3.0                                     # small flat above the limit: stays land
    w = wc.flat_water(h)
    truth = np.zeros(h.shape, bool)
    truth[20:, :140] = True
    truth[100:120, 200:230] = True
    assert (w & ~truth).sum() == 0 and (truth & ~w).sum() <= 12   # shoreline within a few cells of the flat's own edge
    assert not w[:20].any() and not w[150:158, 250:258].any()


def test_carve_depths_and_band():
    d = np.array([0.5, 1.5, 3.0, 10.0, 200.0, 5000.0])
    assert wc.depth_m(d, 0.075, 1.0)[0] == pytest.approx(-(0.3 + 0.0375))
    assert wc.depth_m(d, 0.075, 1.0)[-1] == pytest.approx(-1.3)
    assert wc.depth_m(d, 0.01, 15.0)[-1] == pytest.approx(-15.3)
    assert wc.depth_m(np.array([1e9]), 0.01, 500.0)[0] == -95.0   # never below -95 m
    land = wc.carve_land(np.array([0.0, 0.02, 0.4, 3.0]), np.array([0.5, 1.0, 1.0, 0.5]))
    assert (land >= 0.15).all() and land[3] > 3.0
    assert wc.carve_land(np.array([1.0]), np.array([10.0]))[0] == pytest.approx(1.0)
    out = wc.recarve(np.array([-5.0, 0.1, 2.0, 2.0]), np.array([-5.0, 0.0, -0.1, -9.0]), np.array([0.0, 1.0, 0.49, 0.5]))
    assert out[0] == pytest.approx(0.15) and out[2] == 2.0 and out[1] == pytest.approx(-0.3) and out[3] == -9.0


def test_downsample_premultiplied_and_recarved_at_every_level():
    n = 256
    rng = np.random.default_rng(5)
    yy, xx = np.mgrid[0:n, 0:n]
    water = (xx + 20 * np.sin(yy / 15.0)) < 100
    d = wc.bank_distance(water, 1.0)
    hw = wc.extend(wc.depth_m(np.where(water, d, 0), 0.075, 1.0), water, 4, fill=-0.3)
    land_raw = 1.0 + 0.5 * rng.normal(size=(n, n))
    hl = wc.extend(wc.carve_land(np.where(water, 0, land_raw), np.where(water, 0, d)), ~water, 4, fill=0.15)
    levels = [(hl, hw, water.astype(np.float32))]
    for _ in range(5):
        levels.append(wc.downsample2(*levels[-1]))
    for k, (a, b, c) in enumerate(levels):
        h = wc.recarve(a, b, c)
        assert not ((h > -0.3) & (h < 0.15)).any(), k             # nothing in the open band at any level
        assert (h[c >= 0.5] < 0).all() and (h[c < 0.5] > 0).all(), k
    # The shoreline does not drift: the 0.5 water contour of each level sits within one cell of the fine one.
    fine = water.astype(np.float64)
    for k in (1, 3, 5):
        f = 2 ** k
        want = fine.reshape(n // f, f, n // f, f).mean(axis=(1, 3))
        assert np.abs(levels[k][2] - want).max() < 1e-5
        assert ((levels[k][2] >= 0.5) != (want >= 0.5)).sum() == 0


# ---- the ground stack, pages and coverage (synthetic, near the real site) ---------------------------------------------

def _synthetic_cfg():
    return {"region": {"lat_min": 23.0, "lat_max": 29.0, "lon_min": -100.0, "lon_max": -94.0},
            "coverage": {"land_ramp_m": 25000.0, "edge_noise_m": 2500.0, "noise_wavelengths_m": [20000.0, 9000.0, 4000.0, 1800.0, 800.0],
                         "east_taper_m": 3000.0}}


@pytest.fixture(scope="module")
def synth(tmp_path_factory):
    root = str(tmp_path_factory.mktemp("stack"))
    cx, cy = (float(v[0]) for v in heights.ground_georef().forward(np.array([PAD[1]]), np.array([PAD[0]])))
    x0 = float(np.floor((cx - 2048) / 1024) * 1024)
    y0 = float(np.ceil((cy + 2048) / 1024) * 1024)
    n = 4096
    yy, xx = np.mgrid[0:n, 0:n]
    shore = 2000.0 + 250.0 * np.sin(yy / 260.0)
    water = xx < shore
    rng = np.random.default_rng(11)
    raw = 1.2 + 0.6 * np.sin(xx / 70.0) * np.cos(yy / 90.0) + 0.1 * rng.normal(size=(n, n))
    d = wc.bank_distance(water, 1.0)
    hw = wc.extend(wc.depth_m(np.where(water, d, 0), 0.01, 15.0), water, 4, fill=-0.3)
    hl = wc.extend(wc.carve_land(np.where(water, 0, raw), np.where(water, 0, d)), ~water, 4, fill=0.15)
    lev = {1: (hl.astype(np.float32), hw, water.astype(np.float32))}
    for c in (2, 4, 8, 16, 32, 64, 128, 256, 512, 1024):
        lev[c] = wc.downsample2(*lev[c // 2])
    for c, (a, b, w) in lev.items():
        grid = "fine" if c < 16 else "coarse"
        for name, arr in (("hl", a), ("hw", b), ("wf", np.rint(w * 255).astype(np.uint8))):
            np.save(os.path.join(root, f"{grid}_c{c}_{name}.npy"), arr)
    meta = {"coarse": {"x0": x0, "y0": y0, "shape": [n // 16, n // 16]}, "fine": {"x0": x0, "y0": y0, "shape": [n, n]}}
    with open(os.path.join(root, "stack.json"), "w") as f:
        json.dump(meta, f)
    stack = heights.GroundStack(root)
    maker = heights.HeightPageMaker(stack, heights.CoveragePlan(_synthetic_cfg(), None))
    return maker, (x0, y0), water


def _latlon_of(xy):
    lon, lat = heights.ground_georef().inverse(np.array([xy[0]]), np.array([xy[1]]))
    return float(lat[0]), float(lon[0])


def test_pages_have_nothing_in_the_open_band_and_water_stays_below_zero(synth):
    maker, (x0, y0), _ = synth
    wet = _latlon_of((x0 + 1100.0, y0 - 2048.0))             # 900 m seaward of the wavy shore, any phase
    dry = _latlon_of((x0 + 3000.0, y0 - 2048.0))
    for L in range(5, 16):
        for pos in (wet, dry):
            page = page_for_latlon(L, *pos)
            res = maker.fields(page)
            assert res is not None
            h, cov = res
            assert not ((h > -0.3 + 1e-6) & (h < 0.15 - 1e-6)).any(), L          # no texel in (-0.3, +0.15) m
            assert cov[_texel(page, *pos)] == 1.0
        if L >= 8:
            h_w = maker.fields(page_for_latlon(L, *wet))[0]
            h_l = maker.fields(page_for_latlon(L, *dry))[0]
            centre = lambda p, h: h[_texel(p, *wet if h is h_w else dry)]
            assert centre(page_for_latlon(L, *wet), h_w) <= -0.3, L              # water below zero at every level
            assert centre(page_for_latlon(L, *dry), h_l) >= 0.15, L


def _texel(page, lat, lon):
    f, u, v = cubemap.latlon_to_face_uv(lat, lon)
    n = PAYLOAD * (1 << page.level)
    return (int(v * n - page.y * PAYLOAD) + GUTTER, int(u * n - page.x * PAYLOAD) + GUTTER)


def test_encoded_pages_decode_without_the_band_and_gutters_equal_neighbours(synth):
    maker, (x0, y0), _ = synth
    centre = _latlon_of((x0 + 2048.0, y0 - 2048.0))
    for L in (15, 13, 11):
        a = page_for_latlon(L, *centre)
        b = Page(a.face, L, a.x + 1, a.y)
        c = Page(a.face, L, a.x, a.y + 1)
        ra, rb, rc = (maker.rgba(p) for p in (a, b, c))
        wa, wb, wc_ = (hc.words(r) for r in (ra, rb, rc))
        g = GUTTER
        assert np.array_equal(wa[g:-g, -g:], wb[g:-g, g:2 * g]), L              # right gutter == neighbour payload
        assert np.array_equal(wb[g:-g, :g], wa[g:-g, -2 * g:-g]), L
        assert np.array_equal(wa[-g:, g:-g], wc_[g:2 * g, g:-g]), L             # bottom gutter
        assert np.array_equal(wc_[:g, g:-g], wa[-2 * g:-g, g:-g]), L
        assert np.array_equal(ra, maker.rgba(a))                                # baked alone = baked in a batch
        h, cov = hc.decode(ra)
        assert not ((h > -0.3 + 1e-6) & (h < 0.15 - 1e-6)).any()


def test_height_is_a_pure_function_of_position_across_levels(synth):
    maker, (x0, y0), _ = synth
    centre = _latlon_of((x0 + 3000.0, y0 - 2048.0))
    vals = {}
    for L in (15, 14, 13, 12):
        p = page_for_latlon(L, *centre)
        h, _ = maker.fields(p)
        vals[L] = h[_texel(p, *centre)]
    # A smooth land field: the coarser levels hold the prefiltered version of the same ground.
    assert max(vals.values()) - min(vals.values()) < 0.9, vals


def test_coverage_ramp_is_a_function_of_position():
    plan = heights.CoveragePlan(_synthetic_cfg(), None)
    lat = np.array([22.9, 23.0, 23.05, 23.1, 23.2, 23.3, 23.5, 26.0, 28.9])
    lon = np.full(lat.shape, -97.0)
    x, y = heights.ground_georef().forward(lon, lat)
    c = plan.at(lat, lon, x, y, 11)
    assert c[0] == 0 and c[1] == 0 and c[7] == 1 and (np.diff(c[:7]) >= -1e-9).all() and c[6] == 1.0 or c[6] > 0.99
    assert 0 < c[3] < 1
    for L in (5, 9, 15):                                       # the same value at any level, to the texel prefilter
        assert np.allclose(plan.at(lat, lon, x, y, L), c, atol=0.06)
    assert np.array_equal(plan.at(lat, lon, x, y, 11), c)


def test_level_availability_feather_and_plan():
    valid = np.zeros((120, 160), np.float32)
    valid[20:100, 30:140] = 1.0
    w = heightbuild.feather_weight(valid, 8.0, 250.0)
    assert w[0, 0] == 0 and w[60, 5] == 0 and w[60, 85] == 1.0
    assert (w[60, 30:100] >= 0).all() and (np.diff(w[60, 30:70]) >= -1e-6).all()          # rises monotonically inward
    assert 0 < w[60, 30 + 10] < 1 and w[60, 30 + 40] == 1.0                                # reaches 1 by 250 m (31 cells)
    assert w[60, 29] == 0.0 or w[60, 29] < w[60, 31]


def test_page_plan_adds_one_ring_of_pages():
    from bake_heights import _pages_at
    one = _pages_at(15, np.array([PAD[0]]), np.array([PAD[1]]), margin=0)
    ring = _pages_at(15, np.array([PAD[0]]), np.array([PAD[1]]), margin=1)
    assert len(one) == 1 and len(ring) == 9 and one <= ring


# ---- seabed fill ---------------------------------------------------------------------------------------------------------

def test_seabed_fill_follows_the_offshore_ramp():
    from affine import Affine
    n = 40
    tf = Affine(64, 0, 684000.0, 0, -64, 2877000.0)
    xs = np.arange(n)[None, :] * 64.0
    signed = np.broadcast_to(xs - 640.0, (n, n))                       # water seaward (east) of 640 m
    ramp = np.where(signed < 1000.0, 1.0, np.clip(1 - (signed - 1000.0) / 1000.0, 0, 1))
    off = fields.GroundField("off", np.stack([ramp, np.clip(signed, 0, None), signed], -1), "EPSG:26914", tf, "none", None,
                             outside=np.array([1.0, 0.0, -1e4], np.float32))
    fill = np.zeros((n, n, 8), np.float32)
    fill[..., 1:4] = (0.5, 0.45, 0.35)
    fill[..., 7] = 1.0
    ff = fields.GroundField("fill", fill, "EPSG:26914", tf, "none", None)
    lay = layers.Layer("t", {"sea_fill": {"mode": "seabed", "seabed_m": [0.0, 700.0]}, "kind": "albedo"}, {})
    lay.fill_field, lay.offshore = ff, off
    row = 20
    x = 684000.0 + (np.arange(n) + 0.5) * 64.0
    lon, lat = fields.Georef("EPSG:26914").inverse(x, np.full(n, 2877000.0 - (row + 0.5) * 64.0))
    a = lay.sea_fill_alpha(lat, lon, 64.0)
    col = lay.sea_fill_colour(lat, lon, 64.0)
    assert a[0] < 0.01                                          # far inland: no fill
    assert a[18] > 0.99 and a[33] > a[37] and a[39] < 0.5      # full near the coast, ramping to 0 offshore
    assert np.allclose(col[10], (0.5, 0.45, 0.35), atol=0.03)  # beach colour at the waterline
    assert (col[34] < 0.05).all() and col[34, 2] > col[34, 0]  # dark cool neutral with depth


# ---- the baked layer ------------------------------------------------------------------------------------------------------------

@real
def test_baked_layer_json_and_levels():
    meta = json.load(open(os.path.join(PYRAMID, "layer.json")))
    assert meta["kind"] == "height" and meta["format"] == "rgba8-deflate" and (meta["minLevel"], meta["maxLevel"]) == (5, 15)
    assert meta["heightCoding"] == {"name": "h22c10", "stepM": 0.005, "zeroCode": 2200000}
    assert meta["verticalDatum"]["offsetM"] == 0.02 and meta["seaBand"] == {"waterMaxM": -0.3, "landMinM": 0.15}
    assert set(meta["presentLevels"]) == set(range(5, 16))


@real
def test_baked_pages_have_no_band_and_water_below_zero_at_every_level():
    reader = heights.PyramidReader(PYRAMID)
    near = {L: page_for_latlon(L, *PAD) for L in range(5, 16)}
    for L, p in near.items():
        keys = [q for q in reader.keys(L)]
        assert keys, L
        sample = sorted(keys, key=lambda q: (q.x - p.x) ** 2 + (q.y - p.y) ** 2)[:6]
        wet = 0
        for q in sample:
            h, cov = hc.decode(reader.page(q.face, L, q.x, q.y))
            code = hc.code22(reader.page(q.face, L, q.x, q.y)) - hc.ZERO_CODE
            assert not ((code > -60) & (code < 30)).any(), (L, q)                # no texel in (-0.3, +0.15) m
            wet += int((h < 0).sum())
        if L >= 9:
            assert wet > 0, L                                                  # water exists, below zero, at this level
    reader.close()


@real
def test_olm_a_reads_the_real_lidar_height():
    reader = heights.PyramidReader(PYRAMID)
    h, c = reader.height_at_latlon(15, np.array([PAD[0]]), np.array([PAD[1]]))
    # lidar at the landmark: 2.92 m NAVD88 (design 3.3), +0.02 m datum. (The 2.67 m "OLM-A" of the design is a different point.)
    assert c[0] > 0.99 and h[0] == pytest.approx(2.94, abs=0.06)
    reader.close()


@real
def test_baked_waterline_is_the_lidar_waterline():
    pytest.importorskip("rasterio")
    files = heightbuild.lidar_files(heightbuild.load_cfg(os.path.join(os.path.dirname(__file__), "..", "config", "heights_starbase.toml")))
    reader = heights.PyramidReader(PYRAMID)
    x, y = (float(v[0]) for v in heights.ground_georef().forward(np.array([PAD[1]]), np.array([PAD[0]])))
    # 600 x 600 m over the lagoon shore 700 m north-north-west of the pad: the lidar's own flats at 1 m against the baked L15 water.
    x0, y0 = np.floor(x) - 500, np.ceil(y) + 1000
    lid = heightbuild.read_lidar(files, x0, y0, 600, 600)
    flat = wc.flat_water(lid)
    xx, yy = np.meshgrid(x0 + np.arange(600) + 0.5, y0 - np.arange(600) - 0.5)
    lon, lat = heights.ground_georef().inverse(xx, yy)
    h, c = reader.height_at_latlon(15, lat[::3, ::3], lon[::3, ::3])
    water = h < 0
    truth = flat[::3, ::3]
    assert truth.sum() > 500 and (~truth).sum() > 500
    agree = (water == truth) | ~np.isfinite(h)
    assert agree.mean() > 0.97, agree.mean()
    reader.close()


def test_merge_cudem_valid_nodata_feather_clamp_and_land():
    n = 6
    inv = np.full((1, n), -0.8, np.float32)                       # invented depth
    water = np.array([[1, 1, 1, 1, 1, 0]], bool)
    cudem = np.array([[-5.0, np.nan, -5.0, 1.0, -0.1, -5.0]], np.float32)      # NAVD88
    weight = np.array([[1.0, 1.0, 0.5, 1.0, 1.0, 1.0]], np.float32)
    out = wc.merge_cudem(inv, water, cudem, weight, 0.02)
    assert out[0, 0] == pytest.approx(-4.98)                      # valid: cudem + 0.02
    assert out[0, 1] == pytest.approx(-0.8)                       # nodata: invented kept
    assert out[0, 2] == pytest.approx(0.5 * -4.98 + 0.5 * -0.8)   # feather half way
    assert out[0, 3] == pytest.approx(wc.WATER_MAX_M)             # above water: classification wins
    assert out[0, 4] == pytest.approx(wc.WATER_MAX_M)
    assert out[0, 5] == pytest.approx(-0.8)                       # land cell untouched
    assert (out[water] <= wc.WATER_MAX_M + 1e-6).all()
    z = wc.merge_cudem(inv, water, cudem, np.zeros_like(weight))
    assert np.array_equal(z, inv)                                  # weight 0 changes nothing


# ---- site flatten ------------------------------------------------------------------------------------------

def test_flatten_land_inside_blend_and_water():
    n = 61
    x = np.arange(n, dtype=np.float64)
    dist = np.tile(np.maximum(x - 20.0, 0.0), (3, 1))           # polygon edge at x = 20: inside 0..20, blend over 15 m
    hl = np.full((3, n), 1.2, np.float32)
    water = np.zeros((3, n), bool)
    water[1, 5] = water[1, 25] = True
    hl[1, 5] = hl[1, 25] = 0.4
    out = heightbuild.flatten_land(hl, water, dist, 2.9, 15.0)
    assert np.all(out[0, :21] == pytest.approx(2.9))                     # inside = level
    ramp = out[0, 20:36]
    assert np.all(np.diff(ramp) <= 1e-6) and ramp[0] == pytest.approx(2.9) and ramp[-1] == pytest.approx(1.2)
    assert np.all(out[0, 36:] == pytest.approx(1.2))                     # beyond the blend: untouched
    assert out[1, 5] == pytest.approx(0.4) and out[1, 25] == pytest.approx(0.4)   # water untouched, even inside / in the blend
    assert out.min() >= 0.15 or (water & (out < 0.15)).any()
    low = heightbuild.flatten_land(np.full((1, 4), 0.2, np.float32), np.zeros((1, 4), bool), np.array([[0, 5, 10, 30.0]]), 0.2, 15.0)
    assert low.min() >= wc.LAND_MIN_M


def test_flatten_stage_refuses_second_run(tmp_path):
    cfg = {"paths": {"work": str(tmp_path)}, "flatten": {"file": "f.json"}, "_path": str(tmp_path / "c.toml")}
    ring = [[-97.1545, 25.9960], [-97.1543, 25.9960], [-97.1543, 25.9962], [-97.1545, 25.9962]]
    (tmp_path / "f.json").write_text(json.dumps({"enabled": True, "polygons": [
        {"name": "t", "enabled": True, "levelM_ksa": 2.9, "blendM": 15.0, "ring_lonlat": ring}]}))
    os.makedirs(tmp_path / "stack")
    (tmp_path / "stack" / "flatten.json").write_text("[]")
    with pytest.raises(SystemExit, match="already applied"):
        heightbuild.build_flatten(cfg)

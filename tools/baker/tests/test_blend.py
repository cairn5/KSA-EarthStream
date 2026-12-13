"""Blending (research 04): feathers, the open-sea cut, colour fits and the stock reference."""
import os

import numpy as np
import pytest
from affine import Affine

from esbaker import cubemap, engine, fields, resample, water
from esbaker.colourfit import fit_global, gain_field
from esbaker.fields import GroundField, filtered_smoothstep
from esbaker.layers import Layer
from esbaker.pages import Page, page_for_latlon

UTM14 = "EPSG:32614"
OLM_A = (25.9967, -97.1544)


# ---- filtered ramps -------------------------------------------------------------------

def test_filtered_smoothstep_matches_supersampling():
    rng = np.random.default_rng(1)
    for _ in range(200):
        w = rng.uniform(0.5, 50)
        t = rng.uniform(0.1, 200)
        x = rng.uniform(-2 * max(w, t), 3 * max(w, t))
        s = x + (np.arange(4096) + 0.5) / 4096 * t - t / 2
        ref = fields.smoothstep(0, w, s).mean()
        assert filtered_smoothstep(0, w, x, t) == pytest.approx(ref, abs=2e-3)


def test_filtered_smoothstep_is_monotonic_and_bounded():
    x = np.linspace(-100, 400, 5001)
    for t in (0.2, 5, 30, 300):
        f = filtered_smoothstep(0, 250, x, t)
        assert np.all(np.diff(f) >= -1e-12) and f.min() >= 0 and f.max() <= 1


def test_step_ramp_gives_texel_coverage():
    # A zero-width ramp box-filters to the covered fraction of the texel.
    assert filtered_smoothstep(0, 0, 0.0, 10) == pytest.approx(0.5)
    assert filtered_smoothstep(0, 0, 2.5, 10) == pytest.approx(0.75)


# ---- level- and gutter-consistent alpha -------------------------------------------------

def _edge_layer():
    """A synthetic aerial footprint (a 4 x 4 km square in UTM 14N around OLM-A) with its edge field."""
    from esbaker.datum import Georef
    g = Georef(UTM14)
    cx, cy = g.forward(OLM_A[1], OLM_A[0])
    cell = 2.0
    n = 2000
    t = Affine(cell, 0, float(cx) - n, 0, -cell, float(cy) + n)
    foot = np.ones((n, n), bool)
    d = fields.inside_distance(np.pad(foot, 1, constant_values=False), cell)[1:-1, 1:-1]
    edge = GroundField("edge", d, UTM14, t, outside=0.0)
    layer = Layer("synthetic", {"feather_m": 250.0, "min_level": 11, "max_level": 18}, {})
    layer.edge = edge
    return layer, (float(cx), float(cy))


def test_same_point_same_alpha_at_every_level():
    layer, (cx, cy) = _edge_layer()
    from esbaker.datum import Georef
    g = Georef(UTM14)
    # Points on a transect across the west edge: 0..400 m inside.
    xs = cx - 2000 + np.linspace(5, 400, 40)
    lon, lat = g.inverse(xs, np.full_like(xs, cy))
    vals = []
    for L in (12, 15, 18):
        t = engine.texel_ground_size(page_for_latlon(L, *OLM_A))
        vals.append(layer.alpha_factor(lat, lon, t))
    # L12 texels are ~11 m: the 250 m ramp is unchanged to within 1/255 by the prefilter.
    assert np.max(np.abs(vals[0] - vals[2])) < 1.5 / 255
    assert np.max(np.abs(vals[1] - vals[2])) < 0.5 / 255


def test_gutter_texels_equal_neighbour_payload():
    layer, _ = _edge_layer()
    L = 15
    p = page_for_latlon(L, OLM_A[0] - 0.017, OLM_A[1] - 0.019)   # near the synthetic west edge
    right = Page(p.face, L, p.x + 1, p.y)
    t = engine.texel_ground_size(p)
    a_lat, a_lon = resample.texel_latlon(p)
    b_lat, b_lon = resample.texel_latlon(right)
    fa = layer.alpha_factor(a_lat, a_lon, t)
    fb = layer.alpha_factor(b_lat, b_lon, t)
    # Image columns 248..255 of p are the gutter that duplicates payload columns 8..15 of `right`.
    assert np.max(np.abs(fa[:, 248:256] - fb[:, 8:16])) < 1e-6
    assert fa.max() > fa.min()   # the transect really crosses the ramp


# ---- open-sea cut -----------------------------------------------------------------------

def _synthetic_coast(n=300):
    """RGBN-ish grid (1 m): beach on the west, a foam stripe, sea to the east, an inland pond."""
    g = np.full((n, n), 150.0, np.float32)
    nir = np.full((n, n), 200.0, np.float32)
    r = np.full((n, n), 190.0, np.float32)
    b = np.full((n, n), 150.0, np.float32)
    sea = np.zeros((n, n), bool)
    sea[:, 150:] = True
    g[sea], nir[sea], r[sea], b[sea] = 160, 50, 120, 150
    foam = np.zeros_like(sea)
    foam[:, 158:163] = True                                 # breaking wave: bright, NIR high
    g[foam], nir[foam], r[foam], b[foam] = 235, 215, 230, 236
    pond = np.zeros_like(sea)
    pond[100:140, 40:80] = True                             # inland water, not connected
    g[pond], nir[pond] = 140, 40
    ndwi = (g - nir) / (g + nir)
    return r, g, b, ndwi, sea, pond


def test_sea_cut_keeps_inland_pond_and_bridges_foam():
    r, g, b, ndwi, truth, pond = _synthetic_coast()
    valid = np.ones_like(truth)
    region = np.zeros_like(truth)
    region[:, 120:] = True                                  # the checked-in polygon: east of the beach crest
    sea, tau = water.sea_mask_from_ndwi(ndwi, valid, region, 1.0, grow=water.foam_mask(r, g, b, ndwi))
    assert np.all(sea[:, 150:])                             # all sea, foam included
    assert not sea[:, :148].any()                           # beach and pond stay
    assert not sea[pond].any()


def test_shore_signed_distance_sign_and_accuracy():
    n = 200
    sea = np.zeros((n, n), bool)
    sea[:, 120:] = True
    sd = fields.signed_distance(~sea, 1.0)                  # land positive
    # Boundary between cells 119 and 120 sits at x = 120 (cell edges); cell centres at i + 0.5.
    x = np.arange(n) + 0.5
    exact = 120 - x
    assert np.max(np.abs(sd[100] - exact)) <= 1.0
    assert sd[50, 0] > 0 and sd[50, -1] < 0


def test_sea_polygons_json_loads_and_rings_close():
    doc = water.load_sea_polygons()
    assert doc["polygons"]
    for p in doc["polygons"]:
        ring = np.asarray(p["ring_lonlat"])
        assert ring.shape[0] >= 4 and np.allclose(ring[0], ring[-1])
        # OLM-A (about 600 m inland) is outside the sea region; 3 km east of it is inside.
        from esbaker.geom import point_in_polygon
        inside = point_in_polygon(np.array([OLM_A[1], OLM_A[1] + 0.03]), np.array([OLM_A[0], OLM_A[0]]), ring)
        assert not inside[0] and inside[1]


# ---- colour fits ------------------------------------------------------------------------

def test_global_fit_identity_and_known_gain():
    rng = np.random.default_rng(3)
    x = rng.uniform(0.02, 0.6, (20000, 3)).astype(np.float32)
    fit, kept = fit_global(x, x.copy())
    assert np.allclose(fit[:, 0], 1, atol=1e-3) and np.allclose(fit[:, 1], 0)
    g = np.array([0.8, 1.1, 1.3], np.float32)
    fit, _ = fit_global(x, x * g)
    assert np.allclose(fit[:, 0], g, rtol=0.01)


def test_global_fit_rejects_changed_patch():
    rng = np.random.default_rng(4)
    x = rng.uniform(0.05, 0.5, (20000, 3)).astype(np.float32)
    r = x * np.array([0.9, 1.0, 1.2], np.float32)
    r[:2000] = rng.uniform(0.6, 0.9, (2000, 3))             # 10 % changed content (a new building)
    fit, kept = fit_global(x, r)
    assert np.allclose(fit[:, 0], [0.9, 1.0, 1.2], rtol=0.02)
    assert kept < 0.95


def test_gain_field_is_one_beyond_taper_and_clamped():
    n = 200
    x = np.full((n, n, 3), 0.2, np.float32)
    ref = x * 3.0                                           # 3x brighter: must clamp to 2
    mask = np.ones((n, n), bool)
    w = np.zeros((n, n))
    w[:, :50] = 1.0                                         # edge zone on the west
    g = gain_field(ref, x, mask, 5, w)
    assert np.allclose(g[:, 150:], 1.0)
    assert np.allclose(g[:, :40], 2.0, atol=1e-5)


# ---- stock reference --------------------------------------------------------------------

STOCK_ROOT = "D:/KSAData/work/baker"


@pytest.mark.skipif(not os.path.exists("D:/KSAData/work/stock/earth_diffuse_m2_f3.png"),
                    reason="stock dump not present (bake.py stock)")
def test_stock_orientation_identity_wins():
    """Known land and sea points around the Gulf must classify correctly with the dump's identity uv
    mapping (image column = u, row = v), and clearly worse with every flipped or swapped variant."""
    from esbaker.stock import StockMap, stock_land
    pts = [((29.76, -95.37), True), ((25.67, -100.3), True), ((32.8, -96.8), True), ((19.4, -99.1), True),
           ((20.0, -89.0), True), ((28.0, -81.5), True), ((22.0, -79.5), True), ((25.0, -90.0), False),
           ((27.0, -87.0), False), ((15.0, -80.0), False), ((15.0, -100.0), False), ((30.0, -75.0), False),
           ((23.0, -94.0), False), ((35.0, -85.0), True)]
    lat = np.array([p[0][0] for p in pts])
    lon = np.array([p[0][1] for p in pts])
    truth = np.array([p[1] for p in pts])
    correct = [int((stock_land(StockMap(STOCK_ROOT, 2, v).sample_linear(lat, lon)) == truth).sum()) for v in range(8)]
    assert correct[0] == len(pts), correct
    assert max(correct[1:]) <= len(pts) - 3, correct


def test_borrowed_shore_cuts_coarse_layer_only_inside_the_field(tmp_path):
    """Landsat's `shore_from`: the aerial waterline cuts it inside the aerial shore field, and nothing changes
    outside the field (outside value = far inland)."""
    from esbaker.datum import Georef
    g = Georef(UTM14)
    cx, cy = g.forward(OLM_A[1], OLM_A[0])
    n, cell = 400, 2.0
    t = Affine(cell, 0, float(cx) - n, 0, -cell, float(cy) + n)
    sd = np.tile(np.arange(n, dtype=np.float32)[::-1] * cell - n, (n, 1))   # sea east of the centre column
    os.makedirs(tmp_path / "aerial" / "fields")
    GroundField("shore", sd, UTM14, t, outside=500.0).save(str(tmp_path / "aerial" / "fields" / "shore.npz"))
    layer = Layer("coarse", {"shore_from": ["aerial"], "water_feather_m": 10.0}, {"work": str(tmp_path)})
    layer.load_fields(require=True)
    xs = np.array([cx - 200, cx + 200, cx + 5000])
    lon, lat = g.inverse(xs, np.full(3, float(cy)))
    f = layer.alpha_factor(lat, lon, 1.0)
    assert f[0] == pytest.approx(1.0) and f[1] == pytest.approx(0.0) and f[2] == pytest.approx(1.0)
    assert "shore:aerial" in layer.field_digests

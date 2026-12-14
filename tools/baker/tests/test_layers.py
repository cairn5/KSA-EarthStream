"""Cut-out feathering, transparent-texel fill, tone curves and the override polygons."""
import numpy as np
import pytest

from esbaker import colour, engine, geom
from esbaker.layers import Cutout, load_cutouts


def test_cutout_feather_profile():
    # A 100 m square around (26, -97); sample points along +x (east) from the centre.
    lat0, lon0 = 26.0, -97.0
    sq = np.array([[-50, -50], [50, -50], [50, 50], [-50, 50.0]])
    lat, lon = geom.from_local(sq[:, 0], sq[:, 1], lat0, lon0)
    cut = Cutout("sq", np.stack([lat, lon], -1))
    xs = np.array([0.0, 49.0, 51.0, 55.0, 59.0, 80.0])
    plat, plon = geom.from_local(xs, np.zeros_like(xs), lat0, lon0)
    f = cut.factor(plat, plon, feather_m=10.0)
    assert f[0] == 0 and f[1] == 0           # inside: fully cut
    assert 0 < f[2] < f[3] < f[4] <= 1        # feather ramps up outside the edge
    assert f[3] == pytest.approx(0.5, abs=0.02)
    assert f[5] == 1


def test_override_polygons_cover_pad_b_and_gigabay():
    cuts = {c.name: c for c in load_cutouts({"cutout_polygons": "naip_override_polygons.json"})}
    tower2 = (25.99706, -97.15807)
    gigabay = (25.985727, -97.187451)
    tower1 = (25.996142, -97.154738)
    assert cuts["pad_b"].factor(*tower2, 12.0) == 0
    assert cuts["gigabay"].factor(*gigabay, 12.0) == 0
    assert cuts["pad_b"].factor(*tower1, 12.0) == 1      # Tower 1 / Pad A stays NOAA


def test_fill_transparent_bleeds_neighbour_colour():
    rgb = np.zeros((8, 8, 3), np.float32)
    rgb[:, :4] = (0.2, 0.4, 0.6)
    valid = np.zeros((8, 8), bool)
    valid[:, :4] = True
    out = engine.fill_transparent(rgb, valid)
    assert np.allclose(out[:, 4:], (0.2, 0.4, 0.6))
    assert np.allclose(out[:, :4], rgb[:, :4])


def test_srgb_round_trip_and_tone_curve():
    x = np.linspace(0, 1, 1001, dtype=np.float32)
    assert np.abs(colour.srgb_to_linear(colour.linear_to_srgb(x)) - x).max() < 1e-5
    t = colour.reflectance_tone(np.array([0.0, 0.05, 0.25, 0.3, 0.35]), gain=3.2, black=0.01, knee=0.8,
                                exposure_gamma=1.0)
    assert t[0] == 0 and np.all(np.diff(t) > 0) and t[-1] < 1.0   # bright sand still has headroom


def test_depth_colour_exponential():
    import numpy as np
    from esbaker.layers import depth_colour
    beach, deep = np.array([0.4, 0.35, 0.25]), np.array([0.010, 0.030, 0.045])
    d = np.array([0.0, 3.0, 10.0, 50.0])
    c = depth_colour(np.broadcast_to(beach, (4, 3)), deep, d, 3.0)
    assert np.allclose(c[0], beach, atol=1e-6)
    assert np.allclose((c[1] - deep) / (beach - deep), np.exp(-1), atol=1e-5)   # ~37% sand at 3 m
    assert np.all((c[2] - deep) / (beach - deep) < 0.04)                          # essentially deep by 10 m
    assert np.allclose(c[3], deep, atol=1e-6)
    assert np.allclose(depth_colour(beach, deep, -2.0, 3.0), beach)               # above water: beach


def test_surf_keep_feather():
    import numpy as np
    from esbaker.layers import surf_keep
    sd = np.array([50.0, 0.0, -100.0, -200.0, -350.0, -500.0, -900.0])   # land positive
    k = surf_keep(sd, [200.0, 500.0])
    assert np.allclose(k[:4], 1.0) and np.allclose(k[5:], 0.0)
    assert 0.0 < k[4] < 1.0 and abs(k[4] - 0.5) < 1e-6

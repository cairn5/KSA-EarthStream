"""Datum shift for the NAD83 aerial sources, and the GIBS night-overlay decode."""
import pickle

import numpy as np
import pytest

from esbaker import colour
from esbaker.datum import Georef
from esbaker.sources import gibs_overlay_to_linear

OLM_A = (25.9967, -97.1544)


def test_itrf_to_nad83_2011_shift_at_starbase_is_about_a_metre():
    lat, lon = OLM_A
    shifted = Georef("EPSG:6343", "itrf2014_to_nad83_2011", 2023.0)
    ballpark = Georef("EPSG:6343")
    x1, y1 = shifted.forward(lon, lat)
    x0, y0 = ballpark.forward(lon, lat)
    # NAD83(2011) sits ~1 m east and ~0.4 m south of ITRF2014 coordinates here.
    assert 0.9 < x1 - x0 < 1.2 and -0.5 < y1 - y0 < -0.3
    lo, la = shifted.inverse(x1, y1)
    assert abs(lo - lon) < 1e-9 and abs(la - lat) < 1e-9


def test_georef_pickles_without_transformers_and_handles_arrays():
    g = Georef("EPSG:26914", "itrf2014_to_nad83_2011", 2024.8)
    lon = np.array([[-97.15, -97.16], [-97.17, -97.18]])
    lat = np.full_like(lon, 25.99)
    x, y = g.forward(lon, lat)
    g2 = pickle.loads(pickle.dumps(g))
    assert g2._tf is None
    x2, y2 = g2.forward(lon, lat)
    assert x.shape == (2, 2) and np.array_equal(x, x2) and np.array_equal(y, y2)


def test_geographic_without_shift_is_identity():
    g = Georef("EPSG:4326")
    assert g.is_identity
    assert g.forward(-97.0, 26.0) == (-97.0, 26.0)


def test_unknown_shift_or_missing_epoch_rejected():
    with pytest.raises(ValueError):
        Georef("EPSG:6343", "nadcon")
    with pytest.raises(ValueError):
        Georef("EPSG:6343", "itrf2014_to_nad83_2011")


def test_gibs_overlay_alpha_is_brightness_not_coverage():
    px = np.array([[[0, 0, 0, 0], [255, 255, 255, 255], [48, 48, 48, 100], [0, 0, 0, 7]]], np.uint8)
    img = gibs_overlay_to_linear(px)
    assert np.all(img[..., 3] == 1.0)                       # every texel is data
    assert img[0, 0, 0] == 0 and img[0, 1, 0] == pytest.approx(1.0)
    expect = colour.srgb_to_linear(np.float32(48 * 100 / 255**2))
    assert img[0, 2, 0] == pytest.approx(float(expect)) and img[0, 2, 0] == img[0, 2, 2]
    assert img[0, 3, 0] == 0                                # faint alpha with R=0 composites to black

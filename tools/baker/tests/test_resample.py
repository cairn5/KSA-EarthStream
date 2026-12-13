"""Reprojection accuracy and filtering on synthetic sources."""
import numpy as np
import pytest
from affine import Affine
from pyproj import Transformer

from esbaker import resample
from esbaker.pages import Page, page_for_latlon
from esbaker.sources import ArraySource, box2

LAT0, LON0 = 25.99, -97.17


def geo_source(value_fn, px_deg, half_deg, name="g"):
    """EPSG:4326 raster centred on Starbase with values from value_fn(lat, lon) -> (h, w, 4)."""
    n = int(round(2 * half_deg / px_deg))
    t = Affine(px_deg, 0, LON0 - half_deg, 0, -px_deg, LAT0 + half_deg)
    cols, rows = np.meshgrid(np.arange(n) + 0.5, np.arange(n) + 0.5)
    lon, lat = t @ (cols, rows)
    return ArraySource(name, value_fn(lat, lon), "EPSG:4326", t, fingerprint=name)


def utm_source(value_fn, px_m, half_m, name="u"):
    to = Transformer.from_crs("EPSG:4326", "EPSG:32614", always_xy=True)
    back = Transformer.from_crs("EPSG:32614", "EPSG:4326", always_xy=True)
    x0, y0 = to.transform(LON0, LAT0)
    n = int(round(2 * half_m / px_m))
    t = Affine(px_m, 0, x0 - half_m, 0, -px_m, y0 + half_m)
    cols, rows = np.meshgrid(np.arange(n) + 0.5, np.arange(n) + 0.5)
    x, y = t @ (cols, rows)
    lon, lat = back.transform(x, y)
    return ArraySource(name, value_fn(lat, lon), "EPSG:32614", t, fingerprint=name)


def build_mips(src):
    """In-memory mip chain for ArraySource tests (the engine uses memmaps on disk)."""
    prev = src.array
    for m in range(1, src.mip_count()):
        prev = box2(prev)
        src._mips[m] = prev


SPAN = 0.01  # degrees over which the gradient goes 0 -> 1 (keeps float32 resolution high)


def grad_r(lon):
    return (lon - (LON0 - SPAN / 2)) / SPAN


def grad_g(lat):
    return (lat - (LAT0 - SPAN / 2)) / SPAN


def gradient(lat, lon):
    out = np.ones(lat.shape + (4,), np.float32)
    out[..., 0] = grad_r(lon)   # linear in longitude
    out[..., 1] = grad_g(lat)   # linear in latitude
    out[..., 2] = 0.25
    return out


def test_control_grid_interpolation_error_is_negligible():
    src = utm_source(gradient, 1.0, 50.0)
    for L in (5, 11, 14, 18):
        page = page_for_latlon(L, LAT0, LON0)
        mp = resample.PageMapping(page, src)
        col, row = mp.sample_points(1)
        lat, lon = resample.texel_latlon(page)
        ec, er = src.lonlat_to_pixel(lon, lat)
        err_src_px = np.hypot(col - ec, row - er).max()
        err_texels = err_src_px / mp.footprint()
        assert err_texels < 1e-3, (L, err_texels)


@pytest.mark.parametrize("level", [12, 14, 16, 18])
def test_linear_gradient_is_preserved_at_every_scale(level):
    """A field linear in lon/lat must come out equal to its value at each texel centre.

    Symmetric filters preserve linear functions, so any error here is a position error:
    it catches half-pixel slips in the mip-chain or sampling conventions.
    """
    src = geo_source(gradient, 2e-6, 0.004)   # ~0.2 m pixels, ~800 m square
    build_mips(src)
    page = page_for_latlon(level, LAT0, LON0)
    img, (sub, mip, kernel, fp) = resample.reproject(page, src)
    lat, lon = resample.texel_latlon(page)
    inside = img[..., 3] > 0.999
    assert inside.sum() > 1000
    got = img[..., 0][inside] / img[..., 3][inside]
    want = grad_r(lon)[inside]
    # Tolerance: 1/50 of a texel's worth of the gradient.
    per_texel = np.abs(np.diff(grad_r(lon), axis=1)).mean()
    assert np.abs(got - want).max() < per_texel / 50, (level, sub, mip, kernel, fp)
    got_g = img[..., 1][inside] / img[..., 3][inside]
    per_texel_g = np.abs(np.diff(grad_g(lat), axis=0)).mean()
    assert np.abs(got_g - grad_g(lat)[inside]).max() < per_texel_g / 50


def test_downsampling_does_not_alias():
    def checker(lat, lon):
        n = lat.shape[0]
        c = ((np.arange(n)[:, None] + np.arange(n)[None, :]) % 2).astype(np.float32)
        out = np.ones(lat.shape + (4,), np.float32)
        out[..., :3] = c[..., None]
        return out
    src = geo_source(checker, 2e-6, 0.002)
    build_mips(src)
    page = page_for_latlon(13, LAT0, LON0)   # ~ 15 m texels over 0.2 m pixels
    img, (sub, mip, _, _) = resample.reproject(page, src)
    inside = img[..., 3] > 0.999
    vals = img[..., 0][inside]
    assert mip > 0 and sub == 4
    assert abs(vals.mean() - 0.5) < 0.01 and vals.std() < 0.01


def test_coverage_edge_lands_in_the_right_place():
    """Alpha = 0.5 where the source's edge is, to within a tenth of a texel."""
    edge_lon = LON0 + 0.0011

    def half(lat, lon):
        out = np.zeros(lat.shape + (4,), np.float32)
        out[lon < edge_lon] = 1.0
        return out
    src = geo_source(half, 2e-6, 0.004)
    build_mips(src)
    for level in (13, 15, 17, 18):
        page = page_for_latlon(level, LAT0, LON0 + 0.0011)
        img, _ = resample.reproject(page, src)
        lat, lon = resample.texel_latlon(page)
        r = 128
        a = img[r, :, 3]
        x = lon[r]
        # Crossing of alpha 0.5, interpolated between texels.
        i = np.nonzero((a[:-1] >= 0.5) & (a[1:] < 0.5))[0][0]
        f = (a[i] - 0.5) / (a[i] - a[i + 1])
        lon_cross = x[i] + f * (x[i + 1] - x[i])
        assert abs(lon_cross - edge_lon) < 0.1 * abs(x[1] - x[0]), level


def test_choose_filter():
    assert resample.choose_filter(0.7, 4) == (1, 0, "cubic")
    assert resample.choose_filter(1.5, 4) == (2, 0, "linear")
    assert resample.choose_filter(4.0, 4) == (4, 0, "linear")
    sub, mip, _ = resample.choose_filter(88.0, 4)
    assert sub == 4 and 0.5 < 88.0 / sub / 2 ** mip <= 1.0


def test_page_fully_outside_source_is_empty():
    src = geo_source(gradient, 1e-4, 0.01)
    build_mips(src)
    img, _ = resample.reproject(Page(3, 14, 0, 0), src)
    assert img is None

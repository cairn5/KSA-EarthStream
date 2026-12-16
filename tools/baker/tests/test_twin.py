"""The Python twin of the C# page bake (esbaker/twin.py, design 10 section 10.4)."""
import json
import os

import numpy as np
import pytest
import rasterio
from affine import Affine

from esbaker import pack, resample, twin
from esbaker.pages import Page, page_for_latlon
from esbaker.sources import ArraySource

FIXTURES = os.path.join(os.path.dirname(__file__), "..", "..", "..", "tests", "EarthStream.Bake.Tests", "Fixtures", "bake")
LAT0, LON0 = 25.99, -97.17


def _smooth_field(n, seed=3):
    rng = np.random.default_rng(seed)
    a = rng.integers(200, 3000, (n // 8 + 2, n // 8 + 2, 3)).astype(np.float64)
    big = np.kron(a, np.ones((8, 8, 1)))[:n, :n]
    return (big + rng.integers(0, 200, (n, n, 3))).astype(np.uint16)


@pytest.fixture(scope="module")
def cog_and_array(tmp_path_factory):
    """A 10 m-ish EPSG:4326 uint16 raster at Starbase, as a GeoTIFF and as the same data in an ArraySource."""
    n, px = 1024, 1.0 / 12000
    t = Affine(px, 0, LON0 - n * px / 2, 0, -px, LAT0 + n * px / 2)
    data = _smooth_field(n)
    data[:40, :40] = 0                       # a nodata corner
    path = str(tmp_path_factory.mktemp("twin") / "src.tif")
    with rasterio.open(path, "w", driver="GTiff", width=n, height=n, count=3, dtype="uint16", crs="EPSG:4326",
                       transform=t, nodata=0, tiled=True, blockxsize=256, blockysize=256, compress="deflate", predictor=2) as ds:
        ds.write(np.moveaxis(data, -1, 0))
    valid = (data != 0).all(axis=-1).astype(np.float32)
    arr = np.empty((n, n, 4), np.float32)
    arr[..., :3] = data.astype(np.float32) * twin.REFLECTANCE_SCALE * valid[..., None]
    arr[..., 3] = valid
    raster = twin.CogRaster(path, [path], (1, 2, 3), "reflectance", twin.REFLECTANCE_SCALE, 0.0, epsg=4326)
    return raster, ArraySource("a", arr, "EPSG:4326", t, fingerprint="a")


@pytest.mark.parametrize("level", [12, 14])
def test_reproject_levels_equals_resample_reproject_on_mip0(cog_and_array, level):
    """On level 0 the twin is resample.reproject itself: same mapping, filter and clamps (cubic at L14, 2x2 at L12)."""
    raster, arr_src = cog_and_array
    page = page_for_latlon(level, LAT0 + 0.003, LON0 - 0.002)
    got, pl = twin.reproject_levels(page, raster)
    want, (sub, mip, kernel, fp) = resample.reproject(page, arr_src)
    assert (pl.sub, pl.mip, pl.kernel, pl.level) == (sub, mip, kernel, 0)
    assert kernel == ("cubic" if level == 14 else "linear")
    np.testing.assert_array_equal(got, want)


def test_level_for_mip_is_nominal():
    r = object.__new__(twin.CogRaster)
    r.width, r.height = 5021, 6688
    r.level_shapes = [(6688, 5021), (3344, 2510), (1672, 1255), (836, 627)]   # the 120 m mosaic: floor-sized
    assert [r.level_for_mip(m) for m in range(5)] == [0, 1, 2, 3, 3]
    assert r.level_scale(1) == (2510 / 5021, 3344 / 6688)
    r.width, r.height = 1000, 1000
    r.level_shapes = [(1000, 1000), (250, 250)]                               # no /2 overview
    assert [r.level_for_mip(m) for m in range(4)] == [0, 0, 1, 1]


def test_source_naming():
    urls = twin.worldcover_urls(twin.parse_key("f3/L12/1790_1041"))
    assert [u.rsplit("/", 2)[-2:] for u in urls] == [
        ["N25", "ESA_WorldCover_10m_2021_v200_N25W098_S2RGBNIR.tif"],
        ["N26", "ESA_WorldCover_10m_2021_v200_N26W098_S2RGBNIR.tif"]]
    am = twin.worldcover_urls(page_for_latlon(10, -0.5, -179.99))
    assert [u[-25:] for u in am] == ["v200_S01E179_S2RGBNIR.tif", "v200_S01W180_S2RGBNIR.tif"]
    assert twin.mosaic_cells(twin.parse_key("f4/L8/250_115")) == [("2020/7/12", "31T"), ("2020/7/12", "32T")]
    assert twin.mosaic_cells(page_for_latlon(7, -33.9, 18.4)) == [("2020/1/11", "34H")]
    assert twin.mosaic_cells(page_for_latlon(6, 60.0, 5.0)) == [("2020/7/12", "31V"), ("2020/7/12", "32V")]
    assert twin.mosaic_urls("2020/7/12", "14R")[0] == "https://sentinel-s2-l2a-mosaic-120.s3.amazonaws.com/2020/7/12/14R/B04.tif"


def test_parse_key():
    assert twin.parse_key("f3/L12/1790_1041") == Page(3, 12, 1790, 1041)
    assert twin.parse_key("3,12,1790,1041") == Page(3, 12, 1790, 1041)


@pytest.mark.skipif(not os.path.exists(os.path.join(FIXTURES, "bake_fixtures.json")), reason="bake fixtures absent")
def test_fixture_pages_render_as_recorded():
    """The twin still renders the reference pages the C# tests compare against (no network)."""
    with open(os.path.join(FIXTURES, "bake_fixtures.json")) as f:
        manifest = json.load(f)
    opener = twin.map_opener({u: os.path.join(FIXTURES, p) for u, p in manifest["files"].items()})
    checked = 0
    for rec in manifest["pages"]:
        if rec["source"] == "cog":
            continue
        page = Page(rec["face"], rec["level"], rec["x"], rec["y"])
        rasters = (twin.worldcover_rasters if rec["source"] == "worldcover" else twin.mosaic_rasters)(page, opener)
        rgba, plans = twin.render(page, rasters, rec["tone"])
        with open(os.path.join(FIXTURES, rec["ref"]), "rb") as f:
            want = pack.decode_page(f.read(), pack.FLAG_CONSTANT if rec["constant"] else 0)
        np.testing.assert_array_equal(rgba, want, err_msg=rec["name"])
        assert [p["raster"] for p in rec["plans"]] == [name for name, _ in plans]
        checked += 1
    assert checked == 5


def test_compare_tool(tmp_path):
    import twin_page
    a = np.zeros((256, 256, 4), np.uint8)
    a[..., 3] = 255
    b = a.copy()
    b[10, 10, 0] = 5
    pa, pb = str(tmp_path / "a.espg"), str(tmp_path / "b.npy")
    twin_page.save_page(pa, a)
    twin_page.save_page(pb, b)
    st = twin_page.diff_stats(twin_page.load_page(pa), twin_page.load_page(pb))
    assert st["max"] == [5, 0, 0, 0] and st["frac_over_2"] == 1 / 65536
    assert twin_page.side_by_side(a, b).shape == (256, 256 * 3 + 8, 4)


def test_choose_filter_coarse():
    """The on-demand rule (C# Resampler.ChooseFilterCoarse): coarsest overview not finer than the texel, 1 or 2 sub-samples."""
    cases = [(0.7, 1, 0, "cubic"), (1.5, 2, 0, "linear"), (2.0, 1, 1, "linear"), (2.6, 2, 1, "linear"),
             (4.0, 1, 2, "linear"), (7.9, 2, 2, "linear"), (88.0, 2, 6, "linear")]
    for fp, sub, mip, kernel in cases:
        assert twin.choose_filter_coarse(fp, 4) == (sub, mip, kernel), fp

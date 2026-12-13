"""End-to-end lidar path on synthetic rasters: a 10 m shed with a crane spike, in UTM 14N like the USGS tiles."""

from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
import pytest
import rasterio
from pyproj import Transformer
from rasterio.transform import from_origin
from shapely.geometry import Polygon

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from build_buildings import detect_msh_mode  # noqa: E402
from esbuildings.classify import classify  # noqa: E402
from esbuildings.geo import TangentFrame  # noqa: E402
from esbuildings.osm import Footprint  # noqa: E402
from esbuildings.rasters import RasterSet  # noqa: E402

SITE = TangentFrame(25.996143841726674, -97.15441574026951)
CRS = "EPSG:26914"


def _write(path, arr, x0, y0):
    with rasterio.open(path, "w", driver="GTiff", width=arr.shape[1], height=arr.shape[0], count=1,
                       dtype="float32", crs=CRS, transform=from_origin(x0, y0, 1.0, 1.0), nodata=-999999.0) as ds:
        ds.write(arr.astype(np.float32), 1)


@pytest.fixture
def lidar(tmp_path):
    to_utm = Transformer.from_crs("EPSG:4326", CRS, always_xy=True)
    cx, cy = to_utm.transform(SITE.lon_deg, SITE.lat_deg)
    x0, y0 = np.floor(cx) - 200, np.floor(cy) + 200
    n = 400
    dem = np.full((n, n), 3.0)
    dem += np.linspace(0, 0.5, n)[None, :]          # gentle slope eastwards
    msh = dem.copy()
    # Shed: 20 m x 12 m, 10 m tall, centred on the site origin; one crane spike on it.
    r0, c0 = 200 - 6, 200 - 10
    msh[r0:r0 + 12, c0:c0 + 20] = dem[r0:r0 + 12, c0:c0 + 20] + 10.0
    msh[r0 + 5, c0 + 7] = dem[r0 + 5, c0 + 7] + 195.0
    msh[0:5, 0:5] = -999999.0                       # declared nodata
    _write(tmp_path / "dem.tif", dem, x0, y0)
    _write(tmp_path / "msh.tif", msh, x0, y0)
    # Mosaic onto a grid offset by half a pixel from the sources, to exercise the warp.
    bounds = (x0 + 0.5, y0 - n + 0.5, x0 + n - 0.5, y0 - 0.5)
    msh_set, dem_set = RasterSet([tmp_path / "msh.tif"], "msh"), RasterSet([tmp_path / "dem.tif"], "dem")
    return msh_set.mosaic(CRS, bounds), dem_set.mosaic(CRS, bounds)


def _footprint():
    # 20 x 12 m in the site plane, back to lon/lat.
    e = np.array([-10, 10, 10, -10.0])
    n = np.array([-6, -6, 6, 6.0])
    lat, lon = SITE.unproject_en(e, n)
    return Footprint("way", 1, {"building": "industrial"}, Polygon(zip(lon, lat)))


def test_ndsm_height_from_rasters(lidar):
    msh, dem = lidar
    spec = classify(_footprint(), SITE, msh, dem, [])
    assert spec.height_source == "ndsm"
    assert spec.height == pytest.approx(10.0, abs=0.2)
    assert spec.ndsm.rejected >= 1
    assert spec.ground_navd88 == pytest.approx(3.25, abs=0.1)


def test_detects_elevation_mode(lidar):
    msh, dem = lidar
    mode = detect_msh_mode(msh, dem, SITE, half_extent=150.0)
    assert mode["mode"] == "elevation"


def test_mosaic_marks_nodata_and_skips_far_tiles(lidar, tmp_path):
    msh, dem = lidar
    assert np.isnan(msh.data[:4, :4]).all()          # declared nodata stays NaN
    assert np.isfinite(dem.data).mean() > 0.99
    far = RasterSet([tmp_path / "dem.tif"], "dem").mosaic(CRS, (0.0, 0.0, 100.0, 100.0))
    assert far is None


def test_mosaic_from_compound_crs(tmp_path):
    # The USGS MSH tiles declare "UTM 14N + NAVD88"; warping them must not shift heights vertically.
    compound = "EPSG:26914+5703"
    arr = np.full((20, 20), 7.5, dtype=np.float32)
    with rasterio.open(tmp_path / "c.tif", "w", driver="GTiff", width=20, height=20, count=1, dtype="float32",
                       crs=compound, transform=from_origin(680000, 2876000, 1.0, 1.0), nodata=-9999.0) as ds:
        ds.write(arr, 1)
    g = RasterSet([tmp_path / "c.tif"], "c").mosaic(CRS, (680000, 2875980, 680020, 2876000))
    assert np.nanmax(np.abs(g.data - 7.5)) < 1e-6
    assert g.coverage == pytest.approx(1.0)

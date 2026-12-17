"""Extract a one-metre local grid from the USGS 3DEP bare-earth DEM used by lc39a_surface, with the site's ponds cut in.

Lidar has no ground under water, and some ponds are newer than the survey. The permanent ones (sitegen/sites/lc39a.json, "basins")
go below sea level, so that the game's own water fills them as it does the lagoons round the Cape.
"""
from pathlib import Path
import argparse
import gzip
import sys

import numpy as np
from pyproj import Transformer
import rasterio
from rasterio.windows import Window
from scipy.ndimage import map_coordinates


def basins(height, site):
    """Lower the mapped ponds to their floor, with a bank on each shore."""
    from rasterio.features import rasterize
    from rasterio.transform import from_origin
    from scipy.ndimage import distance_transform_edt
    spec = site.config["basins"]
    water = rasterize([site.polygon(way) for way in spec["ways"]], out_shape=height.shape, transform=from_origin(-511.5, 447.5, 1, 1)) > 0
    inside = distance_transform_edt(water)-distance_transform_edt(~water)
    share = np.clip(inside/spec["bankM"]+.5, 0, 1)
    return np.minimum(height, height*(1-share)+spec["floorM"]*share)


def extract(dem, output, site=None):
    lon, lat = -80.60412690984597, 28.60829876577433
    north, east = np.mgrid[447:-576:-1, -511:512]
    # KSA spherical tangent metres, north row first. Keep the original NAVD88 datum.
    phi = np.radians(lat)
    x, y = east/6371000, north/6371000
    horizontal = np.cos(phi) - y*np.sin(phi)
    longitude = lon + np.degrees(np.arctan2(x, horizontal))
    latitude = np.degrees(np.arctan2(np.sin(phi) + y*np.cos(phi), np.hypot(horizontal, x)))
    with rasterio.open(dem) as d:
        e, n = Transformer.from_crs(4326, d.crs, always_xy=True).transform(longitude, latitude)
        col, row = ~d.transform * (e, n)
        i, j = int(row.min())-2, int(col.min())-2
        data = d.read(1, window=Window(j, i, int(col.max())-j+4, int(row.max())-i+4), masked=True)
        h = map_coordinates(data.filled(np.nan), (row-i-.5, col-j-.5), order=1)
    if not np.all((h >= -5) & (h < 20)):
        raise ValueError("Incomplete or unexpected elevation at the Cape")
    if site is not None:
        h = basins(h, site)
    output.write_bytes(gzip.compress(np.rint(h*100).astype("<i2").tobytes(), mtime=0))


def draw(output):
    """The same grid as the game draws it, lower under the model of the mound."""
    from esbuildings import cape_plate
    h = cape_plate.drawn(cape_plate.survey())
    output.write_bytes(gzip.compress(np.rint(h*100).astype("<i2").tobytes(), mtime=0))


if __name__ == "__main__":
    here = Path(__file__).resolve()
    sys.path.insert(0, str(here.parent / "sitegen"))
    from launchsite import ROOT, Site
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=ROOT, help="data root: the map is sitegen/lc39a/map.json")
    extract(ROOT / "raw/lc39a/dem/ground.tif", here.parents[2] / "src/EarthStream.Core/Heights/CapeNavd88.bin.gz",
            Site("lc39a", parser.parse_args().root))
    draw(here.parents[2] / "src/EarthStream.Core/Heights/CapeDrawn.bin.gz")

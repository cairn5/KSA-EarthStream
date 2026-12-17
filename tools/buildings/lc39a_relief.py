"""Extract a one-metre local grid from the USGS 3DEP bare-earth DEM used by lc39a_surface."""
from pathlib import Path
import gzip

import numpy as np
from pyproj import Transformer
import rasterio
from rasterio.windows import Window
from scipy.ndimage import map_coordinates


def extract(dem, output):
    lon, lat = -80.60412690984597, 28.60829876577433
    north, east = np.mgrid[240:-241:-1, -240:241]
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
    output.write_bytes(gzip.compress(np.rint(h*100).astype("<i2").tobytes(), mtime=0))


if __name__ == "__main__":
    extract(Path("D:/KSAData/raw/lc39a/dem/ground.tif"),
            Path(__file__).resolve().parents[2] / "src/EarthStream.Core/Heights/CapeNavd88.bin.gz")

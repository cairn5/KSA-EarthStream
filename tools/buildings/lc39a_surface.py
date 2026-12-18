"""Make a one-metre surface raster over the mapped structures from Brevard EPT returns."""
from pathlib import Path
import sys
import shutil
from urllib.request import Request, urlopen

import numpy as np
from pyproj import Transformer
import rasterio
from rasterio.transform import from_origin

from esbuildings.osm import OsmExtract
from esbuildings.paths import DATA

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "roofs"))
from esroofs.ept import Ept

URL = "https://s3-us-west-2.amazonaws.com/usgs-lidar-public/FL_Peninsular_FDEM_Brevard_2018/"


def surface(root, osm):
    ept = Ept(root / "ept", allow_network=True, base_url=URL)
    merc = Transformer.from_crs(4326, 3857, always_xy=True)
    utm = Transformer.from_crs(3857, 26917, always_xy=True)
    boxes = [merc.transform_bounds(*f.outline_ll.bounds) for f in OsmExtract.load(osm).footprints()[0]]
    boxes = np.array(boxes) + [-6, -6, 6, 6]
    nodes, missing = ept.plan(boxes, 14)
    if missing or not nodes:
        raise RuntimeError(f"Incomplete hierarchy: {missing}")
    print(f"{len(nodes)} lidar nodes", flush=True)
    west, south, east, north = utm.transform_bounds(*boxes.min(axis=0)[:2], *boxes.max(axis=0)[2:])
    west, north = int(west), int(north) + 1
    grid = np.full((north - int(south), int(east) + 1 - west), -9999, dtype="float32")
    for key, _ in nodes:
        if not ept.fetch(key):
            raise RuntimeError(f"Missing node {key}")
        p = ept.read(key)
        x, y = utm.transform(p["x"], p["y"])
        i = np.floor(north - y).astype(int)
        j = np.floor(x - west).astype(int)
        ok = (i >= 0) & (i < grid.shape[0]) & (j >= 0) & (j < grid.shape[1])
        ok &= ~np.isin(p["cls"], [7, 18])
        np.maximum.at(grid, (i[ok], j[ok]), p["z"][ok])
    out = root / "msh"
    out.mkdir(exist_ok=True)
    with rasterio.open(out / "surface.tif", "w", driver="GTiff", crs="EPSG:26917",
                       transform=from_origin(west, north, 1, 1), count=1, height=grid.shape[0],
                       width=grid.shape[1], dtype=grid.dtype, nodata=-9999, compress="deflate") as dst:
        dst.write(grid, 1)


def fetch(path, url):
    if path.is_file():
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".part")
    request = Request(url, headers={"User-Agent": "EarthStream/1.0 (https://github.com/cairn5/KSA-EarthStream)"})
    with urlopen(request, timeout=120) as source, tmp.open("wb") as out:
        shutil.copyfileobj(source, out)
        if source.headers.get("Content-Length") and out.tell() != int(source.headers["Content-Length"]):
            raise IOError(f"Incomplete download of {path}")
    tmp.replace(path)


if __name__ == "__main__":
    root = DATA / "raw/lc39a"
    osm = root.parent / "osm/lc39a.json"
    fetch(osm, "https://api.openstreetmap.org/api/0.6/map.json?bbox=-80.612,28.600,-80.596,28.615")
    fetch(root / "dem/ground.tif", "https://prd-tnm.s3.amazonaws.com/StagedProducts/Elevation/1m/Projects/"
          "FL_Peninsular_FDEM_2018_D19_DRRA/TIFF/USGS_1M_17_x53y317_FL_Peninsular_FDEM_2018_D19_DRRA.tif")
    for name, tile in [("pad", "0803645w283645n"), ("east", "0803600w283645n")]:
        fetch(root / f"noaa/{name}.tif", "https://noaa-eri-pds.s3.amazonaws.com/2024_Hurricane_Milton/"
              f"20241013d_RGB/20241013dC{tile}.tif")
    surface(root, osm)

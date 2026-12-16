"""Crops ESA WorldCover 2021 (CC BY 4.0) round LC-39A, and what nearest-texel reading of it gives for the page of vegetation_fixtures.json."""
import json, sys, zlib
from pathlib import Path
import numpy as np, rasterio
from rasterio.windows import from_bounds
here = Path(__file__).parent
url = "/vsicurl/https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/ESA_WorldCover_10m_2021_v200_N27W081_Map.tif"
with rasterio.open(url) as d:
    w = from_bounds(-80.64, 28.57, -80.57, 28.65, d.transform).round_offsets().round_lengths()
    a = d.read(1, window=w)
    prof = dict(driver="GTiff", width=a.shape[1], height=a.shape[0], count=1, dtype="uint8", crs=d.crs, transform=d.window_transform(w),
                tiled=True, blockxsize=256, blockysize=256, compress="deflate")
with rasterio.open(here / "ground_lc39a.gtif", "w", **prof) as o:
    o.write(a, 1)
print(a.shape, dict(zip(*np.unique(a, return_counts=True))))

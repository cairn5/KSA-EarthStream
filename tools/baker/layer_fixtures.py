"""Makes the NOAA crop fixture of the on-demand layer tests (section 10.7b) from the local NOAA tile.

    python tools/baker/layer_fixtures.py [D:/KSAData/raw/imagery/noaa_14632/2022_684000e_2877000n_orthomosaic.tif]

Writes tests/EarthStream.Bake.Tests/Fixtures/layers/noaa14632_684000e_2877000n_crop.gtif: an 850 x 520 m window round
OLM-A at Starbase, all four bands (RGB, NIR), averaged to 1 m, DEFLATE with predictor 2, 256 x 256 tiles, overviews
2, 4 and 8, the tile's own CRS (EPSG:6343) and georeferencing. The tests serve it for that tile's URL, so the C# layer
reads it like the real file (the georeferencing, not the tile name, places the pixels). The other fixtures of the folder
are recorded by the C# opt-in test LayerLiveTests.LayerRecordFixtures (ES_RECORD=1).
"""
from __future__ import annotations

import os
import sys

import rasterio
from rasterio.enums import Resampling
from rasterio.transform import from_origin
from rasterio.windows import from_bounds

E0, E1, N0, N1 = 684100, 684950, 2876300, 2876820
RES = 1.0
HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "..", "..", "tests", "EarthStream.Bake.Tests", "Fixtures", "layers", "noaa14632_684000e_2877000n_crop.gtif")


def main():
    src_path = sys.argv[1] if len(sys.argv) > 1 else "D:/KSAData/raw/imagery/noaa_14632/2022_684000e_2877000n_orthomosaic.tif"
    with rasterio.open(src_path) as src:
        w, h = int((E1 - E0) / RES), int((N1 - N0) / RES)
        data = src.read(window=from_bounds(E0, N0, E1, N1, src.transform), out_shape=(src.count, h, w), resampling=Resampling.average)
        profile = dict(driver="GTiff", width=w, height=h, count=src.count, dtype="uint8", crs=src.crs,
                       transform=from_origin(E0, N1, RES, RES), tiled=True, blockxsize=256, blockysize=256,
                       compress="deflate", predictor=2, interleave="pixel")
    with rasterio.open(OUT, "w", **profile) as dst:
        dst.write(data)
    with rasterio.open(OUT, "r+") as dst:
        dst.build_overviews([2, 4, 8], Resampling.average)
    print(f"{os.path.normpath(OUT)}: {w} x {h}, {os.path.getsize(OUT)} bytes")


if __name__ == "__main__":
    main()

"""Two made-up USGS 1 m tiles of the same 10 km square (UTM 10, x71 y384, Vandenberg) with what is wrong in real ones:

  new.gtif.gz  the newest survey, 50 m high, with data in its western half only (as Boulder's newest);
  old.gtif.gz  an older one, 100 m high everywhere, whose smallest overview is all nodata (as all "one_meter" tiles looked at).

    D:\\KSAData\\venv\\Scripts\\python.exe -I tests\\EarthStream.Bake.Tests\\Fixtures\\lidar\\make_lidar_fixtures.py
"""
import gzip
import pathlib

import numpy as np
import rasterio
from rasterio.transform import from_origin
from rasterio.windows import Window

SIZE = 10012
HERE = pathlib.Path(__file__).resolve().parent


def make(name, values, nodata, last_empty):
    with rasterio.open(HERE / name, "w", driver="GTiff", width=SIZE, height=SIZE, count=1, dtype="float32", crs="EPSG:26910", nodata=nodata,
                       transform=from_origin(709994, 3840006, 1, 1), tiled=True, blockxsize=512, blockysize=512, compress="deflate", predictor=3, zlevel=9) as f:
        f.write(values, 1)
    with rasterio.Env(COMPRESS_OVERVIEW="DEFLATE", PREDICTOR_OVERVIEW="3", GDAL_TIFF_OVR_BLOCKSIZE="512"):
        with rasterio.open(HERE / name, "r+") as f:
            f.build_overviews([2, 4, 8, 16, 32], rasterio.enums.Resampling.nearest)
    if last_empty:
        with rasterio.open(HERE / name, "r+", OVERVIEW_LEVEL=4) as f:
            f.write(np.full((f.height, f.width), nodata, "float32"), 1)


new = np.full((SIZE, SIZE), -999999, "float32")
new[:, :SIZE // 2] = 50
make("new.gtif", new, -999999, False)
make("old.gtif", np.full((SIZE, SIZE), 100, "float32"), -3.4028234663852886e38, True)
for name in ("new.gtif", "old.gtif"):
    for level in (3, 4):
        with rasterio.open(HERE / name, OVERVIEW_LEVEL=level) as f:
            print(name, f.width, (HERE / name).stat().st_size, np.unique(f.read(1)))
    (HERE / (name + ".gz")).write_bytes(gzip.compress((HERE / name).read_bytes(), 9, mtime=0))
    (HERE / name).unlink()

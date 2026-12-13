"""Builds a tiny synthetic data root (rasters, GIBS png, Landsat, pyramid, OSM) around
Starbase so the viewer can be tested without the real downloads."""

import json
import os

import numpy as np
import rasterio
from PIL import Image
from rasterio.transform import from_origin
from rasterio.warp import transform

from viewerlib import cube, pyramid

OLM_A = (-97.15441574026951, 25.996143841726674)   # lon, lat


def _utm_origin(size_m):
    xs, ys = transform("EPSG:4326", "EPSG:32614", [OLM_A[0]], [OLM_A[1]])
    return xs[0] - size_m / 2, ys[0] + size_m / 2


def write_tif(path, data, crs, transform_, nodata=None):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    data = np.asarray(data)
    if data.ndim == 2:
        data = data[None]
    with rasterio.open(path, "w", driver="GTiff", width=data.shape[2], height=data.shape[1],
                       count=data.shape[0], dtype=data.dtype, crs=crs, transform=transform_,
                       nodata=nodata) as ds:
        ds.write(data)


def build(root):
    n, res = 400, 2.0                     # 800 m square centred on OLM-A
    west, north = _utm_origin(n * res)
    t = from_origin(west, north, res, res)
    yy, xx = np.mgrid[0:n, 0:n]

    rgbn = np.stack([xx * 255 // n, yy * 255 // n, np.full((n, n), 128), np.full((n, n), 50)]).astype(np.uint8)
    # NAD83(2011) / UTM 14N like the real NOAA tiles, so the datum shift path is exercised.
    write_tif(os.path.join(root, "raw/imagery/noaa_14632/test_rgbn.tif"), rgbn, "EPSG:6343", t)

    dem = (5 + 3 * np.sin(xx / 30.0) + yy * 0.01).astype(np.float32)
    dem[:, :40] = -9999                 # a strip of sea (nodata) on the west edge
    write_tif(os.path.join(root, "raw/elevation/usgs_1m/test_dem.tif"), dem, "EPSG:32614", t, -9999)

    msh = dem.copy()
    msh[180:220, 180:220] += 25.0         # a 80 m square, 25 m tall "building" at the centre
    write_tif(os.path.join(root, "raw/elevation/usgs_msh/test_msh.tif"), msh, "EPSG:32614", t, -9999)

    # GIBS level-7 tile holding Starbase, with a bright 'city' near the centre of the tile.
    row, col = int((90 - OLM_A[1]) // 2.25), int((OLM_A[0] + 180) // 2.25)
    png = np.zeros((512, 512, 3), np.uint8)
    png[200:300, 200:300] = (255, 230, 150)
    p = os.path.join(root, f"raw/night/gibs_viirs_2016_l7/{row}_{col}.png")
    os.makedirs(os.path.dirname(p), exist_ok=True)
    Image.fromarray(png).save(p)

    # Landsat tile folder covering lon -98..-97, lat 25..27 at 0.01 deg (Starbase inside).
    lt = from_origin(-98.0, 27.0, 0.01, 0.01)
    for i, band in enumerate(("red", "green", "blue")):
        a = (40 + 30 * i + (np.mgrid[0:200, 0:100][0] % 50)).astype(np.uint8)
        write_tif(os.path.join(root, f"raw/global/olm_landsat_v2_202507/098W_25N/{band}.tif"),
                  a, "EPSG:4326", lt, 0)

    # Baked pyramid: the L14 page holding OLM-A painted red with full coverage, and its L12
    # ancestor painted blue so fallback is visible.
    face, u, v = cube.dir_to_face_uv(*cube.lonlat_to_dir(*OLM_A))
    proot = os.path.join(root, "pyramid", "test_layer")
    for level, colour in ((14, (255, 0, 0, 255)), (12, (0, 0, 255, 255))):
        px, py, _, _ = cube.page_coords(u, v, level)
        img = np.zeros((256, 256, 4), np.uint8)
        img[:] = colour
        key = int(cube.page_key(face, level, int(py), int(px)))
        pyramid.write_pack(os.path.join(proot, f"f{int(face)}", f"L{level}.pack"), {key: img})
    with open(os.path.join(proot, "layer.json"), "w", encoding="utf-8") as f:
        json.dump({"name": "test_layer", "kind": "albedo", "format": "rgba8-deflate", "pageSize": 256,
                   "gutter": 8, "minLevel": 11, "maxLevel": 14, "priority": 100}, f)

    # OSM: one closed building way, one 2-way multipolygon relation with a hole, coastline.
    lon, lat = OLM_A
    nodes = {}

    def node(i, dx, dy):
        nodes[i] = {"type": "node", "id": i, "lon": lon + dx, "lat": lat + dy}
        return i

    sq = [node(i + 1, dx, dy) for i, (dx, dy) in enumerate([(0, 0), (0.001, 0), (0.001, 0.001), (0, 0.001)])]
    big = [node(i + 11, dx, dy) for i, (dx, dy) in enumerate([(-0.01, -0.01), (0.01, -0.01), (0.01, 0.01), (-0.01, 0.01)])]
    hole = [node(i + 21, dx, dy) for i, (dx, dy) in enumerate([(-0.002, -0.002), (-0.001, -0.002), (-0.001, -0.001)])]
    ways = [
        {"type": "way", "id": 100, "nodes": sq + sq[:1], "tags": {"building": "yes", "name": "Box"}},
        {"type": "way", "id": 101, "nodes": [big[0], big[1], big[2]]},
        {"type": "way", "id": 102, "nodes": [big[0], big[3], big[2]]},     # reversed second half
        {"type": "way", "id": 103, "nodes": hole + hole[:1]},
        {"type": "way", "id": 104, "nodes": [big[1], big[2]], "tags": {"natural": "coastline"}},
        {"type": "way", "id": 105, "nodes": [sq[0], sq[1]], "tags": {"highway": "track"}},
    ]
    rel = {"type": "relation", "id": 200, "tags": {"type": "multipolygon", "aeroway": "launchpad", "name": "Pad"},
           "members": [{"type": "way", "ref": 101, "role": "outer"}, {"type": "way", "ref": 102, "role": "outer"},
                       {"type": "way", "ref": 103, "role": "inner"}]}
    p = os.path.join(root, "raw/osm/starbase_osm_map_20261212.json")
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8") as f:
        json.dump({"elements": list(nodes.values()) + ways + [rel]}, f)
    return root

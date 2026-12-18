"""Prepare a north-up control map and separate satellite/aerial style inputs for LC-39A."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
from urllib.request import Request, urlopen

import numpy as np
from PIL import Image, ImageDraw
import rasterio
from rasterio.windows import Window

ORIGIN = (-80.60412690984597, 28.60829876577433)
OSM_URL = 'https://api.openstreetmap.org/api/0.6/map.json?bbox=-80.612,28.600,-80.596,28.615'
SCENE = 'S2A_17RNM_20261207_0_L2A'
SENTINEL = 'https://sentinel-cogs.s3.us-west-2.amazonaws.com/sentinel-s2-l2a-cogs/17/R/NM/2026/12/' + SCENE
W, H, PPM = 1024, 1216, 6.75


def en(node):
    lon, lat = ORIGIN
    return (math.radians(node['lon']-lon)*6371000*math.cos(math.radians(lat)),
            math.radians(node['lat']-lat)*6371000)


def xy(point):
    x, y = point
    return round(W/2+(x+6.5)*PPM), round(H/2-y*PPM)


def layout(extract):
    nodes = {n['id']: en(n) for n in extract['elements'] if n['type'] == 'node'}
    ways = {n['id']: n for n in extract['elements'] if n['type'] == 'way'}

    def path(k):
        return [nodes[j] for j in ways[k]['nodes']]

    im = Image.new('RGB', (W,H), 'black')
    draw = ImageDraw.Draw(im)

    def line(points, lum=255, width=2):
        draw.line([xy(p) for p in points], fill=(lum,)*3, width=width, joint='curve')

    # Soft constraints for inferred slab joints and approach lanes. Harder edges
    # follow the two mouths and the level deck in esbuildings/cape_plate.py.
    for i in range(-13, 12):
        line([(6*i, -88), (6*i, 88)], 55, 1)
    for j in range(-14, 15):
        line([(-78, j*6), (65, j*6)], 55, 1)
    for d in [-1, 1]:
        line([(d*13, -88), (d*13, -17)], 180, 2)
        for y in range(-86, -20, 5):
            line([(d*15, y), (d*15, y+2.5)], 160, 2)
        line([(d*18, 88), (d*15, 66), (d*8, 52), (d*8, 16), (-d*8, 16)], 235, 2)
        line([(d*8, -69), (d*8, -16), (-d*8, -16)], 235, 2)
    line([(-54,-69), (-54,52), (40,52), (40,-69), (-54,-69)], 188)
    for k in (1218943722, 1496277675, 1496277676):
        line(path(k), 158)
    line(path(568771622), 255, 3)
    # Raised buildings are separate meshes. Their outlines become false painted markings.
    draw.ellipse([xy((-11,11)), xy((11,-11))], outline='white', width=2)
    return im, ways[568771622]['timestamp']


def satellite(root):
    # Check local classifications, since the cloud fraction of a whole scene
    # says little about the launch complex. The regional colour guide is 720 m square.
    for asset, name in [('SCL', 'scl'), ('TCI', 'visual')]:
        local = root / (name+'-20261207.tif')
        if not local.exists():
            from pyproj import Transformer
            with rasterio.Env(GDAL_DISABLE_READDIR_ON_OPEN='EMPTY_DIR'):
                with rasterio.open('/vsicurl/'+SENTINEL+'/'+asset+'.tif') as ds:
                    i,j = ds.index(*Transformer.from_crs(4326,ds.crs,always_xy=True).transform(*ORIGIN))
                    r = round(1000/ds.res[0])
                    w = Window(j-r,i-r,r*2,r*2)
                    data = ds.read(window=w)
                    with rasterio.open(local, 'w', driver='GTiff', height=2*r, width=2*r, crs=ds.crs,
                                       count=ds.count, dtype=data.dtype, transform=ds.window_transform(w)) as sub:
                        sub.write(data)
        with rasterio.open(local) as ds:
            r = ds.width//2
            if asset == 'SCL':
                if not np.isin(ds.read(1, window=Window(r-12,r-12,24,24)), [4,5]).all():
                    raise ValueError('Check Sentinel scene for shadow or cloud')
            else:
                return Image.fromarray(ds.read(window=Window(r-36,r-36,72,72)).transpose(1,2,0))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path(os.environ.get('EARTHSTREAM_DATA') or 'D:/KSAData')/'sitegen')
    parser.add_argument('--osm', type=Path, help='Use a saved LC-39A map extract')
    args = parser.parse_args()
    folder = args.root/'lc39a'
    folder.mkdir(exist_ok=True, parents=True)
    raw = folder/'map.json'
    if args.osm:
        if args.osm.resolve() != raw.resolve():
            shutil.copyfile(args.osm, raw)
    else:
        with urlopen(Request(OSM_URL, headers={'User-Agent': 'EarthStream site authoring/1.0'}), timeout=30) as r:
            content = r.read()
        json.loads(content)
        raw.write_bytes(content)
    extract = json.loads(raw.read_bytes())
    guide, timestamp = layout(extract)
    guide.save(folder/'layout.png')
    satellite(folder).save(folder/'satellite.png')
    # A clean patch south of the tower, sampled from the earlier flight for material detail only.
    with rasterio.open(args.root.parent/'raw/lc39a/noaa/pad.tif') as ds:
        row,col = ds.index(ORIGIN[0]-2/97620, ORIGIN[1]-156/111195)
        rgb = ds.read([1,2,3], window=Window(col-220,row-220,440,440))
        Image.fromarray(rgb.transpose(1,2,0)).save(folder/'apron.png')
    sources = dict(originLonLat=ORIGIN, layout='OpenStreetMap contributors (ODbL)', osm=OSM_URL,
                   osmSHA256=hashlib.sha256(raw.read_bytes()).hexdigest(), padWay=568771622,
                   padWayEdited=timestamp, latestEdit=max(e['timestamp'] for e in extract['elements']),
                   satellite='Contains modified Copernicus Sentinel data (2026)', scene=SCENE,
                   aerial='NOAA NGS Hurricane Milton 2024-10-13', pixelsPerMetre=PPM,
                   design='Apron perimeter, grid, launch ring and lanes are inferred.')
    (folder/'sources.json').write_text(json.dumps(sources, indent=2)+'\n', encoding='utf-8')


if __name__ == '__main__':
    main()

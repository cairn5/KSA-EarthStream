"""Build a metre-grid reference for the entire LC-39A compound and southern hangar."""
import argparse
import hashlib
from urllib.request import urlopen
import json
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw
import rasterio
from rasterio.warp import reproject, Resampling
from rasterio.transform import from_bounds

if __package__:
    from .guides import ORIGIN, en
else:
    from guides import ORIGIN, en

NAIP = 'fl_m_2808028_nw_17_030_20250730'
URL = ('https://planetarycomputer.microsoft.com/api/data/v1/item/bbox/'
       '-80.60937,28.60312,-80.59888,28.61233/3584x3584.tif?collection=naip&item='
       + NAIP + '&assets=image&bidx=1&bidx=2&bidx=3')
SIZE = 1024
BOUNDS = (-512, -576, 512, 448)


def point(east, north, scale=1):
    return round((east - BOUNDS[0])*scale), round((BOUNDS[3] - north)*scale)


def plan(extract, satellite):
    scale = satellite.width / SIZE
    nodes = {n['id']: point(*en(n), scale) for n in extract['elements'] if n['type'] == 'node'}
    ways = {w['id']: w for w in extract['elements'] if w['type'] == 'way'}
    # Limit clipped bright concrete and deep scrub shadows in the colour reference.
    base = satellite.convert('RGB').point(lambda v: 36 + .68*v)
    draw = ImageDraw.Draw(base)
    layers = [[] for _ in range(6)]
    for w in ways.values():
        t = w.get('tags', {})
        pts = [nodes[j] for j in w['nodes']]
        if t.get('landuse') == 'construction':
            # Apply before mapped drainage, grass, roads and foundation polygons.
            if pts[0] == pts[-1]:
                draw.polygon(pts, fill='#c6bba5')
        if t.get('natural') in ('water','wetland','wood','scrub'):
            color = {'water':'#315963','wetland':'#59653f'}.get(t['natural'], '#455635')
            layers[0].append((pts, color, 0))
        if t.get('landuse') == 'grass':
            layers[1].append((pts, '#7d9957', 0))
        if t.get('aeroway') == 'apron':
            layers[2].append((pts, '#bab6ab', 0))
        if 'highway' in t:
            width = {'footway':2, 'track':4, 'unclassified':9}.get(t['highway'], 6)
            layers[3].append((pts, '#99988e', width))
        if 'railway' in t or t.get('barrier') == 'retaining_wall':
            layers[4].append((pts, '#746e63', 1))
        if t.get('aeroway') == 'flame_trench':
            layers[4].append((pts, '#98928a', 0 if pts[0] == pts[-1] else 10))
        if 'building' in t or t.get('man_made') in ('storage_tank','tower'):
            layers[5].append((pts, '#c8c6bc', 0))
    for layer in layers:
        for pts, color, width in layer:
            if width:
                draw.line(pts, fill=color, width=round(width*scale), joint='curve')
            elif pts[0] == pts[-1] and len(pts) >= 4:
                draw.polygon(pts, fill=color)
    return base


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path('D:/KSAData/sitegen'))
    folder = parser.parse_args().root / 'lc39a'
    extract = json.loads((folder/'map.json').read_bytes())
    src = json.loads((folder/'sources.json').read_bytes())
    lon, lat = ORIGIN
    crs = f'+proj=eqc +lat_ts={lat} +lon_0={lon} +lat_0={lat} +R=6371000 +units=m'
    rgb = np.zeros((3,SIZE,SIZE), dtype=np.uint8)
    photo = folder/'naip-20250730.tif'
    # The imagery service caps this request at 2048 pixels.
    if not photo.exists():
        with urlopen(URL, timeout=120) as response:
            photo.write_bytes(response.read())
    with rasterio.open(photo) as ds:
        reproject(rasterio.band(ds, [1,2,3]), rgb, dst_crs=crs,
                  dst_transform=from_bounds(*BOUNDS, SIZE, SIZE), resampling=Resampling.bilinear)
    satellite = Image.fromarray(rgb.transpose(1,2,0))
    satellite.save(folder/'facility-naip.png')
    plan(extract, satellite).save(folder/'facility-plan.png')
    for key in ('satellite', 'scene', 'aerial'):
        src.pop(key, None)
    src.update(aerial='USDA NAIP 2025-07-30', item=NAIP, url=URL,
               sha256=hashlib.sha256(photo.read_bytes()).hexdigest(), boundsENMetres=BOUNDS, pixelsPerMetre=1, launchPixel=point(0,0),
               design='Inferred surface colours and road widths. Building polygons denote ground pads.',
               facilityWay=1316188252)
    (folder/'facility.json').write_text(json.dumps(src, indent=2)+'\n', encoding='utf-8')


if __name__ == '__main__':
    main()

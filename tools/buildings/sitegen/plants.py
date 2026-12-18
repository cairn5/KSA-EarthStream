"""Where trees and bushes really stand round one site, from lidar, as the mask the game grows its plants from.

The worldwide canopy map EarthStream streams misses low coastal woods. This measures the tops of the vegetation and writes
sitegen/<site>/plants.esmk, an ESCM mask (docs/format.md 3b) the mod lays over that map. R is the canopy map's own density:
0.6 x ramp(height, 1..3 m) + 0.4 x ramp(height, 3..10 m). G says what to do: 0 leaves the streamed map alone, 252 is ground that
stays clear, 255 takes this density and the streamed map's kind of open ground.
"""
import argparse
from pathlib import Path
import struct
import sys
import zlib

import numpy as np
from PIL import Image
from rasterio.features import rasterize
from rasterio.transform import from_bounds
from scipy import ndimage as ndi

HERE = Path(__file__).resolve()
sys.path[:0] = [str(HERE.parents[1]), str(HERE.parents[2]/'baker'), str(HERE.parents[2]/'roofs')]
if __package__:
    from .launchsite import RADIUS, Site, arguments, save
else:
    from launchsite import RADIUS, Site, arguments, save

LEVEL, PAYLOAD = 13, 240
CELL = 2.0
TAPER_M = 300   # the plants thin out over the rim, so the mask has no edge
CLEAR, GROW = 252, 255


def ramp(h, lo, hi):
    return np.clip((h-lo)/(hi-lo), 0, 1)


def density(height):
    return .6*ramp(height, 1, 3)+.4*ramp(height, 3, 10)


def area(site):
    m = site.config['lidar']['marginM']
    w, s, e, n = site.bounds
    return w-m, s-m, e+m, n+m


def canopy(site):
    """Height of the highest return over bare ground in every cell."""
    import rasterio
    from pyproj import Transformer
    from rasterio.warp import Resampling, reproject
    from esroofs.ept import Ept
    spec = site.config['lidar']
    bounds = area(site)
    n = int((bounds[2]-bounds[0])/CELL)
    to_local = Transformer.from_crs('EPSG:3857', site.crs(), always_xy=True)
    w, s, e, t = Transformer.from_crs(site.crs(), 'EPSG:3857', always_xy=True).transform_bounds(*bounds)
    ept = Ept(site.root/spec['ept'], allow_network=True, base_url=spec['url'])
    nodes, missing = ept.plan(np.array([[w, s, e, t]]), spec['depth'])
    if missing or not nodes:
        raise RuntimeError(f'Incomplete lidar index: {missing}')
    new = [k for k, _ in nodes if not ept.has(k)]
    print(f'{len(nodes)} lidar nodes, {len(new)} to fetch', flush=True)
    top = np.full((n, n), -np.inf, np.float32)
    for key, _ in nodes:
        if not ept.fetch(key):
            raise RuntimeError(f'Missing lidar node {key}')
        p = ept.read(key)
        x, y = to_local.transform(p['x'], p['y'])
        i, j = np.floor((bounds[3]-y)/CELL).astype(int), np.floor((x-bounds[0])/CELL).astype(int)
        ok = (i >= 0) & (i < n) & (j >= 0) & (j < n) & ~np.isin(p['cls'], [7, 18])
        np.maximum.at(top, (i[ok], j[ok]), p['z'][ok].astype(np.float32))
    ground = np.full((n, n), np.nan, np.float32)
    with rasterio.open(site.root/spec['dem']) as dem:
        reproject(rasterio.band(dem, 1), ground, dst_crs=site.crs(), dst_transform=from_bounds(*bounds, n, n),
                  dst_nodata=np.nan, resampling=Resampling.average)
    empty = ~np.isfinite(top)
    print(f'{empty.mean():.1%} of the cells have no return', flush=True)
    height = np.nan_to_num(np.clip(np.where(empty, 0, top-ground), 0, 40))
    return np.where(empty, ndi.median_filter(height, 3), height)


def mask(site, height, cover):
    """The density and instruction of every mask texel over the plate."""
    from esbaker import cubemap
    from esbuildings.geo import TangentFrame
    frame = TangentFrame(site.lat, site.lon)
    west, south, right, top = area(site)
    margin = site.config['lidar']['marginM']
    cover = np.pad(cover, margin)
    east, north = np.meshgrid([west, right], [south, top])
    face, u, v = cubemap.latlon_to_face_uv(*frame.unproject_en(east, north))
    face = int(face.ravel()[0])
    edge = PAYLOAD << LEVEL
    x0, x1, y0, y1 = (int(f(q.min() if f is np.floor else q.max())) for q, f in ((u*edge, np.floor), (u*edge, np.ceil), (v*edge, np.floor), (v*edge, np.ceil)))
    sub = (np.arange(4)+.5)/4
    uu = ((x0+np.arange(x1-x0))[:, None]+sub).ravel()/edge
    vv = ((y0+np.arange(y1-y0))[:, None]+sub).ravel()/edge
    lat, lon = cubemap.face_uv_to_latlon(face, *np.meshgrid(uu, vv))
    e, n = frame.project_en(lat, lon)
    rim = np.minimum(np.minimum(e-west, right-e), np.minimum(n-south, top-n))

    def at(grid, pitch):
        i = ((top-n)/pitch).astype(int).clip(0, grid.shape[0]-1)
        return grid[i, ((e-west)/pitch).astype(int).clip(0, grid.shape[1]-1)]

    def mean(a):
        return a.reshape(y1-y0, 4, x1-x0, 4).mean(axis=(1, 3))
    clear = mean(at(cover, 1) > .35) > .25
    grow = mean(at(density(height), CELL)*np.clip(rim/TAPER_M, 0, 1))
    whole = mean(rim > 0) == 1
    grow[clear] = 0
    data = np.zeros((y1-y0, x1-x0, 2), np.uint8)
    data[..., 0] = np.rint(grow*255)
    data[..., 1] = np.where(clear, CLEAR, GROW)
    data[~whole] = 0
    return face, x0, y0, data


def write(path, face, x0, y0, data):
    h, w = data.shape[:2]
    path.write_bytes(b'ESCM'+struct.pack('<8I', 1, face, LEVEL, x0, y0, w, h, 2)+zlib.compress(data.tobytes(), 9))


def main():
    site = Site(*(lambda a: (a.site, a.root))(arguments(argparse.ArgumentParser(description=__doc__)).parse_args()))
    cover = np.asarray(Image.open(site.folder/'coverage.png'))/255.
    # Where nothing tall grows the streamed map knows better: then only the compound is cleared.
    measured = site.config.get('plants') != 'streamed'
    height = canopy(site) if measured else np.zeros((int((site.size+2*site.config['lidar']['marginM'])/CELL),)*2, np.float32)
    # Wires and masts outside the compound are not woods.
    built = [p for w, (tags, _) in site.map.items() if 'building' in tags or 'man_made' in tags for p in [site.polygon(w)] if p]
    w, s, e, n = area(site)
    height[rasterize([p.buffer(4) for p in built], out_shape=height.shape, transform=from_bounds(w, s, e, n, *height.shape[::-1])) > 0] = 0
    height = np.minimum(height, ndi.maximum_filter(ndi.minimum_filter(height, 2), 3)+2)
    save(site.folder/'canopy.png', (np.clip(height/12, 0, 1)*255).astype(np.uint8))
    face, x0, y0, data = mask(site, height, cover)
    if not measured:
        data[data[..., 1] == GROW] = 0
    write(site.folder/'plants.esmk', face, x0, y0, data)
    grown = data[data[..., 1] == GROW][:, 0]
    if not measured:
        print(site.folder/'plants.esmk', data.shape, 'clears the compound, leaves the rest to the streamed map')
        return
    print(site.folder/'plants.esmk', data.shape, f'outside the plate {np.mean(grown > 38):.0%} has plants, {np.mean(grown > 226):.0%} trees over 8 m')


if __name__ == '__main__':
    main()

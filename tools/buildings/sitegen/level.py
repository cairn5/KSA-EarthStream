"""Level the ground of one site in a finished height layer: the survey is older than the site that stands on it now.

Reads the site's `levels` and `basins` and writes <root>/<layer>, a copy of <source>/<layer> (the data root) with every page that touches them
changed, at all levels. Inside an area the ground takes its level, water or not; outside it goes back to the survey over blendM.
Areas follow each other, so a pad can stand on its site. Physics and the drawn ground both read this layer.
"""
import argparse
import os
from pathlib import Path
import shutil
import sys

import numpy as np
import shapely
from shapely.geometry import Point, Polygon

HERE = Path(__file__).resolve()
sys.path[:0] = [str(HERE.parents[1]), str(HERE.parents[2]/'baker')]
if __package__:
    from .launchsite import ROOT, Site, arguments
else:
    from launchsite import ROOT, Site, arguments


def areas(site):
    """(outline, level, blend) in order."""
    for a in site.config['levels']['areas']:
        if a.get('compound'):
            shape = site.compound()
        elif 'circleEN' in a:
            east, north, radius = a['circleEN']
            shape = Point(east, north).buffer(radius, 64)
        else:
            shape = Polygon(a['outlineEN'])
        yield shape, float(a['levelM']), float(a['blendM'])


def smooth(t):
    t = np.clip(t, 0, 1)
    return t*t*(3-2*t)


def level(site, east, north, height):
    """The height of points (metres from the marker) once the site is built."""
    out, at = height.astype(np.float64).copy(), shapely.points(east, north)
    for shape, to, blend in areas(site):
        shapely.prepare(shape)
        own = 1-smooth(shapely.distance(shape, at)/blend)
        out += (to-out)*own
    pond, spec = site.ways('basins'), site.config.get('basins', {})
    if not pond.is_empty:
        shapely.prepare(pond)
        inside = shapely.contains(pond, at)
        depth = smooth(shapely.distance(pond.boundary, at)/spec['bankM'])*inside
        out += (spec['floorM']-out)*depth
    return out


def main():
    parser = arguments(argparse.ArgumentParser(description=__doc__))
    parser.add_argument('--source', type=Path, default=ROOT, help='data root the layer is read from')
    args = parser.parse_args()
    from esbaker import cubemap, heightcodec, pack, pages
    from esbuildings.geo import TangentFrame
    site = Site(args.site, args.root)
    name = site.config['levels']['layer']
    source, target = args.source/name, args.root/name
    if source.resolve() == target.resolve():
        raise SystemExit('Level into a staging root: the game reads the live layer')
    target.mkdir(parents=True, exist_ok=True)
    for file in source.glob('*.json'):
        shutil.copy2(file, target/file.name)
    frame = TangentFrame(site.lat, site.lon)
    w, s, e, n = np.array([a.buffer(b).bounds for a, _, b in areas(site)]).T
    box = w.min(), s.min(), e.max(), n.max()
    lat, lon = frame.unproject_en(*np.meshgrid([box[0], box[2]], [box[1], box[3]]))
    face, u, v = cubemap.latlon_to_face_uv(lat, lon)
    face = int(np.ravel(face)[0])
    for path in sorted(source.glob(f'f{face}/L*.pack'), key=lambda p: int(p.stem[1:])):
        z = int(path.stem[1:])
        with pack.PackReader(str(path)) as old:
            changed = {}
            edge = 8/240
            for x in range(int(u.min()*(1 << z)-edge), int(u.max()*(1 << z)+edge)+1):
                for y in range(int(v.min()*(1 << z)-edge), int(v.max()*(1 << z)+edge)+1):
                    page = pages.Page(face, z, x, y)
                    if page.key not in old.by_key:
                        continue
                    rgba = old.page(page.key)
                    height, cover = heightcodec.decode(rgba)
                    # A coarse texel takes its share of the site.
                    sub = 1 if z >= 14 else 4
                    uu, vv = pages.texel_centre_uv(page, sub)
                    east, north = frame.project_en(*cubemap.face_uv_to_latlon(face, uu, vv))
                    near = (east > box[0]) & (east < box[2]) & (north > box[1]) & (north < box[3])
                    if not near.any():
                        continue
                    fine = np.repeat(np.repeat(height, sub, 0), sub, 1)
                    new = fine.copy()
                    new[near] = level(site, east[near], north[near], fine[near])
                    step = (new-fine).reshape(256, sub, 256, sub).mean(axis=(1, 3))
                    if np.abs(step).max() < heightcodec.STEP_M/2:
                        continue
                    word = heightcodec.height_to_code(height+step) | (cover.astype(np.uint32) << np.uint32(22))
                    changed[page.key] = pack.encode_page(word.astype('<u4').view(np.uint8).reshape(256, 256, 4))
            blob = lambda key: changed.get(key) or old.blob(key)
            items = [(k.key, *((len(changed[k.key][0]), changed[k.key][1]) if k.key in changed else (k.length, k.flags))) for k in old.entries]
            os.makedirs(target/f'f{face}', exist_ok=True)
            pack.write_pack(str(target/f'f{face}'/path.name), items, blob)
        print(path.name, len(changed), 'of', len(items), 'pages', flush=True)


if __name__ == '__main__':
    main()

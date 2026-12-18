"""One launch site of the ground bake: its settings file, frame, photos and map, all on one grid of metres, north up."""
import hashlib
import json
import os
from pathlib import Path
from urllib.request import urlopen

import numpy as np
from PIL import Image
import rasterio
from rasterio.features import rasterize
from rasterio.transform import from_bounds
from rasterio.warp import Resampling, reproject
from shapely.geometry import LineString, Polygon
from shapely.ops import unary_union

ROOT = Path(os.environ.get('EARTHSTREAM_DATA') or 'D:/KSAData')   # the data root; the game reads <root>/sitegen
SITES = Path(__file__).with_name('sites')
RADIUS = 6371000.0
SERVICE = 'https://planetarycomputer.microsoft.com/api/data/v1/item/bbox/'


def names():
    return sorted(p.stem for p in SITES.glob('*.json'))


def arguments(parser):
    parser.add_argument('site', choices=names())
    parser.add_argument('--root', type=Path, default=ROOT, help='data root: results go under sitegen/<site>')
    return parser


class Site:
    def __init__(self, name, root=ROOT):
        self.config = json.loads((SITES/f'{name}.json').read_text(encoding='utf-8'))
        self.name, self.root = name, Path(root)
        self.folder = self.root/'sitegen'/name
        self.lat, self.lon = self.config['marker']['lat'], self.config['marker']['lon']
        self.bounds = tuple(self.config['boundsENMetres'])
        west, south, east, north = self.bounds
        if east-west != north-south:
            raise ValueError('The plate must be square')
        self.size = int(east-west)
        self._map = None

    # ---- frame ----
    def crs(self, lat=None, lon=None):
        lat, lon = lat or self.lat, lon or self.lon
        return f'+proj=eqc +lat_ts={lat} +lon_0={lon} +lat_0={lat} +R={RADIUS} +units=m'

    def en(self, lat, lon):
        return (np.radians(np.asarray(lon)-self.lon)*RADIUS*np.cos(np.radians(self.lat)),
                np.radians(np.asarray(lat)-self.lat)*RADIUS)

    def latlon(self, east, north):
        return (self.lat + np.degrees(np.asarray(north)/RADIUS),
                self.lon + np.degrees(np.asarray(east)/(RADIUS*np.cos(np.radians(self.lat)))))

    def grid(self, pitch=1.0):
        """East and north of every pixel centre."""
        n = round(self.size/pitch)
        at = (np.arange(n)+.5)*pitch
        return np.meshgrid(self.bounds[0]+at, self.bounds[3]-at)

    # ---- map ----
    @property
    def map(self):
        if self._map is None:
            raw = (self.folder/'map.json').read_bytes()
            self.map_sha256 = hashlib.sha256(raw).hexdigest()
            data = json.loads(raw)
            nodes = {n['id']: self.en(n['lat'], n['lon']) for n in data['elements'] if n['type'] == 'node'}
            self._map = {w['id']: (w.get('tags', {}), np.array([nodes[j] for j in w['nodes'] if j in nodes], float).reshape(-1, 2))
                         for w in data['elements'] if w['type'] == 'way'}
        return self._map

    def polygon(self, way):
        points = self.map[way][1]
        return Polygon(points).buffer(0) if len(points) >= 4 and np.allclose(points[0], points[-1]) else None

    def line(self, way, width):
        points = self.map[way][1]
        return LineString(points).buffer(width/2) if len(points) >= 2 else None

    def ways(self, key):
        return unary_union([p for p in map(self.polygon, self.config.get(key, {}).get('ways', [])) if p])

    def compound(self):
        """What the plate covers: outlines of the map, and the settings' own where the map has none."""
        c = self.config
        return unary_union([p for p in map(self.polygon, c['compoundWays']) if p]+[Polygon(p) for p in c.get('compoundEN', [])])

    def pads(self):
        """(east, north, radius of its concrete circle or None) of every launch pad."""
        out = []
        for p in self.config.get('pads', [self.config['marker']]):
            at = p['eastNorth'] if 'eastNorth' in p else map(float, self.en(p['lat'], p['lon']))
            out.append((*at, p.get('circleM')))
        return out

    def roads(self, surfaces=False):
        """The settings' own roads, where the map has none yet: (line, width), with round bends. Also their surface if asked for."""
        out = []
        for r in self.config.get('roads', []):
            points = np.array(r['line'], float)
            for _ in range(3):
                a, b = points[:-1], points[1:]
                points = np.vstack((points[:1], np.stack((.75*a+.25*b, .25*a+.75*b), 1).reshape(-1, 2), points[-1:]))
            out.append((LineString(points), r['widthM'], r.get('surface', 'asphalt')) if surfaces else (LineString(points), r['widthM']))
        return out

    def mask(self, shape, pitch=1.0):
        n = round(self.size/pitch)
        if shape is None or shape.is_empty:
            return np.zeros((n, n), bool)
        return rasterize([shape], out_shape=(n, n), transform=from_bounds(*self.bounds, n, n), dtype='uint8').astype(bool)

    # ---- photos ----
    def photo(self, spec, lat, lon, bounds, size, file):
        """A public aerial on the grid round a point. The service's crop is kept beside the results."""
        path = self.folder/file
        if not path.exists():
            frame = Site.__new__(Site)
            frame.lat, frame.lon = lat, lon
            (s, n), (w, e) = frame.latlon([bounds[0]-8, bounds[2]+8], [bounds[1]-8, bounds[3]+8])
            url = (f'{SERVICE}{w:.5f},{s:.5f},{e:.5f},{n:.5f}/2048x2048.tif?collection=naip&item={spec["item"]}'
                   '&assets=image&bidx=1&bidx=2&bidx=3')
            with urlopen(url, timeout=120) as response:
                path.write_bytes(response.read())
        rgb = np.zeros((3, size, size), np.uint8)
        with rasterio.open(path) as ds:
            reproject(rasterio.band(ds, [1, 2, 3]), rgb, dst_crs=self.crs(lat, lon),
                      dst_transform=from_bounds(*bounds, size, size), resampling=Resampling.bilinear)
        return rgb.transpose(1, 2, 0)

    def aerial(self):
        spec = self.config['photo']
        return self.photo(spec, self.lat, self.lon, self.bounds, self.size, spec['file'])

    def reference(self):
        spec = self.config['reference']
        half = spec['sizeM']/2
        return self.photo(spec, spec['lat'], spec['lon'], (-half, -half, half, half), int(spec['sizeM']), 'reference.tif')


def save(path, pixels):
    Image.fromarray(pixels).save(path)

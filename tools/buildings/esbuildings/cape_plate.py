"""LC-39A's mound, ramps and flame trench as one modelled solid that follows the survey, in the game's tangent metres.

The mound is what OpenStreetMap outlines as the hardstand (sitegen/sites/lc39a.json, "mound"). Physics keeps the survey as it is.
The terrain that is drawn goes a little lower under the model (`drawn`), so that the two never show through each other.
"""
import gzip
import json
from functools import lru_cache
from pathlib import Path

import numpy as np
import shapely
from scipy import ndimage as ndi
from scipy.ndimage import gaussian_filter, map_coordinates
from shapely.geometry import Polygon, box

from . import atlas as A, trims
from .geo import TangentFrame
from .glb import write_glb_meshes
from .meshbuilder import MeshBuilder, to_ksa
from .materials import uv_region_problems
from .shapes import _earcut

ID = "site/lc39a-deck"
LAT, LON = 28.60829876577433, -80.60412690984597
WEST, EAST, SOUTH, NORTH = -171, 77, -390, 170
SLOT = (2240, 992)                      # a quarter of a metre a texel, north to the right
TOP = 14.1
HALF = 8                                # of the trench's width
BRIDGE = (-16, 30)                      # the span under the launch point and the solid ground north of it
FLOOR = [(-78, 14.0), (-64, 7.9), (-52, 3.2), (-44, 1.65), (58, 1.5), (66, 1.45)]
GRID_HALF, GRID_NORTH = 511, 447        # the survey's marker column and row

# The mound's flat faces, height = a east + b north + c, each fitted to the lidar on its own part. Where they meet are its edges.
FACES = {
    "cap": (0.0000, 0.0000, 14.14),
    "deck west": (0.0111, 0.0000, 14.32),
    "deck east": (-0.0104, 0.0006, 14.33),
    "upper ramp": (-0.0021, 0.0123, 15.13),
    "middle ramp": (-0.0120, 0.0306, 17.79),
    "ramp": (-0.0046, 0.0483, 20.82),
    "foot of the ramp": (-0.0036, 0.0259, 12.68),
    "east bank": (-0.3278, 0.0027, 26.60),
    "east bank south": (-0.3258, 0.0038, 26.62),
    "east bank north": (-0.3316, 0.0025, 26.71),
    "ramp east bank": (-0.3171, 0.0469, 30.64),
    "west bank": (0.3263, -0.0005, 32.98),
    "west bank south": (0.3143, 0.0345, 29.50),
    "ramp west bank": (0.3423, 0.0437, 27.27),
    "west corner": (0.1914, 0.2641, 40.92),
    "west corner south": (0.1914, 0.2641, 52.11),
    "north bank east": (0.0197, -0.3349, 32.26),
    "north bank west": (0.0211, -0.3370, 33.69),
    "north-east corner": (-0.2221, -0.2421, 36.26),
    "side ramp": (0.0542, -0.0525, 20.51),
    "side ramp north bank": (-0.1735, -0.2765, 21.72),
    "side ramp north corner": (-0.2507, -0.2730, 16.42),
    "side ramp south bank": (0.2826, 0.1729, 22.87),
    "side ramp south corner": (0.2668, 0.1907, 20.20),
    "west shoulder": (0.1688, -0.0396, 19.57),
    "ground": (0.0000, 0.0000, 1.75),
}
# The mound is the highest of these solids, and a solid is the lowest of its faces, within west, south, east, north. Off the retaining
# walls it lies 1 cm (median) and for 94 of 100 square metres less than 30 cm from the survey.
_TOP = ["cap", "deck west", "deck east", "upper ramp"]
_EAST = ["east bank", "east bank south", "east bank north"]
_RAMP = ["middle ramp", "ramp", "ramp east bank"]
SOLIDS = [
    (_TOP+_EAST+["north bank east", "north-east corner"], (0, -95, 200, 200)),
    (_TOP+["west bank", "west corner", "north bank west"], (-200, -95, 0, 200)),
    (_TOP+_EAST+_RAMP+["west bank south", "west corner south"], (-200, -160, 200, -62)),
    (_TOP+_EAST+_RAMP+["ramp west bank"], (-200, -400, 200, -62)),
    (_TOP+["side ramp", "side ramp north bank", "side ramp north corner", "side ramp south bank", "side ramp south corner"], (-200, 0, 0, 200)),
    (["foot of the ramp", "ramp east bank", "ramp west bank"], (-200, -400, 200, -340)),
    (["cap", "west shoulder"], (-111.5, -34, -60, 9.5)),
    (["ground"], (-200, -400, 200, 200)),
]
HERE = Path(__file__).resolve()
SURVEY = HERE.parents[3] / "src/EarthStream.Core/Heights/CapeNavd88.bin.gz"


PLATE_WEST, PLATE_NORTH, PLATE_M = -512, 448, 1024
GROUND_SHADE = (.42, .445, .505)        # measured on flat concrete side by side, in the game at nine in the morning


def texture(img, slot, ground=None):
    """The deck's paint: the ground plate's own colours (`ground`, its albedo), so that deck and terrain are one surface, with
    expansion joints, wear and markings. Without a plate, plain concrete."""
    rng = np.random.default_rng(39)
    y, x = np.mgrid[0:slot.h, 0:slot.w].astype('f')
    x, y = WEST + (y+.5)*(EAST-WEST)/slot.h, SOUTH + (x+.5)*(NORTH-SOUTH)/slot.w
    ax = np.abs(x)
    dx = np.abs((x+3) % 6 - 3)
    dy = np.abs((y+3) % 6 - 3)
    noise = rng.normal(size=x.shape).astype('f')
    panel = rng.uniform(-.035, .035, (100, 100)).astype('f')[(y//6).astype(int) % 100, (x//6).astype(int) % 100]
    luma = .66 + panel + .036*noise + .35*gaussian_filter(noise, 3) + 1.8*gaussian_filter(noise, 24)
    luma -= .19*np.exp(-(np.minimum(dx, dy)/.09)**2)
    luma -= .17*np.exp(-((ax-2.6)/.48)**2)*(y < -3)
    luma -= .18*np.exp(-((ax/11)**2+(y/15)**2))
    luma -= .15*np.exp(-((ax-9)/.9)**2)*(np.abs(y) > 16)
    rgb = luma[..., None]*np.array([1.03, 1, .94], 'f')
    if ground is not None:
        pitch = PLATE_M/len(ground)
        at = [(PLATE_NORTH-y)/pitch-.5, (x-PLATE_WEST)/pitch-.5]
        below = np.stack([map_coordinates(ground[..., c], at, order=1) for c in range(3)], axis=-1).astype('f')
        # The mound is concrete to its very edge: no grass from the plate's coarser border, no dark specks of the generated photo.
        grass = ndi.binary_dilation((below[..., 1] > below[..., 0]+2) | (below.max(axis=-1) < 130), iterations=4)
        rows, cols = ndi.distance_transform_edt(grass, return_distances=False, return_indices=True)
        below = below[rows, cols]
        below = np.stack([gaussian_filter(ndi.grey_closing(below[..., c], 13), 3) for c in range(3)], axis=-1)/255
        below += .02*gaussian_filter(noise, 1.2)[..., None]
        rgb = below+(.45*(luma-gaussian_filter(luma, 40)))[..., None]
    # Parallel apron limits, a dashed lane and the safety perimeter around the launch point.
    deck = (y < -17) & (y > -78)
    lane = (np.abs(ax-13) < .16) & deck
    stripe = (np.abs(ax-15) < .21) & deck & (y % 5 < 2.7)
    ring = np.abs(np.hypot(x, y)-11) < .18
    rgb[lane | ring] = (.82, .67, .3)
    rgb[stripe] = (.89, .88, .85)
    # The game lights building materials brighter than terrain of the same colour.
    linear = np.where(rgb <= .04045, rgb/12.92, ((rgb.clip(0)+.055)/1.055)**2.4)*GROUND_SHADE
    rgb = np.where(linear <= .0031308, linear*12.92, 1.055*linear.clip(1e-6)**(1/2.4)-.055)
    A.place_crop(img, slot, rgb.clip(0, 1), np.ones(x.shape, bool), (.63, .62, .6), .85, 0)


@lru_cache
def outline():
    config = json.loads((HERE.parents[1] / "sitegen/sites/lc39a.json").read_text(encoding="utf-8"))
    return Polygon(config["mound"]["outlineEN"])


def survey():
    return np.frombuffer(gzip.decompress(SURVEY.read_bytes()), "<i2").reshape(1023, 1023).astype(float)/100


def sample(grid, points):
    p = np.asarray(points, float)
    return map_coordinates(grid, (GRID_NORTH-p[..., 1], GRID_HALF+p[..., 0]), order=1)


def floor(y):
    return np.interp(y, *np.array(FLOOR).T)


def height(points):
    p = np.asarray(points, float)
    e, n = p[..., 0], p[..., 1]
    best = np.full(e.shape, -np.inf)
    for faces, (west, south, east, north) in SOLIDS:
        z = np.min([a*e+b*n+c for a, b, c in (FACES[f] for f in faces)], axis=0)
        best = np.where((e >= west) & (n >= south) & (e <= east) & (n <= north), np.maximum(best, z), best)
    return best


def half(a, b, c):
    """The part of the plan where a east + b north + c is above 0."""
    length = np.hypot(a, b)
    if length < 1e-9:
        return box(-999, -999, 999, 999) if c > 0 else Polygon()
    u, v = np.array([a, b])/length, np.array([-b, a])/length
    at = -c/length*u
    return Polygon([at+2000*v, at-2000*v, at-2000*v+4000*u, at+2000*v+4000*u])


def cells():
    """(plan, face) of every visible flat of the mound, cut against each other exactly, without the trench."""
    def cut(a, b, how=shapely.intersection):
        """Only what has an area, on a grid of a tenth of a millimetre."""
        parts = [p for p in shapely.get_parts(how(a, b, grid_size=1e-4)) if p.geom_type == "Polygon" and p.area > 1e-4]
        return shapely.union_all(parts, grid_size=1e-4) if parts else Polygon()

    area = outline().difference(shapely.union_all([box(-HALF, -78, HALF, BRIDGE[0]), box(-HALF, BRIDGE[1], HALF, 60)]))
    top = []
    for faces, bounds in SOLIDS:
        own = []
        for f in faces:
            part = cut(area, box(*bounds))
            for other in faces:
                if other != f:
                    part = cut(part, half(*np.subtract(FACES[other], FACES[f])))
            if part.area > .01:
                own.append((part, f))
        mine = shapely.union_all([p for p, _ in own], grid_size=1e-4)
        merged = [(cut(p, mine, shapely.difference), f) for p, f in top]
        for p, f in own:
            free = p
            for q, g in top:
                both = cut(p, q)
                free = cut(free, q, shapely.difference)
                if both.area > .001:
                    above = half(*np.subtract(FACES[f], FACES[g]))
                    merged += [(cut(both, above), f), (cut(both, above, shapely.difference), g)]
            merged.append((free, f))
        top = [(p, f) for p, f in merged if p.area > .001]
    return [(shapely.union_all([p for p, g in top if g == f], grid_size=1e-4), f) for f in FACES if any(g == f for _, g in top)]


def edge_crossings(a, b):
    """Where along a line the mound's height changes its slope, 0 to 1."""
    t = np.linspace(0, 1, max(3, int(np.linalg.norm(b-a)*20)))
    z = height(a+(b-a)*t[:, None])
    bend = np.abs(np.diff(z, 2)) > 1e-5
    found = t[1:-1][bend]
    return found[np.concatenate([[True], np.diff(found) > 2.5/len(t)])] if len(found) else found


def drawn(survey):
    """The survey as the terrain mesh shows it: lower under the model, down to the trench's floor where that is open, and level at
    the foot of the walls, where lidar has it heaped up."""
    e, n = np.meshgrid(np.arange(1023)-GRID_HALF, GRID_NORTH-np.arange(1023))
    inside = shapely.contains_xy(outline(), e, n)
    within, beyond = ndi.distance_transform_edt(inside), ndi.distance_transform_edt(~inside)
    walls = ndi.binary_dilation(np.hypot(*np.gradient(ndi.median_filter(survey, 3))) > .8, iterations=4)
    # On both sides of a wall: inside, the model hides the step up.
    foot = (~inside & (beyond <= 9) & (walls | ((np.abs(e) < 14) & (n > 55) & (n < 72)))) | (inside & (within <= 5) & walls)
    level = gaussian_filter(np.minimum(ndi.minimum_filter(survey, 15), 1.7), 2)
    h = np.where(foot, np.minimum(survey, level), survey)
    model = ndi.minimum_filter(np.where(inside, height(np.stack([e, n], -1)), 99), 5)
    share = np.clip((within-1)/2, 0, 1)
    low = np.where(inside, h*(1-share)+(np.minimum(ndi.minimum_filter(h, 5), model)-.8)*share, h)
    trench = (np.abs(e) <= HALF+4) & (n >= -80) & inside
    return np.minimum(survey, np.where(trench, np.minimum(low, floor(n)-1), low))


def model(slot, far=False):
    mesh = MeshBuilder()

    def paint(p):
        return np.column_stack(((slot.x + slot.w*(p[:, 1]-SOUTH)/(NORTH-SOUTH))/A.WIDTH,
                                (slot.y + slot.h*(p[:, 0]-WEST)/(EAST-WEST))/A.HEIGHT))

    def quad(points, facing, trim):
        p = np.array(points, float)
        w = np.linalg.norm(p[1]-p[0])/A.WALL_METRES_PER_U
        uv = np.array([[0, 1], [w, 1], [w, 0], [0, 0]], float)
        uv[:, 1] = A.trim_v(trims.TRIM_INDEX[trim], uv[:, 1])
        for ids in ([0, 1, 2], [0, 2, 3]):
            a, b, c = p[ids]
            normal = np.cross(b-a, c-a)
            if np.linalg.norm(normal) < 1e-6:
                continue
            if np.dot(normal, facing) < 0:
                normal *= -1
            mesh.add(p[ids], [normal]*3, uv[ids], [(0, 1, 2)])

    def slab(x0, x1, y0, y1, z0, z1, trim):
        for y, sign in ((y0, -1), (y1, 1)):
            quad([(x0,y,z0),(x1,y,z0),(x1,y,z1),(x0,y,z1)], (0,sign,0), trim)
        for x, sign in ((x0, -1), (x1, 1)):
            quad([(x,y0,z0),(x,y1,z0),(x,y1,z1),(x,y0,z1)], (sign,0,0), trim)
        for z, sign in ((z0, -1), (z1, 1)):
            quad([(x0,y0,z),(x1,y0,z),(x1,y1,z),(x0,y1,z)], (0,0,sign), trim)

    for plan, name in cells():
        a, b, c = FACES[name]
        for part in shapely.get_parts(plan):
            v, ids = _earcut(part)
            v = np.column_stack([v, v @ [a, b]+c])
            mesh.add(v, [(-a, -b, 1)]*len(v), paint(v), np.asarray(ids).reshape(-1, 3), (0, 0, 1))

    # The retaining walls and the rim, down into the ground.
    ring = np.array(outline().exterior.coords)
    sign = 1 if outline().exterior.is_ccw else -1
    for a, b in zip(ring, ring[1:]):
        # A wall bends where the faces above it meet.
        t = np.unique(np.concatenate([[0, 1], *[edge_crossings(a, b)]]))
        for u, v in zip(t, t[1:]):
            p, q = a+(b-a)*u, a+(b-a)*v
            m = (p+q)/2
            if abs(m[0]) < HALF and m[1] > 50:
                continue                                    # the trench's north mouth
            (x, y), (r, s) = p, q
            g, h = height([p+(m-p)*1e-6, q+(m-q)*1e-6])
            quad([(x,y,g),(r,s,h),(r,s,0),(x,y,0)], ((s-y)*sign,(x-r)*sign,0), "concrete")

    # The trench: straight walls, one floor from the south slope to the open north mouth.
    up = (0, 0, 1)
    stations = [y for y, _ in FLOOR]
    for y, v in zip(stations, stations[1:]):
        quad([(-HALF,y,floor(y)),(HALF,y,floor(y)),(HALF,v,floor(v)),(-HALF,v,floor(v))], up, "concrete")
    mouth = 58.8
    steps = np.unique(np.concatenate([np.arange(-78, mouth, 10 if far else 2), [*BRIDGE, *stations[1:-1], mouth]]))
    for sign in (-1, 1):
        x = sign*HALF
        for y, v in zip(steps, steps[1:]):
            a, b = height([(x, y), (x, v)])
            quad([(x,y,floor(y)),(x,v,floor(v)),(x,v,b),(x,y,a)], (-sign,0,0), "concrete")
    south, north = BRIDGE
    quad([(-HALF,south,12.8),(HALF,south,12.8),(HALF,north,12.8),(-HALF,north,12.8)], (0,0,-1), "concrete")
    for y, sign in ((south, -1), (north, 1)):
        a, b = height([(-HALF, y), (HALF, y)])
        quad([(-HALF,y,12.8),(HALF,y,12.8),(HALF,y,b),(-HALF,y,a)], (0,sign,0), "concrete")
    if not far:
        for y in range(south+3, north, 6):
            slab(-HALF, HALF, y-.3, y+.3, 11.9, 12.8, "corr_dark")
        for sign in (-1, 1):
            for lo, hi in ((-74, south), (north, 52)):
                for y in np.arange(lo, hi, 8.):
                    v = min(y+8, hi)
                    x0, x1 = sorted((sign*HALF, sign*(HALF+.5)))
                    z = float(height([(sign*HALF, (y+v)/2)])[0])
                    slab(x0, x1, y, v, z-.3, z+.25, "concrete")
                    m = (x0+x1)/2
                    for j in np.arange(y+1, v, 2.7):
                        slab(m-.05, m+.05, j-.05, j+.05, z+.25, z+1.15, "tank_steel")
                    for dz in (.7, 1.12):
                        slab(m-.05, m+.05, y, v, z+dz, z+dz+.07, "tank_steel")

    p, n, uv, tris = mesh.arrays()
    pos, normals = to_ksa(p, n, -TOP+.03)
    problems = uv_region_problems(uv, tris, [slot])
    if problems:
        raise ValueError(problems)
    return pos, normals, uv, tris


def add_plate(folder, manifest, slot, img, ground=None):
    texture(img, slot, ground)
    entries, meshes = [], []
    tile = "lc39a_plate"
    anchor = dict(lat=LAT, lon=LON)
    for lod in (0, 1):
        name = f"EarthStream_LC39A_Plate_L{lod}"
        data = model(slot, lod == 1)
        meshes.append((name, *data))
        entries.append(dict(mesh=name, key=name, lod=lod, vertices=len(data[0]), triangles=len(data[3]), shadow=True))
    path = "tiles/lc39a_plate.glb"
    size = write_glb_meshes(folder / path, meshes, manifest["material"])
    manifest["tiles"].append(dict(id=tile, anchor=anchor, radiusM=430, file=path, bytes=size, buildings=[ID]))
    origin = manifest["site"]["origin"]
    en = TangentFrame(origin["lat"], origin["lon"]).project_en(LAT, LON)
    manifest["buildings"].append(dict(osm=ID, tile=tile, source="3dep", kind="custom/plate/flat",
        name="LC-39A mound, ramps and flame trench", supplement=True, anchor=anchor, siteEN=list(map(float, en)),
        heightM=1.4, radiusM=430, horizontalRadiusM=430, areaM2=round(outline().area), meshes=entries,
        footprint=[list(q) for q in outline().exterior.coords[:-1]], terrainSamples=[[LAT,LON]]))

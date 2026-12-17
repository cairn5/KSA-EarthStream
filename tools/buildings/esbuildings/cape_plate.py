"""LC-39A visual plate in the game's tangent metres. See CapeRelief for collision."""
import gzip
from pathlib import Path

import numpy as np
from scipy.ndimage import gaussian_filter, map_coordinates

from . import atlas as A, trims
from .geo import TangentFrame
from .glb import write_glb_meshes
from .meshbuilder import MeshBuilder, to_ksa
from .materials import uv_region_problems

ID = "site/lc39a-deck"
LAT, LON = 28.60829876577433, -80.60412690984597
WEST, EAST, SOUTH, NORTH = -78, 65, -88, 88
TOP = 14.1


PLATE_WEST, PLATE_NORTH, PLATE_PITCH = -512, 448, .25


def texture(img, slot, ground=None):
    """The deck's paint: the ground plate's own colours (`ground`, its albedo), so that deck and terrain are one surface, with
    expansion joints, wear and markings. Without a plate, plain concrete."""
    rng = np.random.default_rng(39)
    y, x = np.mgrid[0:slot.h, 0:slot.w].astype('f')
    x = WEST + (x+.5)*(EAST-WEST)/slot.w
    y = NORTH - (y+.5)*(NORTH-SOUTH)/slot.h
    ax = np.abs(x)
    dx = np.abs((x+3) % 6 - 3)
    dy = np.abs((y+3) % 6 - 3)
    noise = rng.normal(size=x.shape).astype('f')
    panel = rng.uniform(-.035, .035, (40, 40)).astype('f')[(y//6).astype(int), (x//6).astype(int)]
    luma = .66 + panel + .036*noise + .35*gaussian_filter(noise, 3) + 1.8*gaussian_filter(noise, 24)
    luma -= .19*np.exp(-(np.minimum(dx, dy)/.09)**2)
    luma -= .17*np.exp(-((ax-2.6)/.48)**2)*(y < -3)
    luma -= .18*np.exp(-((ax/11)**2+(y/15)**2))
    luma -= .15*np.exp(-((ax-9)/.9)**2)*(np.abs(y) > 16)
    rgb = luma[..., None]*np.array([1.03, 1, .94], 'f')
    if ground is not None:
        at = [(PLATE_NORTH-y)/PLATE_PITCH-.5, (x-PLATE_WEST)/PLATE_PITCH-.5]
        below = np.stack([map_coordinates(ground[..., c], at, order=1) for c in range(3)], axis=-1).astype('f')/255
        rgb = below+.35*(luma-gaussian_filter(luma, 40))[..., None]
    # Parallel apron limits, a dashed lane and the safety perimeter around the launch point.
    lane = (np.abs(ax-13) < .16) & (y < -17)
    stripe = (np.abs(ax-15) < .21) & (y < -17) & (y % 5 < 2.7)
    ring = np.abs(np.hypot(x, y)-11) < .18
    rgb[lane | ring] = (.82, .67, .3)
    rgb[stripe] = (.89, .88, .85)
    A.place_crop(img, slot, rgb.clip(0, 1), np.ones(x.shape, bool), (.63, .62, .6), .85, 0)


def model(slot, far=False):
    grid = Path(__file__).resolve().parents[3] / "src/EarthStream.Core/Heights/CapeNavd88.bin.gz"
    dem = np.frombuffer(gzip.decompress(grid.read_bytes()), '<i2').reshape(1023, 1023)[207:688, 271:752].astype(float)/100
    mesh = MeshBuilder()

    def quad(points, facing, trim=None):
        p = np.array(points, float)
        if trim:
            w = np.linalg.norm(p[1]-p[0])/A.WALL_METRES_PER_U
            uv = np.array([[0, 1], [w, 1], [w, 0], [0, 0]], float)
            uv[:, 1] = A.trim_v(trims.TRIM_INDEX[trim], uv[:, 1])
        else:
            uv = np.column_stack(((slot.x + slot.w*(p[:, 0]-WEST)/(EAST-WEST))/A.WIDTH,
                                  (slot.y + slot.h*(NORTH-p[:, 1])/(NORTH-SOUTH))/A.HEIGHT))
        for ids in ([0, 1, 2], [0, 2, 3]):
            a, b, c = p[ids]
            normal = np.cross(b-a, c-a)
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

    up = (0, 0, 1)
    # The 13.5 m contour on the survey defines the level apron. Keep the two
    # trench sides separate to leave an open passage under the centre span.
    for sign, outer in ((-1, -54), (1, 40)):
        a = sign*8
        quad([(a,-69,TOP),(outer,-69,TOP),(outer,52,TOP),(a,52,TOP)], up)
    quad([(-8,-16,TOP),(8,-16,TOP),(8,16,TOP),(-8,16,TOP)], up)
    quad([(-8,-16,12.8),(8,-16,12.8),(8,16,12.8),(-8,16,12.8)], (0,0,-1), "corr_black")
    for sign in (-1, 1):
        y = sign*16
        quad([(-8,y,12.8),(8,y,12.8),(8,y,TOP),(-8,y,TOP)], (0,sign,0), "concrete")
    if not far:
        for y in range(-15, 16, 5):
            slab(-8, 8, y-.26, y+.26, 11.9, 12.8, "corr_dark")
            slab(-8, 8, y-.42, y+.42, 11.8, 11.9, "corr_black")

    # North outlet widens to meet the flare. The south floor climbs to the approach road.
    stations = [(-69,8,TOP,TOP), (-44,8,1.6,TOP), (52,8,1.5,TOP),
                (66,15,1.5,10.8), (80,18,1.5,5.7), (88,18,1.5,1.5)]
    for (y,w,z,h), (v,r,b,t) in zip(stations, stations[1:]):
        quad([(-w,y,z),(w,y,z),(r,v,b),(-r,v,b)], up, "corr_dark")
        for sign in (-1, 1):
            x, u = sign*w, sign*r
            quad([(x,y,z),(u,v,b),(u,v,t),(x,y,h)], (-sign,0,0), "concrete")
            if not far and y == -44:
                for j in range(-42, 52, 6):
                    slab(min(x,x-sign*.13), max(x,x-sign*.13), j-.09, j+.09, 1.6, TOP-.15, "corr_dark")
                for lo, hi in [(-44,-16.1),(16.1,52)]:
                    slab(min(x,x+sign*.58), max(x,x+sign*.58), lo, hi, TOP, TOP+.28, "panel_grey")
                    for j in np.arange(lo+.5, hi-.5, 2.8):
                        slab(x+sign*.28-.06,x+sign*.28+.06,j-.06,j+.06,TOP+.28,TOP+1.18,"corr_dark")
                    for dz in (.75,1.18):
                        slab(x+sign*.28-.065,x+sign*.28+.065,lo,hi,TOP+dz,TOP+dz+.09,"tank_steel")

    # Ruled slopes from the clipped crest to the surveyed boundary. Extend skirts below grade.
    def bank(a, b, c, d):
        count = int(np.ceil(np.linalg.norm(np.subtract(c,d))/(6 if far else 2)))
        inner = np.linspace(a, b, count+1)
        edge = np.linspace(c, d, count+1)
        heights = map_coordinates(dem, (240-edge[:,1], 240+edge[:,0]), order=1)
        rim = np.column_stack((edge, heights+.05))
        for i in range(count):
            l, r = rim[i:i+2]
            quad([inner[i],inner[i+1],r,l], up)
            quad([l,r,(*r[:2],-1),(*l[:2],-1)], (*((l+r)[:2]),0), "concrete")

    for sign, x, rim in [(-1,-54,WEST),(1,40,EAST)]:
        bank((x,-69,TOP),(x,52,TOP),(rim,SOUTH),(rim,52))
        for (y,w,_,h), (v,r,_,t) in zip(stations[2:], stations[3:]):
            # Keep the break of slope continuous along each return wall.
            edge0, edge1 = (rim,y), (rim,v)
            mid0 = (x,y,h if y < 88 else dem[240-y,240-x]+.05)
            mid1 = (x,v,t if v < 88 else dem[240-v,240-x]+.05)
            quad([(sign*w,y,h),mid0,mid1,(sign*r,v,t)], up)
            bank(mid0,mid1,edge0,edge1)
            if v == NORTH:
                quad([(sign*r,v,t),mid1,(x,v,-1),(sign*r,v,-1)], (0,1,0), "concrete")
    quad([(-18,NORTH,1.5),(18,NORTH,1.5),(18,NORTH,-1),(-18,NORTH,-1)], (0,1,0), "concrete")
    bank((-54,-69,TOP),(40,-69,TOP),(WEST,SOUTH),(EAST,SOUTH))

    p, n, uv, tris = mesh.arrays()
    pos, normals = to_ksa(p, n, -TOP)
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
    manifest["tiles"].append(dict(id=tile, anchor=anchor, radiusM=124, file=path, bytes=size, buildings=[ID]))
    origin = manifest["site"]["origin"]
    en = TangentFrame(origin["lat"], origin["lon"]).project_en(LAT, LON)
    manifest["buildings"].append(dict(osm=ID, tile=tile, source="3dep", kind="custom/plate/flat",
        name="LC-39A apron and flame trench", supplement=True, anchor=anchor, siteEN=list(map(float, en)),
        heightM=1.4, radiusM=124, horizontalRadiusM=124, areaM2=25168, meshes=entries,
        footprint=[[WEST,SOUTH],[EAST,SOUTH],[EAST,NORTH],[WEST,NORTH]], terrainSamples=[[LAT,LON]]))

"""Low-poly production halls. Local axes and dimensions come from the mapped footprints."""
import numpy as np
from shapely.geometry import Polygon
from shapely.geometry.polygon import orient

from . import uvlayout as uv
from .industrial import beam
from .shapes import Plane, add_planar_surface, add_wall_ring, principal_frame, ring_array

FACTORY = "relation/20322867"
GIGA = "way/1413320503"
HALLS = {FACTORY, GIGA, "way/984432804", "way/1174313744"}


def production_hall(mesh, key, geom, foundation, height, far):
    f = principal_frame(geom)
    length, width = f.length, f.width
    # Fix the frame independently of which corner GEOS returns first.
    centre = f.origin + (f.s_axis*length + f.t_axis*width)/2
    sign = 1 if f.s_axis[1] < 0 else -1
    along, across = sign*f.s_axis, sign*f.t_axis

    if key == "way/1174313744":
        # The second hall runs NE-SW with the working apron to the southwest.
        along, across = -along, -across

    def at(s, t):
        return centre + (s-length/2)*along + (t-width/2)*across

    def block(x, y, dx, dy, bottom, top, band=uv.INDUSTRIAL):
        z = (bottom+top)/2
        beam(mesh, [*at(x, y+dy/2), z], [*at(x+dx, y+dy/2), z], dy, top-bottom, band)

    def shell(poly, low, high):
        ring = ring_array(orient(poly).exterior)
        add_wall_ring(mesh, ring, low, np.full(len(ring), high), uv.INDUSTRIAL,
                      z_foundation=foundation if low == 0 else None, storeys=False)
        add_planar_surface(mesh, poly, Plane(high), f, False)

    dark = uv.TANK  # mapped to charcoal cladding in the prepared atlas
    if key == FACTORY:
        shell(geom, 0, 16)
        # Survey plateaus in the local frame. Discard the holes between older halls.
        for x, y, dx, dy, top in [(159, 123, 122, 27, 22), (153, 205, 122, 18, 19),
                                  (153, 252, 122, 18, 19), (302, 245, 38, 31, height)]:
            roof = Polygon([at(x, y), at(x+dx, y), at(x+dx, y+dy), at(x, y+dy)])
            shell(roof, 15.95, top)
            if not far:
                block(x-.1, y-.1, dx+.2, dy+.2, top-1.6, top-.35, dark)
        if far:
            return
        for x in range(36, 287, 32):
            for y in (55, 98, 177):
                block(x, y, 9, 4, 16, 17.3, uv.CONCRETE)
                block(x+.4, y+.4, 8.2, 3.2, 17.3, 17.55, dark)
        # Repeated loading docks and ribbon windows follow the actual perimeter.
        ring = ring_array(orient(geom).exterior)
        for a, b in zip(ring, np.roll(ring, -1, axis=0)):
            span = np.linalg.norm(b-a)
            if span < 65:
                continue
            axis = (b-a)/span
            outward = np.array([axis[1], -axis[0]])
            def strip(start, end, z, depth, h, band):
                p = a + outward*(depth*.45)
                beam(mesh, [*(p+start*axis), z], [*(p+end*axis), z], depth, h, band)
            strip(2, span-2, 12, .25, 1.9, dark)
            for x in np.arange(7, span-10, 23):
                strip(x, x+6, 3.7, .3, 7.4, dark)
                strip(x-.5, x+6.5, 7.8, 2, .45, uv.CONCRETE)
        return

    # Open the front wall back to a recessed shutter. Three lanes on the wider hall.
    lanes = 3 if key == GIGA else 1
    if lanes == 3:
        along, across = across, -along
        length, width = width, length
    pitch = width/lanes
    head = height*.81
    block(0, 0, length, width, foundation, 0, uv.CONCRETE)
    block(2, 0, length-2, width, 0, head)
    block(0, 0, 2, pitch*.16, 0, head)
    for i in range(lanes):
        start = (i+.16)*pitch
        end = (i+.84)*pitch
        block(1.4, start, .6, end-start, 0, head, dark)
        block(0, end, 2, pitch*(.16 if i == lanes-1 else .32), 0, head)
        if not far:
            for y in (start, end-.6):
                block(-.35, y, 1.75, .6, 0, head, uv.CONCRETE)
            for z in np.arange(6, head-1, 6):
                block(1.22, start, .18, end-start, z, z+.25, uv.CONCRETE)
            block(1.1, (start+end)/2, .3, .35, 0, head, uv.CONCRETE)
    block(0, 0, length, width, head, height-7)
    block(.45, .45, length-.9, width-.9, height-7, height-3, dark)
    shell(geom, height-3, height-1.15 if key == GIGA else height)
    if far:
        return
    if key == GIGA:
        # Three shallow roof monitors with raised caps break up the unphotographed roof.
        for i in range(lanes):
            y = (i+.5)*pitch
            block(6, y-3, length-12, 6, height-1.15, height-.35, dark)
            block(5.8, y-3.2, length-11.6, 6.4, height-.35, height)
    for y in np.linspace(.5, width-1.3, 13 if lanes == 3 else 6):
        block(length, y, .32, .8, 2, head, uv.CONCRETE)
    for y in (-.32, width-.32):
        block(0, y, length, .64, head-.8, head+.3, dark)
        block(0, y, length, .64, 0, 2, uv.CONCRETE)
        for x in np.linspace(.5, length-1.3, 15 if lanes == 3 else 9):
            block(x, y, .8, .64, 2, head-.8, uv.CONCRETE)
            block(x, y, .55, .64, height-7, height-3)
    for x in (-.25, length-.25):
        block(x, 0, .5, width, head, head+1.3, dark)
        for y in np.linspace(1, width-1.5, 19 if lanes == 3 else 7):
            block(x, y, .5, .5, height-7, height-3)

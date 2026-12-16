"""Industrial details in the site's tangent frame, using the existing trim bands."""
import math

import numpy as np
from shapely.geometry import LineString, Polygon

from . import uvlayout as uv
from .osm import Footprint
from .shapes import principal_frame


def beam(mesh, start, end, width, depth=None, band=uv.INDUSTRIAL):
    """A rectangular member between two 3D points, with flat normals per face."""
    a, b = np.asarray(start), np.asarray(end)
    delta = b - a
    length = np.linalg.norm(delta)
    if length < 0.01:
        return
    axis = delta / length
    side = np.cross(axis, [0, 0, 1]) if abs(axis[2]) < .999 else np.cross(axis, [1, 0, 0])
    side /= np.linalg.norm(side)
    up = np.cross(axis, side)
    centre = (a + b) / 2
    half = [delta / 2, side * (width / 2), up * ((depth or width) / 2)]
    for i in range(3):
        u, v = half[i-2], half[i-1]
        repeat = 2 * np.linalg.norm(u) / uv.WALL_U_M
        for sign in (-1, 1):
            offset = sign * half[i]
            c = centre + offset
            mesh.add([c-u-v, c+u-v, c+u+v, c-u+v], [offset] * 4,
                     [(0, band.v1), (repeat, band.v1), (repeat, band.v0), (0, band.v0)],
                     [(0, 1, 2), (0, 2, 3)])


def tower(mesh, geom, foundation, base, top, far):
    frame = principal_frame(geom)
    leg = min(frame.width / 5, 1.6 if far else 1.05)
    corners = [frame.origin + x * frame.s_axis + y * frame.t_axis
               for x, y in [(0, 0), (frame.length, 0), (frame.length, frame.width), (0, frame.width)]]
    centre = np.mean(corners, axis=0)
    corners = [p + (centre-p) * leg / frame.width for p in corners]
    bays = max(2, round((top-base) / (24 if far else 12)))
    levels = np.linspace(base + .6, top - .6, bays + 1)
    for i, p in enumerate(corners):
        q = corners[(i + 1) % 4]
        beam(mesh, [*p, foundation], [*p, top], leg)
        for z in levels:
            beam(mesh, [*p, z], [*q, z], leg * .8, 1.1)
        for j, (lo, hi) in enumerate(zip(levels, levels[1:])):
            a, b = (p, q) if j % 2 else (q, p)
            beam(mesh, [*a, lo], [*b, hi], .85 if far else .46, band=uv.TANK)
            if not far:
                beam(mesh, [*b, lo], [*a, hi], .46, band=uv.TANK)
    # Recessed lift shaft and the upper working deck.
    beam(mesh, [*centre, foundation], [*centre, top - 1], frame.width * .23, band=uv.CONCRETE)
    d = frame.s_axis * frame.length / 2
    beam(mesh, [*(centre-d), top-.55], [*(centre+d), top-.55], frame.width, 1.1, uv.TANK)


def pipe_footprints(osm, site):
    """Keep each span short so the runtime can place its supports on local terrain."""
    for key, way in osm.ways.items():
        tags = way.get("tags", {})
        if tags.get("man_made") != "pipeline" or tags.get("location") != "overground":
            continue
        if not all(n in osm.nodes for n in way["nodes"]):
            continue
        lon, lat = np.asarray([osm.nodes[n] for n in way["nodes"]]).T
        points = np.column_stack(site.project_en(lat, lon))
        index = 0
        for a, b in zip(points, points[1:]):
            distance = np.linalg.norm(b-a)
            if distance < 2:
                continue
            cuts = np.linspace(a, b, math.ceil(distance / 40) + 1)
            for start, end in zip(cuts, cuts[1:]):
                outline = LineString([start, end]).buffer(.8, cap_style="flat")
                lat, lon = site.unproject_en(*np.asarray(outline.exterior.coords).T)
                yield Footprint(f"pipe_{index}", key, dict(tags, height="2.5"), Polygon(zip(lon, lat)))
                index += 1


def pipe_rack(mesh, geom, foundation, top, far):
    f = principal_frame(geom)
    a = f.origin + f.t_axis * f.width / 2
    b = a + f.s_axis * f.length
    for offset in ([0] if far else [-.4, .4]):
        shift = f.t_axis * offset
        beam(mesh, [*(a+shift), top-.35], [*(b+shift), top-.35], 1.4 if far else .64, .7, uv.TANK)
    count = max(1, math.ceil(f.length / (20 if far else 10)))
    for k in range(count):
        p = a + (k+.5) * (b-a) / count
        beam(mesh, [*p, foundation], [*p, top-.6], .72, 1.55, uv.CONCRETE)


def hangar_door(mesh, geom, base, top):
    """Inset panels on the two short ends of a rectangular hangar."""
    f = principal_frame(geom)
    height = (top-base) * .74
    for x in (-.12, f.length+.12):
        mid = f.origin + x * f.s_axis + .5 * f.width * f.t_axis
        d = .35 * f.width * f.t_axis
        z = base + height / 2
        beam(mesh, [*(mid-d), z], [*(mid+d), z], .18, height, uv.CONCRETE)
        for k in np.linspace(-1, 1, 7):
            p = mid + k * d
            beam(mesh, [*p, base], [*p, base+height], .42, band=uv.TANK)
        beam(mesh, [*(mid-d), base+height], [*(mid+d), base+height], .8, .65, uv.TANK)


def sphere(mesh, geom, foundation, base, top, far):
    """Elevated round tank with a support ring. Keep the skin in the tank trim."""
    c = np.array(geom.centroid.coords[0])
    radius = min(math.sqrt(geom.area / math.pi), .46 * (top-base))
    centre = np.array([*c, top-radius])
    segments, rings = (12, 8) if far else (32, 20)
    phi, theta = np.meshgrid(np.linspace(-np.pi/2, np.pi/2, rings+1),
                             np.linspace(0, 2*np.pi, segments+1), indexing="ij")
    normals = np.stack([np.cos(phi)*np.cos(theta), np.cos(phi)*np.sin(theta), np.sin(phi)], axis=-1)
    for row in range(rings):
        n = normals[row:row+2].reshape(-1, 3)
        tex = [(j / segments * 4, v) for v in (uv.TANK.v1, uv.TANK.v0) for j in range(segments+1)]
        k = segments + 1
        faces = [tri for j in range(segments) for tri in ((j, j+1, k+j), (j+1, k+j+1, k+j))]
        mesh.add(centre + radius*n, n, tex, faces)
    for angle in np.arange(8) * np.pi/4:
        p = c + .75 * radius * np.array([np.cos(angle), np.sin(angle)])
        beam(mesh, [*p, foundation], [*p, top-radius], 1, band=uv.CONCRETE)

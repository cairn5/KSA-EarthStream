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


PIPE_STEP_M = 2.0
PIPE_PART_M = 500.0         # longer lines are cut, so that each part is placed and drawn near itself
PIPE_SMOOTH_M = 25.0
PIPE_HEIGHT_M, PIPE_CLEARANCE_M = 2.0, .9    # axis over the ground, usual and least
PIPE_ANCHOR_MIN_M = .6      # the part stands on the ground at one point, which must not be in the water


def overground_pipes(osm):
    for key, way in osm.ways.items():
        tags = way.get("tags", {})
        if (tags.get("man_made") == "pipeline" and tags.get("location") == "overground"
                and all(n in osm.nodes for n in way["nodes"])):
            yield key, tags, way["nodes"]


def pipe_parts(osm, site):
    """(footprint key, way id, tags, distance along the way and east, north every two metres and at each bend)."""
    for key, tags, nodes in overground_pipes(osm):
        lon, lat = np.asarray([osm.nodes[n] for n in nodes]).T
        points = np.column_stack(site.project_en(lat, lon))
        at = np.concatenate([[0], np.cumsum(np.linalg.norm(np.diff(points, axis=0), axis=1))])
        if at[-1] < 2:
            continue
        steps = np.unique(np.round(np.concatenate([at, np.linspace(0, at[-1], max(2, math.ceil(at[-1]/PIPE_STEP_M)+1))]), 3))
        steps = steps[np.concatenate([[True], np.diff(steps) > .05])]
        cuts = np.linspace(0, at[-1], math.ceil(at[-1]/PIPE_PART_M)+1)
        for index, (lo, hi) in enumerate(zip(cuts, cuts[1:])):
            s = np.unique(np.concatenate([[lo], steps[(steps > lo) & (steps < hi)], [hi]]))
            yield f"pipe_{index}", key, tags, s, np.column_stack([np.interp(s, at, points[:, k]) for k in (0, 1)])


def pipe_footprints(osm, site):
    """One footprint for each part of a line above ground."""
    for part, key, tags, _, points in pipe_parts(osm, site):
        outline = LineString(points).buffer(.8, cap_style="flat")
        outline = max(outline.geoms, key=lambda g: g.area) if outline.geom_type == "MultiPolygon" else outline
        lat, lon = site.unproject_en(*np.asarray(outline.exterior.coords).T)
        yield Footprint(part, key, dict(tags, height="2.5"), Polygon(zip(lon, lat)))


def smooth(values, at, sigma):
    """Gaussian mean by distance along a line. The ends keep their own height."""
    w = np.exp(-.5*((at[:, None]-at[None])/np.maximum(np.minimum(sigma, np.minimum(at-at[0], at[-1]-at)/2), .5)[:, None])**2)
    return w @ values / w.sum(axis=1)


def pipe_profile(ground, at):
    """Height of a pipe's axis: one even climb over the ground's bumps, never into them."""
    z = smooth(ground+PIPE_HEIGHT_M, at, PIPE_SMOOTH_M)
    for _ in range(4):
        z = smooth(np.maximum(z, ground+PIPE_CLEARANCE_M), at, 6)
    return np.maximum(z, ground+PIPE_CLEARANCE_M/2)


def pipe_paths(osm, site, ground_at):
    """{(way, part): (east north axis ground)} in site metres and the survey's heights. Lines that meet do so at one height.

    `ground_at(lat, lon)` gives the bare earth."""
    lines = {}
    for key, tags, nodes in overground_pipes(osm):
        parts = [p for p in pipe_parts(osm_one(osm, key), site)]
        if not parts:
            continue
        at = np.concatenate([p[3] if i == 0 else p[3][1:] for i, p in enumerate(parts)])
        en = np.concatenate([p[4] if i == 0 else p[4][1:] for i, p in enumerate(parts)])
        ground = np.asarray(ground_at(*site.unproject_en(en[:, 0], en[:, 1])), float)
        if not np.isfinite(ground).any():
            continue
        known = np.isfinite(ground)
        ground = np.interp(at, at[known], ground[known])
        lon, lat = np.asarray([osm.nodes[n] for n in nodes]).T
        points = np.column_stack(site.project_en(lat, lon))
        along = np.concatenate([[0], np.cumsum(np.linalg.norm(np.diff(points, axis=0), axis=1))])
        lines[key] = dict(at=at, en=en, ground=ground, axis=pipe_profile(ground, at), nodes=dict(zip(nodes, along)),
                          cuts=[(p[0], p[3][0], p[3][-1]) for p in parts])
    heights = {}
    for line in lines.values():
        for node, s in line["nodes"].items():
            heights.setdefault(node, []).append(np.interp(s, line["at"], line["axis"]))
    result = {}
    for key, line in lines.items():
        met = sorted((s, np.mean(heights[n])-np.interp(s, line["at"], line["axis"]))
                     for n, s in line["nodes"].items() if len(heights[n]) > 1)
        if met:
            line["axis"] = line["axis"]+np.interp(line["at"], *np.array(met).T)
        table = np.column_stack([line["en"], line["axis"], line["ground"]])
        for part, lo, hi in line["cuts"]:
            result[key, part] = table[(line["at"] >= lo-1e-6) & (line["at"] <= hi+1e-6)]
    return result


def osm_one(osm, key):
    from types import SimpleNamespace
    return SimpleNamespace(ways={key: osm.ways[key]}, nodes=osm.nodes)


def pipe_anchor(path):
    """The point of a part that stands on the game's terrain: its lowest dry one."""
    dry = path[:, 3] >= PIPE_ANCHOR_MIN_M
    return int(np.argmin(np.where(dry, path[:, 3], np.inf))) if dry.any() else int(np.argmax(path[:, 3]))


def tube(mesh, points, radius, sides, band=uv.TANK):
    """A round pipe along a line of 3D points, bent without gaps."""
    p = np.asarray(points, float)
    run = np.diff(p, axis=0)
    length = np.linalg.norm(run, axis=1)
    run /= length[:, None]
    tangent = np.vstack([run[:1], run[:-1]+run[1:], run[-1:]])
    tangent /= np.linalg.norm(tangent, axis=1)[:, None]
    side = np.cross(tangent, [0, 0, 1])
    side /= np.maximum(np.linalg.norm(side, axis=1), 1e-9)[:, None]
    up = np.cross(side, tangent)
    turn = np.arange(sides+1)*2*np.pi/sides
    ring = np.cos(turn)[None, :, None]*side[:, None]+np.sin(turn)[None, :, None]*up[:, None]
    u = np.concatenate([[0], np.cumsum(length)])/uv.WALL_U_M
    for i in range(len(p)-1):
        normals = np.concatenate([ring[i], ring[i+1]])
        corners = np.concatenate([p[i]+radius*ring[i], p[i+1]+radius*ring[i+1]])
        v = np.linspace(band.v1, band.v0, sides+1)
        k = sides+1
        mesh.add(corners, normals, np.concatenate([np.column_stack([np.full(k, u[i]), v]), np.column_stack([np.full(k, u[i+1]), v])]),
                 [t for j in range(sides) for t in ((j, j+1, k+j), (j+1, k+j+1, k+j))])


def thin(points, tolerance):
    """Keep the ends and whatever bends the line by more than the tolerance."""
    p = np.asarray(points, float)
    keep = {0, len(p)-1}
    stack = [(0, len(p)-1)]
    while stack:
        a, b = stack.pop()
        if b-a < 2:
            continue
        axis = p[b]-p[a]
        d = p[a+1:b]-p[a]
        off = np.linalg.norm(d-np.outer(np.clip(d @ axis/max(axis @ axis, 1e-9), 0, 1), axis), axis=1)
        k = int(np.argmax(off))
        if off[k] > tolerance:
            keep.add(a+1+k)
            stack += [(a, a+1+k), (a+1+k, b)]
    return p[sorted(keep)]


def pipe_run(mesh, path, far, water=False):
    """Two pipes side by side on posts. `path`: east, north, axis and ground, in the mesh's frame."""
    line = thin(path[:, :3], .25 if far else .04)
    heading = np.gradient(line[:, :2], axis=0)
    across = np.column_stack([heading[:, 1], -heading[:, 0], np.zeros(len(line))])
    across /= np.maximum(np.linalg.norm(across, axis=1), 1e-9)[:, None]
    radius = .42 if water else .28
    for offset in ([0] if far else [-1.3*radius, 1.3*radius]):
        tube(mesh, line+across*offset, radius*(1.7 if far else 1), 4 if far else 8)
    at = np.concatenate([[0], np.cumsum(np.linalg.norm(np.diff(path[:, :2], axis=0), axis=1))])
    count = max(1, round(at[-1]/(24 if far else 12)))
    for s in (np.arange(count)+.5)*at[-1]/count:
        e, n, z, g = (np.interp(s, at, path[:, k]) for k in range(4))
        beam(mesh, [e, n, min(g, z-radius)-1.5], [e, n, z-radius*.9], .3 if not far else .5, 2.6*radius, uv.CONCRETE)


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

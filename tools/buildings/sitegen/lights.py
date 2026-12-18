"""Floodlights round the pads of one site: the light masts the map has, and made-up ones where it leaves a side dark.

Writes sitegen/<site>/pads.json. The mod stands a mast at each and turns on a real, wide spotlight of the game after sunset,
aimed half way up a tall rocket. A pad with a circle has no pad of the game's own: craft stand on the ground.
"""
import argparse
import json
import math

import numpy as np
import shapely
from shapely.geometry import LineString, Point
from shapely.ops import unary_union

if __package__:
    from .launchsite import Site, arguments
    from .facility import ROADS, links_of
else:
    from launchsite import Site, arguments
    from facility import ROADS, links_of

NEAR_M, FAR_M = 25, 260       # a mapped mast this near the axis is in the vehicle's way; beyond the other it lights something else
MAST_M, MAPPED_M = 34, 24     # heights: made up, and mapped without one
AIM_M = 60
GAP = math.radians(80)        # no side of the pad stays darker than this
COUNT = 6                     # where the map has none
RINGS = range(50, 231, 5)
CLEAR_M = 6


def mapped(site):
    """Light masts of the map: (east, north, height)."""
    data = json.loads((site.folder/'map.json').read_bytes())
    out = []
    for n in data['elements']:
        tags = n.get('tags', {})
        if n['type'] == 'node' and tags.get('tower:type') == 'lighting':
            try:
                height = float(tags.get('height', '0').split()[0])
            except ValueError:
                height = 0
            # Heights of centimetres are in the map too.
            out.append((*map(float, site.en(n['lat'], n['lon'])), height if 8 <= height <= 80 else MAPPED_M))
    return out


def occupied(site):
    """Where no mast can stand: buildings, tanks, pipes, roads, water and the pads themselves."""
    shapes = []
    removed = set(site.config.get('removedWays', {}).get('ways', []))
    for way, (tags, points) in site.map.items():
        if way in removed or len(points) < 2:
            continue
        poly = site.polygon(way)
        if 'highway' in tags:
            shapes.append(site.line(way, ROADS.get(tags['highway'], 6)))
        elif 'building' in tags or tags.get('natural') == 'water' or tags.get('aeroway') in ('launchpad', 'flame_trench', 'helipad') \
                or tags.get('man_made') in ('storage_tank', 'tower', 'pipeline', 'water_tower', 'silo') or 'railway' in tags:
            shapes.append(poly or site.line(way, 4))
    return unary_union([s for s in shapes if s is not None and not s.is_empty]+links_of(site)+[line.buffer(w/2) for line, w in site.roads()]).buffer(CLEAR_M)


def gaps(angles):
    """(start, width) of every gap round the circle."""
    a = sorted(angles)
    return [(a[i], (a[(i+1) % len(a)]-a[i]) % (2*math.pi) or 2*math.pi) for i in range(len(a))]


def place(pad, angle, slack, taken, masts, inside):
    """The free spot nearest to one direction, out of every road and building."""
    best = None
    for r in RINGS:
        for turn in np.linspace(-slack, slack, 13):
            p = (pad[0]+r*math.cos(angle+turn), pad[1]+r*math.sin(angle+turn))
            if taken.contains(Point(p)) or not inside.contains(Point(p)) or any(math.dist(p, m[:2]) < 30 for m in masts):
                continue
            # Nothing tall between it and the pad matters less than an even ring at a like distance.
            cost = abs(turn)/slack+abs(r-120)/60
            if best is None or cost < best[0]:
                best = cost, p
    return best and best[1]


def ring(pad, found, taken, inside, others=()):
    """The lights of one pad: what was found round it, and more until no side is left dark."""
    lights = list(found)
    angles = [math.atan2(y-pad[1], x-pad[0]) for x, y, _ in lights]
    if not angles:
        wanted = [(math.radians(30)+i*2*math.pi/COUNT, math.pi/COUNT*.6) for i in range(COUNT)]
    else:
        wanted = []
        for start, width in gaps(angles):
            extra = math.ceil(width/GAP)-1
            wanted += [(start+width*(i+1)/(extra+1), width/(extra+1)*.3) for i in range(extra)]
    for angle, slack in wanted:
        p = place(pad, angle, slack, taken, [*lights, *others], inside)
        if p:
            lights.append((*p, MAST_M))
    return lights


def plan(site):
    at = [(x, y) for x, y, _ in site.pads()]
    pads = [tuple(map(float, site.latlon(*p))) for p in at]
    found = mapped(site)
    taken = occupied(site).union(unary_union([Point(x, y).buffer((r or 50)+8) for x, y, r in site.pads()]))
    lights, have = [], 0
    inside = site.compound().buffer(-4)
    for i, pad in enumerate(at):
        own = [m for m in found if NEAR_M <= math.dist(m[:2], pad) <= FAR_M and min(range(len(at)), key=lambda j: math.dist(m[:2], at[j])) == i]
        have += len(own)
        lights += [(*m, i) for m in ring(pad, own, taken, inside, [x[:3] for x in lights])]
    return pads, lights, have


def things(site):
    """Car parks, containers in rows, and a chain-link fence along the compound with a gate wherever a road goes through."""
    from shapely.geometry import LineString as Line, Polygon
    cfg = site.config.get('things', {})
    ll = lambda e, n: dict(zip(('lat', 'lon'), (round(float(v), 8) for v in site.latlon(e, n))))
    parks = [dict(photo=p['photo'], ring=[ll(*q) for q in p['outlineEN']]) for p in cfg.get('parks', [])]
    props = []
    for row in cfg.get('rows', []):
        a = math.radians(row.get('alongDeg', 0))
        for i in range(row['count']):
            e, n = row['from'][0]+i*row['stepM']*math.cos(a), row['from'][1]+i*row['stepM']*math.sin(a)
            props.append(dict(kind=row['kind'], headingDeg=row['headingDeg'], colour=row['colours'][i % len(row['colours'])], **ll(e, n)))
    fences = []
    if 'fence' in cfg:
        ring = site.compound().buffer(-cfg['fence'].get('insetM', 2)).exterior
        boundary = site.compound().exterior
        lines = [(Line(p), w) for _, (t, p) in site.map.items() if 'highway' in t and len(p) > 1 for w in [ROADS.get(t['highway'], 6)]]
        lines += [(l, w) for l, w in site.roads()]
        gates = [ring.interpolate(ring.project(x)).buffer(w/2+3) for l, w in lines for x in shapely.get_parts(l.intersection(boundary)) if x.geom_type == 'Point']
        left = ring.difference(unary_union(gates)) if gates else ring
        for part in getattr(left, 'geoms', [left]):
            fences.append(dict(line=[ll(*q) for q in part.coords]))
    return dict(parks=parks, props=props, fences=fences)


def main():
    args = arguments(argparse.ArgumentParser(description=__doc__)).parse_args()
    site = Site(args.site, args.root)
    pads, lights, have = plan(site)
    out = dict(version=1, pads=[dict(lat=a, lon=b, **(dict(circleM=r) if r else {})) for (a, b), (_, _, r) in zip(pads, site.pads())], lights=[])
    for x, y, height, pad in lights:
        lat, lon = site.latlon(x, y)
        out['lights'].append(dict(lat=round(float(lat), 8), lon=round(float(lon), 8), heightM=height, pad=pad, aimM=AIM_M))
    out.update(things(site))
    if site.config.get("waterTowers"):
        out["waterTowers"] = site.config["waterTowers"]
    path = site.folder/'pads.json'
    path.write_text(json.dumps(out, indent=1)+'\n', encoding='utf-8')
    print(f'{path}: {have} mapped, {len(lights)-have} made up, for {len(pads)} pad(s)')


if __name__ == '__main__':
    main()

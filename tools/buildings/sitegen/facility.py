"""Make the guides of one site's ground plate: the photo, finished and in the streamed imagery's colours, and the map's surfaces.

Writes to sitegen/<site>: facility-photo.png and facility-plan.png (what the model sees), classes.png (one surface per pixel,
255 = not mapped), changed.png (the finished works), coverage.png (where the plate replaces the streamed ground) and facility.json.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys

import numpy as np
from PIL import Image
import shapely
from scipy import ndimage as ndi
from shapely.geometry import LineString, Point, Polygon
from shapely.ops import unary_union

if __package__:
    from .launchsite import Site, arguments, save
else:
    from launchsite import Site, arguments, save

WATER, GREEN, GRAVEL, CONCRETE, ASPHALT, TRACK, UNMAPPED = 0, 1, 2, 3, 4, 5, 255
PALETTE = np.array([[49, 89, 99], [125, 153, 87], [196, 172, 124], [200, 198, 188], [153, 152, 142], [222, 190, 128]], np.uint8)
ROADS = {'footway': 2, 'track': 4, 'unclassified': 9, 'tertiary': 11}
FEATHER_M = 14
KINDS = dict(water=WATER, grass=GREEN, gravel=GRAVEL, concrete=CONCRETE, asphalt=ASPHALT, track=TRACK)


LINK_M, LINK_WIDTH = 120, 6


def links(roads, pads, finished):
    """Short roads where the finished works' own are not mapped: from every dead end and every pad to the nearest road, until
    all of it hangs together. `roads` are (line, width)."""
    from shapely.ops import nearest_points
    ways = [line.buffer(width/2) for line, width in roads]
    made = []

    def join(start, others):
        others = unary_union(others)
        if others.is_empty or not 0 < start.distance(others) <= LINK_M:
            return
        a, b = nearest_points(start, others)
        # A little into both, so that no seam is left.
        dx, dy = (b.x-a.x)/a.distance(b), (b.y-a.y)/a.distance(b)
        made.append(LineString([(a.x-3*dx, a.y-3*dy), (b.x+3*dx, b.y+3*dy)]).buffer(LINK_WIDTH/2))

    for i, (line, _) in enumerate(roads):
        for end in (Point(line.coords[0]), Point(line.coords[-1])):
            rest = ways[:i]+ways[i+1:]
            if finished.buffer(5).contains(end) and line.coords[0] != line.coords[-1] and end.distance(unary_union(rest+pads)) > 1:
                join(end, rest+pads)
    # What still stands alone goes to the nearest part of the main network, nearest first.
    parts = list(shapely.get_parts(unary_union(ways+pads+made)))
    main = max(parts, key=lambda p: p.area)
    alone = [p for p in parts if p is not main and p.intersects(finished)]
    while alone:
        part = min(alone, key=lambda p: p.distance(main))
        alone.remove(part)
        join(part, [main])
        main = unary_union([main, part, *made[-1:]])
    return made


def finished_area(site):
    works = site.config.get('finishedWays', {})
    compound = site.compound()
    if works.get('all'):
        return compound
    return site.ways('finishedWays').buffer(works.get('marginM', 0)).intersection(compound)


def ground(site):
    """What lies between the roads and pads of finished works."""
    return KINDS[site.config.get('finishedWays', {}).get('ground', 'grass')]


def works(site):
    """Roads as (line, width), and what stands in or at the finished works, with room round it."""
    finished = finished_area(site)
    removed = set(site.config.get('removedWays', {}).get('ways', []))
    stands, roads = [], site.roads()
    for way, (tags, points) in site.map.items():
        if len(points) < 2:
            continue
        poly = site.polygon(way)
        near = not finished.is_empty and site.line(way, 1).intersects(finished)
        if 'highway' in tags:
            roads.append((LineString(points), ROADS.get(tags['highway'], 6)))
        if tags.get('aeroway') == 'flame_trench' and near and poly:
            stands.append(poly.buffer(22))
        if poly and ('building' in tags or tags.get('man_made') in ('storage_tank', 'tower')) and way not in removed and near:
            stands.append(poly.buffer(7))
    # Tanks in a row share one pad.
    return finished, roads, unary_union(stands).buffer(7).buffer(-7) if stands else None


def links_of(site, found=None):
    finished, roads, pads = found or works(site)
    if finished.is_empty:
        return []
    circles = [Point(x, y).buffer(r) for x, y, r in site.pads() if r]
    # On grass every stand needs its road. On laid ground only the roads themselves have to meet.
    stood = [p for p in shapely.get_parts(pads) if p.intersects(finished)] if pads is not None and ground(site) == GREEN else []
    return links(roads, stood+circles, finished)


def noise(shape, size, seed):
    """Soft random field of one scale in pixels, about -1 to 1."""
    field = ndi.gaussian_filter(np.random.default_rng(seed).standard_normal(shape, dtype=np.float32), size, mode='wrap')
    return np.tanh(field/field.std()/1.5)


def ragged(site, ids, pitch, share=1):
    """Sand and gravel run into each other with a wandering edge, the same at every pitch. Concrete is laid in smooth sections:
    wherever one side of a border is concrete or asphalt the border stays exactly on the map."""
    amount = site.config.get('worn', {}).get('raggedM', 0)*share
    if not amount:
        return ids
    shift = [noise((site.size,)*2, 14, 11+i)*amount+noise((site.size,)*2, 3, 21+i)*amount*.35 for i in (0, 1)]
    if pitch != 1:
        shift = [ndi.zoom(s, 1/pitch, order=1, grid_mode=True, mode='nearest') for s in shift]
    rows, cols = np.ogrid[:ids.shape[0], :ids.shape[1]]
    last = ids.shape[0]-1
    moved = ids[np.rint(rows+shift[0]/pitch).astype(int).clip(0, last), np.rint(cols+shift[1]/pitch).astype(int).clip(0, last)]
    laid = np.isin(ids, (CONCRETE, ASPHALT)) | np.isin(moved, (CONCRETE, ASPHALT))
    return np.where(laid, ids, moved)


def surfaces(site, pitch=1.0):
    """The mapped surface of every pixel. A finished area is grass with paving only round what stands in it."""
    def mask(shape):
        return site.mask(shape, pitch)

    ids = np.full((round(site.size/pitch),)*2, UNMAPPED, np.uint8)
    removed = set(site.config.get('removedWays', {}).get('ways', []))
    found = finished, roads, pads = works(site)
    inside = mask(finished)
    layers = [[] for _ in range(6)]
    for way, (tags, points) in site.map.items():
        poly = site.polygon(way)
        if tags.get('landuse') == 'grass' and poly:
            layers[0].append((poly, GREEN))
        if tags.get('aeroway') == 'apron' and poly:
            layers[2].append((poly, CONCRETE))
        if 'highway' in tags and len(points) > 1:
            layers[3].append((site.line(way, ROADS.get(tags['highway'], 6)), KINDS[site.config.get('roadSurface', {}).get(tags['highway'], 'asphalt')]))
        if ('railway' in tags or tags.get('barrier') == 'retaining_wall') and len(points) > 1:
            layers[4].append((site.line(way, 1), ASPHALT))
        if tags.get('aeroway') == 'flame_trench' and len(points) > 1:
            layers[4].append((poly or site.line(way, 10), CONCRETE))
        if poly and ('building' in tags or tags.get('man_made') in ('storage_tank', 'tower')) and way not in removed:
            layers[5].append((poly, CONCRETE))
    for kind in {k for _, k in layers[0]}:
        ids[mask(unary_union([s for s, k in layers[0] if k == kind]))] = kind
    grass, base = ids == GREEN, ground(site)
    ids[inside] = base
    for s in site.config.get('surfaces', []):
        ids[mask((site.polygon(s['way']) if 'way' in s else Polygon(s['outlineEN'])).buffer(s.get('growM', 0))) & inside] = KINDS[s['surface']]
    if pads is not None:
        ids[mask(pads) & inside & ~(grass & (base == GREEN))] = CONCRETE
    ids = np.where(inside, ragged(site, ids, pitch), ids)
    for line, width, surface in site.roads(True):
        layers[3].append((line.buffer(width/2), KINDS[surface]))
    if not finished.is_empty:
        ids[mask(unary_union(links_of(site, found))) & inside & ((ids == GREEN) | (base != GREEN))] = KINDS[site.config.get('linkSurface', 'asphalt')]
    # A sandy track that crosses paving is a worn lane of it.
    layers[3] = [(s, ASPHALT if k == TRACK else k) for s, k in layers[3]] if False else layers[3]
    for layer in layers[2:]:
        # One surface to a layer.
        for kind in {k for _, k in layer}:
            here = mask(unary_union([s for s, k in layer if k == kind]))
            ids[here & ((ids != CONCRETE) if kind == TRACK else True)] = kind
            if kind == TRACK and 'worn' not in site.config:
                ids[here & (ids == CONCRETE)] = ASPHALT
    soft = ragged(site, ids, pitch, .25)        # a road keeps its line
    ids = np.where(inside & (soft != UNMAPPED), soft, ids)
    for x, y, r in site.pads():
        if r:
            ids[mask(Point(x, y).buffer(r, 64))] = CONCRETE
            # A dark joint round it, and one half way in.
            for at in (r, r/2):
                ids[mask(Point(x, y).buffer(at, 64).exterior.buffer(.35))] = ASPHALT
    ids[mask(site.ways('basins'))] = WATER
    return ids, inside


def colour_class(rgb):
    """What an unmapped pixel looks like."""
    r, g, b = np.moveaxis(rgb.astype(np.float32), -1, 0)
    ids = np.full(r.shape, CONCRETE, np.uint8)
    ids[(g > b+5) & (g > r-5)] = GREEN
    ids[(r > b+18) & (r > g)] = GRAVEL
    ids[(b > r+8) & (r < 90)] = WATER
    return ids


def quilt(source, usable, shape, rng, size=56, lap=20):
    """Random patches of the usable part of a photo, feathered over each other."""
    share = ndi.uniform_filter(usable.astype(np.float32), size)
    half = size//2
    share[:half] = share[-half:] = 0
    share[:, :half] = share[:, -half:] = 0
    spots = np.argwhere(share >= min(.97, share.max()-.01))
    if not len(spots) or share.max() < .6:
        raise ValueError('The reference photo has too little of one surface')
    ramp = np.minimum(1, (np.minimum(np.arange(size), np.arange(size)[::-1])+1)/lap)
    window = np.outer(ramp, ramp)[..., None]
    total, weight = np.zeros((*shape, 3), np.float32), np.zeros((*shape, 1), np.float32)
    step = size-lap
    for y in range(-lap, shape[0], step):
        for x in range(-lap, shape[1], step):
            cy, cx = spots[rng.integers(len(spots))]
            patch = source[cy-half:cy-half+size, cx-half:cx-half+size].astype(np.float32)
            patch = np.rot90(patch, rng.integers(4))
            y0, x0 = max(y, 0), max(x, 0)
            y1, x1 = min(y+size, shape[0]), min(x+size, shape[1])
            if y1 <= y0 or x1 <= x0:
                continue
            cut = np.s_[y0-y:y1-y, x0-x:x1-x]
            total[y0:y1, x0:x1] += patch[cut]*window[cut]
            weight[y0:y1, x0:x1] += window[cut]
    return total/np.maximum(weight, 1e-6)


def laydown(photo, ids):
    """Ground mapped as grass that the photo shows covered in stone for the works."""
    bare = (ids == GREEN) & (colour_class(photo) != GREEN) & (photo.mean(axis=2) > 165)
    labels, count = ndi.label(ndi.binary_opening(ndi.binary_closing(bare, iterations=3), iterations=6))
    large = np.flatnonzero(np.bincount(labels.ravel(), minlength=count+1)[1:] > 1500)+1
    return ndi.binary_dilation(np.isin(labels, large), iterations=8) & (ids == GREEN)


def worn(site, reference, ids, own, rng):
    """Ground in use: each surface from the sample's own patches, then stains, drifted sand and wheel marks along every road."""
    luma, spread = reference.mean(axis=2), np.ptp(reference, axis=2)
    calm = ndi.gaussian_filter(np.abs(luma-ndi.gaussian_filter(luma, 2)), 3) < 6
    samples = {'concrete': calm & (luma > 160) & (spread < 34) & (np.abs(luma-ndi.gaussian_filter(luma, 12)) < 12), 'gravel': calm & (luma > 150) & (spread >= 30) & (reference[..., 0] > reference[..., 1]) & (np.abs(luma-ndi.gaussian_filter(luma, 12)) < 12)}
    out = np.zeros((*ids.shape, 3), np.float32)
    made = {}
    for name, usable in samples.items():
        tile = quilt(reference, usable, ids.shape, rng, 40, 18)
        made[name] = (tile-np.median(tile.reshape(-1, 3), axis=0))*1.1
    for name, kind in KINDS.items():
        if name in own:
            out[ids == kind] = (np.array(own[name])+made['concrete' if name in ('concrete', 'asphalt') else 'gravel'])[ids == kind]
    east, north = site.grid()
    n = [noise(ids.shape, s, 40+i) for i, s in enumerate((3, 9, 28))]
    # Sand that blew over the concrete: a few light patches, and a narrow broken band along each edge, wider where a sandy track
    # meets it (dust dragged on). The concrete must still read as concrete.
    laid = np.isin(ids, (CONCRETE, ASPHALT))
    drift = np.clip(n[2]*.7+n[1]*.5-.65, 0, 1)*.7*laid
    sand = np.isin(ids, (GRAVEL, TRACK))
    if sand.any() and laid.any():
        away = ndi.distance_transform_edt(~sand)
        reach = np.clip(1.6+1.4*n[2]+.9*n[0], .5, 3.6)
        spill = np.clip((reach-away)/reach, 0, 1)**.9*np.clip(.45+n[1]*.9+n[0]*.5, 0, 1)*.8
        drift = np.maximum(drift, spill*laid)
    if (ids == TRACK).any() and laid.any():
        along = ndi.distance_transform_edt(ids != TRACK)
        reach = np.clip(5+3*n[2]+2*n[0], 2, 9)
        dragged = np.clip((reach-along)/reach, 0, 1)**1.3*np.clip(.5+n[1]*.9+n[0]*.5, 0, 1)*.7
        drift = np.maximum(drift, dragged*laid)
    out += (np.array(own['gravel'])-np.array(own['concrete']))[None, None]*drift[..., None]
    out += (n[1]*5+n[2]*6)[..., None]
    for e, t, along, across, turn, depth in site.config['worn'].get('stains', []):
        c, s = np.cos(np.radians(turn)), np.sin(np.radians(turn))
        x, y = (east-e)*c+(north-t)*s, (north-t)*c-(east-e)*s
        far = np.hypot(x/along, y/across)+n[1]*.35+n[0]*.16
        out -= np.clip((1.05-far)/.35, 0, 1)[..., None]*np.array([.8, .95, 1.1])*depth
    # Tyre rubber, as on a runway: two wheel lines a route, the darkness normally distributed across each (densest on its centre),
    # streaky along the route, trailing off over the last 30 m before a pad. Dark grey-black no rubber: on concrete only a faint warm haze of dust carried in, soft and wide; only a faint dusty
    # shade on sand.
    pads = [(x, y, r) for x, y, r in site.pads() if r]
    rng = np.random.default_rng(site.config['seed']+5)
    rubber = np.zeros(ids.shape, np.float32)

    def streaks(length, scale):
        steps = int(length/scale)+4
        return np.interp(np.arange(0, length+1, 1.0)/scale, np.arange(steps), rng.standard_normal(steps))

    for line, width, _ in site.roads(True):
        near = site.mask(line.buffer(width))
        rows, cols = np.nonzero(near)
        pts = shapely.points(east[near], north[near])
        away = shapely.distance(pts, line)
        run = np.array([line.project(p) for p in pts])
        # Each wheel line gets its own streaks.
        wheel = np.clip(width*.2, 1.2, 2.4)
        long_, short = streaks(line.length, 7), streaks(line.length, 1.8)
        lay = np.clip(.5+.25*np.interp(run, np.arange(len(long_)), long_)+.1*np.interp(run, np.arange(len(short)), short)+.2*n[1][near], 0, 1)
        mark = np.exp(-.5*((away-wheel)/1.8)**2)*lay
        # Nothing hard-edged on a pad: fade over the 30 m before its edge.
        for x, y, r in pads:
            gap = np.hypot(east[near]-x, north[near]-y)-r
            t = np.clip(gap/30, 0, 1)
            mark *= t*t*(3-2*t)
        rubber[rows, cols] = np.maximum(rubber[rows, cols], mark)
    # A few loose marks round each pad: short arcs, now and then.
    for x, y, r in pads:
        for _ in range(4):
            a0, span, at = rng.uniform(0, 2*np.pi), rng.uniform(.4, 1.1), r+rng.uniform(4, 22)
            arc = LineString([(x+at*np.cos(a), y+at*np.sin(a)) for a in np.linspace(a0, a0+span, 24)])
            near = site.mask(arc.buffer(5))
            rows, cols = np.nonzero(near)
            d = shapely.distance(shapely.points(east[near], north[near]), arc)
            rubber[rows, cols] = np.maximum(rubber[rows, cols], np.exp(-.5*(d/1.6)**2)*(.15+.1*rng.random())*np.clip(.6+n[1][near], 0, 1))
    paved = np.isin(ids, (CONCRETE, ASPHALT))
    sandy = np.isin(ids, (GRAVEL, TRACK))
    out += (rubber*paved)[..., None]*np.array([2., -1, -6])  # a faint warm haze of dust carried in, not rubber
    out -= (rubber*sandy)[..., None]*np.array([3., 3.5, 4])
    return ndi.gaussian_filter(out, (.6, .6, 0))


def finish(photo, reference, ids, inside, colours, seed, site=None):
    """Take the works out of the photo: the same surfaces of a finished pad in their place, in the photo's own colours."""
    rng = np.random.default_rng(seed)
    r = reference.astype(np.float32)
    luma = r.mean(axis=2)
    flat = ndi.gaussian_filter(np.abs(luma-ndi.gaussian_filter(luma, 2)), 3) < 3.2
    green = (r[..., 1] > r[..., 2]+14) & (luma < 165) & flat
    paved = (np.ptp(r, axis=2) < 34) & (luma > 165) & flat
    blank = np.zeros((*ids.shape, 3), np.float32)
    grass = quilt(r, green, ids.shape, rng) if (ids[inside] == GREEN).any() else blank
    paving = quilt(r, paved, ids.shape, rng)
    out = photo.astype(np.float32).copy()
    grass += np.array(colours['green']['streamed'])-np.median(grass.reshape(-1, 3), axis=0)
    paving += np.array(colours['paved']['streamed'])-np.median(paving.reshape(-1, 3), axis=0)
    fill = np.where((ids == GREEN)[..., None], grass, paving)
    own = colours.get('own', {})
    if own:
        # Wide laid ground shows the patches of the sample: keep only their grain.
        fill += np.median(fill.reshape(-1, 3), axis=0)-ndi.gaussian_filter(fill, (9, 9, 0))
    for name, kind in KINDS.items():
        if name in own:
            fill[ids == kind] += np.array(own[name])-np.array(colours['paved']['streamed'])
    if 'asphalt' not in own:
        fill[ids == ASPHALT] *= .86
    soft = ndi.gaussian_filter(fill, (.7, .7, 0))
    if site is not None and 'worn' in site.config:
        soft = worn(site, r, ids, own, rng)
    edge = np.clip(ndi.distance_transform_edt(inside)/5, 0, 1)[..., None]
    return np.where(inside[..., None], out*(1-edge)+soft*edge, out).clip(0, 255).astype(np.uint8)


def streamed(site, pages):
    """The imagery the game streams here, from a page cache it made. Only reads. Kept as streamed.png."""
    path = site.folder/'streamed.png'
    if pages is None:
        if not path.exists():
            raise SystemExit(f'{path} is missing: give --pages <a cache folder of a flight at the site>')
        return np.asarray(Image.open(path).convert('RGB'))
    here = Path(__file__).resolve()
    sys.path[:0] = [str(here.parents[1]), str(here.parents[2]/'baker')]
    from esbaker import cubemap, pack
    from esbuildings.geo import TangentFrame
    east, north = site.grid()
    face, u, v = cubemap.latlon_to_face_uv(*TangentFrame(site.lat, site.lon).unproject_en(east, north))
    face = int(np.ravel(face)[0])
    out, have = np.zeros((*east.shape, 3), np.uint8), np.zeros(east.shape, bool)
    for level in range(13, 18):
        x, y = u*(1 << level), v*(1 << level)
        tx, ty = x.astype(int), y.astype(int)
        for a in np.unique(tx):
            for b in np.unique(ty):
                file = Path(pages)/f'pages/ondemand_aerial/f{face}/L{level}/{b}/{a}.espg'
                if not file.exists():
                    continue
                raw = file.read_bytes()
                page = pack.decode_page(raw[28:], struct.unpack('<H', raw[6:8])[0])
                m = (tx == a) & (ty == b)
                texel = page[((y[m]-b)*240+8).astype(int).clip(0, 255), ((x[m]-a)*240+8).astype(int).clip(0, 255)]
                solid = texel[:, 3] > 250
                at = np.flatnonzero(m)[solid]
                out.reshape(-1, 3)[at] = texel[solid, :3]
                have.reshape(-1)[at] = True
    if have.mean() < .99:
        raise SystemExit(f'{pages} holds imagery for only {have.mean():.0%} of the plate')
    save(path, out)
    return out


def tone(photo, target, ids, changed):
    """Bring each kind of surface to the colours it has in the target, measured where both photos show the same kind."""
    source, goal = photo.astype(np.float32), target.astype(np.float32)
    kind = np.where(ids == UNMAPPED, colour_class(photo), ids)
    green = {True: kind == GREEN, False: kind != GREEN}
    result, total = np.zeros_like(source), np.zeros(kind.shape, np.float32)
    report = {}
    for is_green, mask in green.items():
        luma = goal.mean(axis=2)
        same = mask & ~changed & ((luma < 120) if is_green else (luma > 105)) & (kind != WATER)
        if same.sum() < 2000:
            raise ValueError('Too little unchanged ground to match colours on')
        a, b = source[same], goal[same]
        ma, mb = np.median(a, axis=0), np.median(b, axis=0)
        spread = np.clip(b.std(axis=0)/np.maximum(a.std(axis=0), 1), .7, 1.15)
        weight = ndi.gaussian_filter(mask.astype(np.float32), 1.5)
        result += (mb+(source-ma)*spread)*weight[..., None]
        total += weight
        report['green' if is_green else 'paved'] = dict(photo=ma.tolist(), streamed=mb.tolist())
    return (result/np.maximum(total, 1e-6)[..., None]).clip(0, 255).astype(np.uint8), report


def coverage(site, ids):
    """1 where the plate is the ground: inside the compound, off woods and wetland, fading out over its border."""
    wild = [site.polygon(way) for way, (tags, _) in site.map.items() if tags.get('natural') in ('wood', 'scrub', 'wetland')]
    inside = site.mask(site.compound()) & ~site.mask(unary_union([p for p in wild if p]).difference(finished_area(site)))
    deep = ndi.distance_transform_edt(np.pad(inside, 1))[1:-1, 1:-1]
    edge = site.config.get('worn', {}).get('edgeM', 0)
    if edge:
        deep = np.maximum(0, deep-np.clip(noise(inside.shape, 6, 31)+.5*noise(inside.shape, 2, 32), 0, 1)*edge)
    t = np.clip(deep/site.config.get('featherM', FEATHER_M), 0, 1)
    return t*t*(3-2*t)


def main():
    parser = arguments(argparse.ArgumentParser(description=__doc__))
    parser.add_argument('--pages', type=Path, help='page cache to read the streamed imagery from (first run)')
    args = parser.parse_args()
    site = Site(args.site, args.root)
    ids, inside = surfaces(site)
    photo = site.aerial()
    target = streamed(site, args.pages)
    inside |= laydown(photo, ids)
    photo, report = tone(photo, target, ids, inside)
    report['own'] = site.config.get('colours', {})
    photo_before = photo
    photo = finish(photo, site.reference(), ids, inside, report, site.config['seed'], site)
    yard = site.config.get('worn', {}).get('yardEN')
    if yard:
        w, s, e, n = yard
        left, top = int(w-site.bounds[0]), int(site.bounds[3]-n)
        crop = Image.fromarray(photo_before).crop((left, top, left+int(e-w), top+int(n-s)))
        crop.resize((512, 512*crop.height//crop.width//16*16), Image.Resampling.LANCZOS).save(site.folder/'facility-yard.png')
    mapped = ids != UNMAPPED
    plan = (36+.68*photo).astype(np.uint8)
    plan[mapped] = PALETTE[ids[mapped]]
    cover = coverage(site, ids)
    save(site.folder/'facility-photo.png', photo)
    save(site.folder/'facility-plan.png', plan)
    save(site.folder/'classes.png', ids)
    save(site.folder/'changed.png', inside.astype(np.uint8)*255)
    save(site.folder/'coverage.png', np.rint(cover*255).astype(np.uint8))
    files = [site.config['photo']['file'], 'reference.tif', 'streamed.png']
    meta = dict(site=site.name, title=site.config['title'], marker=site.config['marker'], boundsENMetres=site.bounds, pixelsPerMetre=1,
                photo=site.config['photo'], reference=site.config['reference'], layout='OpenStreetMap contributors (ODbL)',
                osmSHA256=site.map_sha256, sha256={f: hashlib.sha256((site.folder/f).read_bytes()).hexdigest() for f in files},
                colours=report, finished=site.config.get('finishedWays'), removed=site.config.get('removedWays'))
    (site.folder/'facility.json').write_text(json.dumps(meta, indent=2)+'\n', encoding='utf-8')
    print(site.folder, report)


if __name__ == '__main__':
    main()

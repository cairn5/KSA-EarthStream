"""Bake one site's material set from the generated ground. All height values are in metres and for shading only."""
import argparse
import hashlib
import json

import numpy as np
from PIL import Image
from shapely.geometry import Point
from shapely.ops import unary_union
from scipy.ndimage import binary_erosion, distance_transform_edt, gaussian_filter, maximum_filter, zoom

if __package__:
    from .facility import ASPHALT, CONCRETE, GRAVEL, GREEN, KINDS, TRACK, UNMAPPED, WATER, colour_class, surfaces
    from .launchsite import Site, arguments
else:
    from facility import ASPHALT, CONCRETE, GRAVEL, GREEN, KINDS, TRACK, UNMAPPED, WATER, colour_class, surfaces
    from launchsite import Site, arguments

SCALE = 8                                # pixels a metre
LIMIT = .05
# Water, vegetation, gravel, concrete, asphalt, sandy track. The relief limits are artistic.
AMPLITUDE = np.array([0, .044, .022, .004, .007, .016], np.float32)
ROUGH = np.array([.12, .86, .79, .66, .72, .8], np.float32)
BASE = np.array([[34, 52, 58], [88, 103, 90], [186, 184, 172], [186, 188, 177], [170, 172, 164], [200, 183, 148]], np.float32)
BORDER_M = 60


def classes(mapped, rgb):
    """The map's surface where it has one, else what the pixel looks like. Only mapped water is water."""
    looks = colour_class(rgb)
    looks[looks == WATER] = GREEN
    return np.where(mapped == UNMAPPED, looks, mapped).astype(np.uint8), mapped != UNMAPPED


def worn(rgb, ids, own):
    """Ground in use: every surface at its own colour on the whole, with all the patches, stains and tracks the model drew."""
    out, mine = rgb.copy(), np.isin(ids, list(own))
    share = np.zeros(ids.shape, np.float32)
    shift = np.zeros_like(rgb)
    for kind, colour in own.items():
        here = ids == kind
        if here.any():
            weight = gaussian_filter(here.astype(np.float32), 2.5)
            shift += (np.array(colour, np.float32)-np.median(rgb[here], axis=0))*weight[..., None]
            share += weight
    out += shift/np.maximum(share, .05)[..., None]
    # Light and dark as drawn. Hue only a little: one patch in another colour is the model's mistake.
    target = np.zeros((len(BASE), 3), np.float32)
    for kind, colour in own.items():
        target[kind] = colour
    change = out-target[ids]
    light = change.mean(axis=-1, keepdims=True)
    out = target[ids]+np.tanh(light/70)*70+np.tanh((change-light)/14)*14
    return np.where(mine[..., None], out, rgb), mine


def laid(rgb, ids, own):
    """Surfaces whose colour the settings give: from the picture only its wear and grain, whatever surface it drew there."""
    kinds = [k for k in own if (ids == k).any()]
    if not kinds:
        return rgb, np.zeros(ids.shape, bool)
    drawn = np.array([np.median(rgb[ids == k], axis=0) for k in kinds])
    nearest = drawn[np.argmin(((rgb[:, :, None]-drawn)**2).sum(axis=-1), axis=-1)]
    wear = np.tanh((rgb-nearest).mean(axis=-1)/22)*22
    mine = np.isin(ids, kinds)
    target = np.zeros((len(BASE), 3), np.float32)
    for k in kinds:
        target[k] = own[k]
    out = rgb.copy()
    out[mine] = (target[ids]+wear[..., None])[mine]
    return out, mine


def match(rgb, ids, known, streamed, changed, cover, own=None, used=False):
    """Give each surface the streamed imagery's median colour, then take its broad tone over towards the plate's border."""
    out = rgb.astype(np.float32).copy()
    fixed, mine_own = (worn if used else laid)(out, ids, own or {})
    inside = cover > .02
    palette = BASE.copy()
    for kind, colour in (own or {}).items():
        palette[kind] = colour
    looks = colour_class(streamed)
    # Where the model drew grass on paving or the reverse, start from that surface's own colour.
    drawn = colour_class(rgb) == GREEN
    for kind in range(1, len(BASE)):
        mine = ids == kind
        right, wrong = mine & (drawn == (kind == GREEN)), mine & (drawn != (kind == GREEN)) & known
        if right.any() and kind != GREEN:
            out[wrong] = np.median(rgb[right], axis=0)
    rgb = out.copy()
    # Dry and brown ground keeps its hue: the shift is the green's.
    lush = gaussian_filter(np.clip((rgb[..., 1]-np.maximum(rgb[..., 0], rgb[..., 2]))/12, 0, 1), 2)
    for kind in range(1, len(BASE)):
        mine = (ids == kind) & inside
        theirs = mine & ~changed & ((looks == GREEN) == (kind == GREEN)) & (looks != WATER)
        if theirs.sum() > 1500 and kind not in (own or {}):
            palette[kind] = np.median(streamed[theirs], axis=0)
        if mine.any():
            # The grass sets the green's median, not the marsh.
            typical = mine & (lush > .6) if kind == GREEN and (mine & (lush > .6)).any() else mine
            weight = gaussian_filter(mine.astype(np.float32), .8)[..., None]
            if kind == GREEN:
                weight = weight*lush[..., None]
            out += (palette[kind]-np.median(rgb[typical], axis=0))*weight
    # The same ground lies on both sides of the border. Leave the works out: the streamed photo is older than they are.
    same = (~changed & (ids != WATER)).astype(np.float32)
    share = gaussian_filter(same, 10)[..., None]
    step = np.stack([gaussian_filter((streamed[..., c]-out[..., c])*same, 10) for c in range(3)], axis=-1)/np.maximum(share, .05)
    inward = np.clip(distance_transform_edt(cover > 0)/BORDER_M, 0, 1)
    out += step*(1-inward*inward*(3-2*inward))[..., None]
    out[mine_own] = fixed[mine_own]
    return out.clip(0, 255), palette


def only_mapped_water(rgb, mapped):
    """The model sometimes draws a pond of its own. Fill it from round about."""
    pond = (mapped == UNMAPPED) & (colour_class(rgb) == WATER)
    if not pond.any():
        return rgb
    pond = gaussian_filter(pond.astype(np.float32), 2) > .12
    dry = (~pond).astype(np.float32)
    fill = np.stack([gaussian_filter(rgb[..., c]*dry, 9) for c in range(3)], axis=-1)/np.maximum(gaussian_filter(dry, 9), .02)[..., None]
    weight = gaussian_filter(pond.astype(np.float32), 1)[..., None]
    return rgb*(1-weight)+fill*weight


def sharpen(rgb, mapped, fine, enlarge):
    """The enlarged picture with every mapped surface in its own colours up to its true edge: a metre's pixel mixes two of them."""
    big = enlarge(rgb.clip(0, 255).astype(np.uint8)).copy()
    for kind in (*range(1, len(BASE)), UNMAPPED):
        core = binary_erosion(mapped == kind, iterations=1, border_value=1)
        if not core.any():
            continue
        rows, cols = distance_transform_edt(~core, return_distances=False, return_indices=True)
        edge = (fine == kind) & ~enlarge(binary_erosion(core, border_value=1).astype(np.uint8), Image.Resampling.NEAREST).astype(bool)
        big[edge] = enlarge(rgb[rows, cols].clip(0, 255).astype(np.uint8))[edge]
    return big


def finer(drawn, ppm, correct):
    """A drawing at 2 pixels a metre, given the colour corrections of the 1 m pipeline: `correct` takes the drawing at 1 m (a
    box average of it) and returns its corrected version. The correction is carried over to the finer picture as a difference,
    so every detail the finer picture has is kept."""
    if ppm == 1:
        return correct(drawn)
    n = drawn.shape[0]//ppm
    small = drawn.reshape(n, ppm, n, ppm, -1).mean(axis=(1, 3))
    return drawn+zoom(correct(small)-small, (ppm, ppm, 1), order=1, grid_mode=True, mode='nearest')


def normals(z, pitch):
    south, east = np.gradient(z, pitch)
    inv = 1 / np.sqrt(1 + east*east + south*south)
    return np.stack((-east*inv, south*inv, inv), axis=-1).astype(np.float32)


def bake(rgb, ai, ids, mapped, seed, palette=BASE, used=False):
    # Reject low-frequency brightness and high-contrast silhouettes. Never use
    # the absolute grayscale level of a roof, shadow or tree as elevation.
    residual = ai - gaussian_filter(ai, 1.5*SCALE)
    residual *= np.exp(-np.square(residual / 20))
    # The picture's edges lie up to a metre off the map's: nothing of it where two surfaces meet.
    meet = np.zeros(ids.shape, np.float32)
    meet[1:] = ids[1:] != ids[:-1]
    meet[:, 1:] = np.maximum(meet[:, 1:], ids[:, 1:] != ids[:, :-1])
    meet = maximum_filter(meet, 2*SCALE+1)
    residual *= 1-gaussian_filter(meet, SCALE/4)
    rng = np.random.default_rng(seed)
    grain = rng.standard_normal(ids.shape, dtype=np.float32)
    detail = gaussian_filter(grain, 1.2)*1.8 + grain*.38
    # Tufts, stains and patches between the grain and what a picture of one metre a pixel shows.
    for size, share in ((.3, .5), (.8, .6)):
        patch = gaussian_filter(rng.standard_normal(ids.shape, dtype=np.float32), size*SCALE)
        detail += patch*(share/patch.std())
    z = AMPLITUDE[ids] * np.tanh(detail + residual*.065)
    rough = np.clip(ROUGH[ids] + .04*detail + .002*residual, .05, .98)
    rough[ids == 0] = ROUGH[0]
    # Pull mapped surfaces towards their own colour, strongly only where the model drew something else.
    strength = np.array([.85, .15, .35, .3, .3, .3], np.float32)[ids]*mapped
    if used:
        strength *= ids == WATER
        mapped = mapped & (ids == WATER)
    delta = rgb - palette[ids].astype(np.float32)
    weight = np.maximum(strength, mapped * np.clip((np.max(abs(delta), axis=2)-58)/60, 0, .96))
    color = rgb - delta*weight[:, :, None]
    color += ((detail*5 + residual*.65)*(ids != 0))[:, :, None]
    return np.clip(color, 0, 255).astype(np.uint8), rough, z


def render(rgb, normal, rough):
    # Overhead orthographic preview. GGX highlights and diffuse skylight.
    x, y, z = normal.transpose(2, 0, 1)
    nl = np.clip(-.8*x + .48*y + .36*z, 0, 1)
    nh = np.clip((nl + z) / np.sqrt(2.72), 0, 1)
    a2 = rough**4
    d = a2 / (1 + nh*nh*(a2-1))**2
    k = (rough+1)**2/8
    spec = .04*d*nl / (4*(nl*(1-k)+k)*(z*(1-k)+k))
    linear = (rgb.astype(np.float32)/255)**2.2
    lit = linear*(.28+1.8*nl[:, :, None]) + 1.8*spec[:, :, None]
    return (255*np.clip(lit, 0, 1)**(1/2.2)).astype(np.uint8)


def main():
    parser = arguments(argparse.ArgumentParser(description=__doc__))
    parser.add_argument('--seed', type=int)
    args = parser.parse_args()
    site = Site(args.site, args.root)
    seed = args.seed if args.seed is not None else site.config['seed']
    folder = site.folder
    dest = folder/f'pbr-{seed}'
    dest.mkdir(exist_ok=True)
    side = site.size*SCALE
    inputs = {}
    fine, _ = surfaces(site, 1/SCALE)

    def read(name, mode, ppm=1):
        path = folder/f'{name}.png'
        inputs[path.name] = hashlib.sha256(path.read_bytes()).hexdigest()
        with Image.open(path) as image:
            if image.size != (site.size*ppm,)*2:
                raise ValueError(f'{name}: expected the full frame, {ppm} px a metre')
            return np.asarray(image.convert(mode))

    def pitch_of(name):
        """1 or 2 pixels a metre, from the size of the drawing."""
        with Image.open(folder/f'{name}.png') as image:
            if image.width not in (site.size, 2*site.size):
                raise ValueError(f'{name}: {image.width} px is neither {site.size} nor {2*site.size}')
            return image.width//site.size

    def enlarge(pixels, how=Image.Resampling.BICUBIC):
        return np.asarray(Image.fromarray(pixels).resize((side, side), how))

    meta = json.loads((folder/'facility.json').read_bytes())
    site.map
    if site.map_sha256 != meta['osmSHA256']:
        raise ValueError('Map extract changed since guide generation')
    mapped = read('classes', 'L')
    cover = read('coverage', 'L')/255.
    ppm = pitch_of(f'facility-{seed}')
    own = {KINDS[k]: c for k, c in site.config.get('colours', {}).items()}
    used = 'worn' in site.config
    streamed, changed = read('streamed', 'RGB'), read('changed', 'L') > 0
    state = {}

    def correct(small):
        """What the 1 m pipeline makes of the drawing; its ids and palette are kept."""
        small = only_mapped_water(small.astype(np.float32), mapped)
        state['ids'], known = classes(mapped, small)
        out, state['palette'] = match(small, state['ids'], known, streamed, changed, cover, own, used)
        state['known'] = known
        return out

    rgb = finer(read(f'facility-{seed}', 'RGB', ppm).astype(np.float32), ppm, correct)
    ids, known, palette = state['ids'], state['known'], state['palette']
    big_known = fine != UNMAPPED
    big_ids = np.where(big_known, fine, enlarge(ids, Image.Resampling.NEAREST))
    mapped_at = np.kron(mapped, np.ones((ppm, ppm), np.uint8))       # the map's surfaces, a pixel of the drawing each
    if used:
        # Concrete keeps its true, straight edge against sand. Sand, gravel and tracks run into each other as drawn.
        def edges(classes):
            return np.where(classes == TRACK, GRAVEL, classes).astype(np.uint8)
        big_rgb = sharpen(rgb, edges(mapped_at), edges(fine), enlarge)
    else:
        big_rgb = sharpen(rgb, mapped_at, fine, enlarge)
    # The border belongs to the streamed photo's broad tones, not to one colour a surface.
    big_known = big_known & ((big_ids == WATER) | (enlarge((distance_transform_edt(cover > 0) > BORDER_M).astype(np.uint8), Image.Resampling.NEAREST) > 0))
    albedo, rough, height = bake(big_rgb.astype(np.float32), enlarge(read(f'relief-{seed}', 'L', pitch_of(f'relief-{seed}'))).astype(np.float32),
                                 big_ids, big_known, seed, palette, used)
    n = normals(height, 1/SCALE)
    n[big_ids == 0] = (0, 0, 1)  # Prevent bank slopes bleeding into water normals.
    images = dict(albedo=albedo, roughness=np.rint(255*rough).astype(np.uint8),
                  normal=np.rint(127.5*(n+1)).astype(np.uint8),
                  displacement=np.rint(height/LIMIT*32767+32768).astype(np.uint16),
                  coverage=np.rint(zoom(cover, SCALE, order=1, grid_mode=True, mode='nearest')*255).clip(0, 255).astype(np.uint8))
    for name, pixels in images.items():
        Image.fromarray(pixels).save(dest/(name+'.png'), compress_level=2)
    Image.fromarray(render(albedo, n, rough)).resize((1024, 1024), Image.Resampling.LANCZOS).save(dest/'lit.png')
    # What the game draws seen from above: the plate over the streamed photo.
    small = np.asarray(Image.fromarray(albedo).resize((site.size, site.size), Image.Resampling.BOX), np.float32)
    ground = np.asarray(Image.open(folder/'streamed.png').convert('RGB'), np.float32)
    Image.fromarray((small*cover[..., None]+ground*(1-cover[..., None])).astype(np.uint8)).save(dest/'blend.png')
    meta.update(inputs=inputs, pixelsPerMetre=SCALE, seed=seed, palette=palette.tolist(),
                albedo='sRGB', normal='linear tangent XYZ, +X east, +Y north, +Z up',
                roughness='linear perceptual roughness', metallic=0, coverage='0 = the streamed ground, 1 = the plate',
                displacement='cosmetic metres = (uint16 - 32768) * 0.05 / 32767')
    (dest/'material.json').write_text(json.dumps(meta, indent=2)+'\n', encoding='utf-8')
    print(dest, palette.round().tolist())


if __name__ == '__main__':
    main()

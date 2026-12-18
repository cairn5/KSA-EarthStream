"""Pack one site's material set for the game: two BC7 layers with complete mip chains, north up, and where they lie.

sitegen/<site>/site.esmat, little-endian: 'ESMT', version 3, side, layers (u32), latitude and longitude of the marker (f64), the
plate's west, south, east and north in metres from it (f32), zeros up to 64 bytes; the payload; its SHA-256. Layer 0 is sRGB
colour and linear roughness. Layer 1 is the normal's x and y, the cosmetic height centred on 128, and the coverage.

The game shows a texel only where the coverage is above 0. At every mip, a block further than KEEP blocks from any covered
texel is one constant block instead (the mean colour of the uncovered ground; a flat normal, no height, no coverage), so
the file packs far smaller for release. KEEP blocks (16 texels) is wider than any filtering or parallax reaches, so what
is drawn is unchanged: every kept block is byte for byte what it was.
"""
import argparse
import hashlib
import json
import struct

import numpy as np
from PIL import Image

if __package__:
    from .bc7 import encode
    from .launchsite import Site, arguments
else:
    from bc7 import encode
    from launchsite import Site, arguments

VERSION, HEADER = 3, 64
KEEP = 4                        # blocks kept round the coverage, at every mip
FLAT = (128, 128, 128, 0)       # layer 1 outside: flat normal, no height, no coverage


def mips(layer):
    """The layer and its mips down to 1 x 1. RGBX avoids alpha-weighted filtering of independent channels."""
    image = Image.fromarray(layer, 'RGBX')
    while True:
        yield np.asarray(image)
        if image.width == 1:
            break
        image = image.reduce(2)


def kept(coverage, keep=KEEP):
    """One flag a 4 x 4 block, by rows: the block holds a covered texel or lies within `keep` blocks of one."""
    if keep < 0:
        raise ValueError("Negative coverage margin")
    h, w = coverage.shape
    if h < 4 or w < 4:
        return np.ones((1, 1), bool)
    near = (coverage > 0).reshape(h//4, 4, w//4, 4).any(axis=(1, 3))
    for axis in (0, 1):
        grown = near.copy()
        for step in range(1, min(keep+1, near.shape[axis])):
            if axis == 0:
                grown[step:] |= near[:-step]
                grown[:-step] |= near[step:]
            else:
                grown[:, step:] |= near[:, :-step]
                grown[:, :-step] |= near[:, step:]
        near = grown
    return near


def block(colour):
    """One BC7 block of a single colour."""
    return encode(np.broadcast_to(np.asarray(colour, np.uint8), (4, 4, 4)).copy())


def pack(folder, target, marker, bounds, side=8192, keep=KEEP):
    def read(name):
        with Image.open(folder/(name+'.png')) as im:
            if im.size != (side, side):
                raise ValueError(name)
            return np.asarray(im)

    colour = np.dstack((read('albedo'), read('roughness')))
    height = read('displacement')
    if height.dtype != np.uint16:
        raise ValueError('Expected unsigned 16-bit height')
    # Centre each signed component on 128, including perfectly flat water.
    signed = np.rint((height.astype(np.float32)-32768)/256)
    relief = np.dstack((read('normal')[:, :, :2], np.clip(signed+128, 0, 255).astype('uint8'), read('coverage')))
    for layer in (colour, relief):
        if layer.shape != (side, side, 4) or layer.dtype != np.uint8:
            raise ValueError('Expected RGBA8')
    masks = [kept(m[:, :, 3], keep) for m in mips(relief)]
    outside = relief[:, :, 3] == 0
    mean = np.rint(colour[outside].mean(axis=0)) if outside.any() else colour.reshape(-1, 4).mean(axis=0)
    fills = (block(mean), block(FLAT))

    target.parent.mkdir(parents=True, exist_ok=True)
    tmp = target.with_suffix('.tmp')
    digest = hashlib.sha256()
    with tmp.open('wb') as f:
        f.write(struct.pack('<4sIIIdd4f', b'ESMT', VERSION, side, 2, marker['lat'], marker['lon'], *bounds).ljust(HEADER, b'\0'))
        for layer, fill in zip((colour, relief), fills):
            for image, mask in zip(mips(layer), masks):
                data = encode(image, keep=mask, fill=fill)
                digest.update(data)
                f.write(data)
        f.write(digest.digest())
    tmp.replace(target)


if __name__ == '__main__':
    parser = arguments(argparse.ArgumentParser(description=__doc__))
    parser.add_argument('--seed', type=int)
    args = parser.parse_args()
    site = Site(args.site, args.root)
    folder = site.folder/f'pbr-{args.seed if args.seed is not None else site.config["seed"]}'
    meta = json.loads((folder/'material.json').read_bytes())
    if tuple(meta['boundsENMetres']) != site.bounds or meta['marker'] != site.config['marker']:
        raise ValueError('The bake was made for another plate')
    pack(folder, site.folder/'site.esmat', site.config['marker'], site.bounds)
    print(site.folder/'site.esmat')

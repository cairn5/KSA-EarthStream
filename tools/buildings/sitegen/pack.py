"""Pack one site's material set for the game: two BC7 layers with complete mip chains, north up, and where they lie.

sitegen/<site>/site.esmat, little-endian: 'ESMT', version 3, side, layers (u32), latitude and longitude of the marker (f64), the
plate's west, south, east and north in metres from it (f32), zeros up to 64 bytes; the payload; its SHA-256. Layer 0 is sRGB
colour and linear roughness. Layer 1 is the normal's x and y, the cosmetic height centred on 128, and the coverage.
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


def pack(folder, target, marker, bounds, side=8192):
    def read(name):
        with Image.open(folder/(name+'.png')) as im:
            if im.size != (side, side):
                raise ValueError(name)
            return np.asarray(im)

    def layers():
        yield np.dstack((read('albedo'), read('roughness')))
        height = read('displacement')
        if height.dtype != np.uint16:
            raise ValueError('Expected unsigned 16-bit height')
        # Centre each signed component on 128, including perfectly flat water.
        signed = np.rint((height.astype(np.float32)-32768)/256)
        yield np.dstack((read('normal')[:, :, :2], np.clip(signed+128, 0, 255).astype('uint8'), read('coverage')))

    target.parent.mkdir(parents=True, exist_ok=True)
    tmp = target.with_suffix('.tmp')
    digest = hashlib.sha256()
    with tmp.open('wb') as f:
        f.write(struct.pack('<4sIIIdd4f', b'ESMT', VERSION, side, 2, marker['lat'], marker['lon'], *bounds).ljust(HEADER, b'\0'))
        for layer in layers():
            if layer.shape != (side, side, 4) or layer.dtype != np.uint8:
                raise ValueError('Expected RGBA8')
            # RGBX avoids alpha-weighted filtering of independent channels.
            image = Image.fromarray(layer, 'RGBX')
            while True:
                data = encode(np.asarray(image))
                digest.update(data)
                f.write(data)
                if image.width == 1:
                    break
                image = image.reduce(2)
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

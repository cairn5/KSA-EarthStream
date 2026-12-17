"""Pack LC-39A as two RGBA8 layers with complete mip chains, north up."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

import numpy as np
from PIL import Image


def pack(folder, target, side=4096):
    def read(name):
        with Image.open(folder/(name+'.png')) as im:
            if im.size != (side,side):
                raise ValueError(name)
            return np.asarray(im)

    def layers():
        yield np.dstack((read('albedo'), read('roughness')))
        height = read('displacement')
        if height.dtype != np.uint16:
            raise ValueError('Expected unsigned 16-bit height')
        # Centre each signed component on 128, including perfectly flat water.
        signed = np.rint((height.astype(np.float32)-32768)/256)
        yield np.dstack((read('normal')[:,:,:2], np.clip(signed+128,0,255).astype('uint8'),
                         np.zeros_like(height,dtype='uint8')))

    target.parent.mkdir(parents=True,exist_ok=True)
    tmp = target.with_suffix('.tmp')
    digest = hashlib.sha256()
    with tmp.open('wb') as f:
        f.write(struct.pack('<4sIII', b'LC39',1,side,2))
        for layer in layers():
            if layer.shape != (side,side,4) or layer.dtype != np.uint8:
                raise ValueError('Expected RGBA8')
            # RGBX avoids alpha-weighted filtering of independent channels.
            image = Image.fromarray(layer, 'RGBX')
            while True:
                data = image.tobytes()
                digest.update(data)
                f.write(data)
                if image.width == 1:
                    break
                image = image.reduce(2)
        f.write(digest.digest())
    tmp.replace(target)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path('D:/KSAData'))
    parser.add_argument('--seed', type=int, default=45)
    args = parser.parse_args()
    folder = args.root/'sitegen'/'lc39a'/f'pbr-{args.seed}'
    meta = json.loads((folder/'material.json').read_bytes())
    if meta['boundsENMetres'] != [-512,-576,512,448] or meta['pixelsPerMetre'] != 4:
        raise ValueError('Unexpected plate footprint')
    pack(folder, args.root/'sitegen'/'lc39a'/'facility.esmat')

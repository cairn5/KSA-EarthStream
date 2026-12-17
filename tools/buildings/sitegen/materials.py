"""Bake a cosmetic LC-39A material set. All height values are in metres."""
import argparse
import hashlib
import json
from pathlib import Path

import numpy as np
from PIL import Image
from scipy.ndimage import gaussian_filter

if __package__:
    from .facility import SIZE, plan
else:
    from facility import SIZE, plan

SCALE = 4
LIMIT = .05
# Water, vegetation, gravel, concrete, asphalt. The relief limits are artistic.
AMPLITUDE = np.array([0, .044, .022, .004, .007], np.float32)
ROUGH = np.array([.12, .86, .79, .66, .72], np.float32)
BASE = np.array([[42,68,73], [102,119,75], [197,185,163],
                 [183,182,173], [133,134,131]], np.float32)


def classes(extract, rgb):
    size = rgb.shape[0]
    overlay = np.asarray(plan(extract, Image.new('RGB', (size, size))))
    r,g,b = rgb.transpose(2,0,1)
    ids = np.full(r.shape, 3, np.uint8)
    ids[(g > b+5) & (g > r-5)] = 1
    ids[(r > b+18) & (r > g)] = 2
    ids[(b > r+8) & (r < 90)] = 0
    # The map palette is exact. Unmapped pixels retain their inferred class.
    packed = overlay[:,:,0].astype(np.uint32)*65536 + overlay[:,:,1].astype(np.uint32)*256 + overlay[:,:,2]
    for i, colors in enumerate(((0x315963,), (0x59653f,0x455635,0x7d9957), (0xc6bba5,),
                                (0xbab6ab,0x98928a,0xc8c6bc), (0x99988e,0x746e63))):
        for color in colors:
            ids[packed == color] = i
    return ids, packed != 0x242424


def normals(z, pitch):
    south, east = np.gradient(z, pitch)
    inv = 1 / np.sqrt(1 + east*east + south*south)
    return np.stack((-east*inv, south*inv, inv), axis=-1)


def bake(rgb, ai, ids, mapped, seed):
    # Reject low-frequency brightness and high-contrast silhouettes. Never use
    # the absolute grayscale level of a roof, shadow or tree as elevation.
    residual = ai - gaussian_filter(ai, 1.5*SCALE)
    residual *= np.exp(-np.square(residual / 20))
    rng = np.random.default_rng(seed)
    grain = rng.standard_normal(ids.shape, dtype=np.float32)
    detail = gaussian_filter(grain, 1.2)*1.8 + grain*.38
    z = AMPLITUDE[ids] * np.tanh(detail + residual*.065)
    rough = np.clip(ROUGH[ids] + .04*detail + .002*residual, .05, .98)
    rough[ids == 0] = ROUGH[0]
    # Constrain mapped hardstands and works to their material palette.
    strength = np.array([.65,.24,.57,.63,.60],np.float32)[ids]*mapped
    base = BASE[ids]
    delta = rgb - base
    weight = np.maximum(strength, mapped * np.clip((np.max(abs(delta),axis=2)-58)/60,0,.96))
    color = rgb - delta*weight[:,:,None]
    color += ((detail*5 + residual*.65)*(ids != 0))[:,:,None]
    return np.clip(color,0,255).astype(np.uint8), rough, z


def render(rgb, normal, rough):
    # Overhead orthographic preview. GGX highlights and diffuse skylight.
    x,y,z = normal.transpose(2,0,1)
    nl = np.clip(-.8*x + .48*y + .36*z, 0, 1)
    nh = np.clip((nl + z) / np.sqrt(2.72), 0, 1)
    a2 = rough**4
    d = a2 / (1 + nh*nh*(a2-1))**2
    k = (rough+1)**2/8
    spec = .04*d*nl / (4*(nl*(1-k)+k)*(z*(1-k)+k))
    linear = (rgb.astype(np.float32)/255)**2.2
    lit = linear*(.28+1.8*nl[:,:,None]) + 1.8*spec[:,:,None]
    return (255*np.clip(lit,0,1)**(1/2.2)).astype(np.uint8)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path('D:/KSAData/sitegen'))
    parser.add_argument('--seed', type=int, default=45)
    args = parser.parse_args()
    folder = args.root/'lc39a'
    dest = folder/f'pbr-{args.seed}'
    dest.mkdir(exist_ok=True)
    side = SIZE*SCALE
    inputs = {}
    def read(name, mode):
        path = folder/f'{name}-{args.seed}.png'
        inputs[path.name] = hashlib.sha256(path.read_bytes()).hexdigest()
        with Image.open(path) as image:
            if image.size != (SIZE,SIZE):
                raise ValueError('Expected full facility frame')
            return np.asarray(image.convert(mode).resize((side,side),Image.Resampling.BICUBIC), np.float32)

    meta = json.loads((folder/'facility.json').read_bytes())
    raw = (folder/'map.json').read_bytes()
    if hashlib.sha256(raw).hexdigest() != meta['osmSHA256']:
        raise ValueError('Map extract changed since guide generation')
    rgb = read('facility','RGB')
    ids, mapped = classes(json.loads(raw), rgb)
    albedo, rough, height = bake(rgb,read('relief','L'),ids,mapped,args.seed)
    n = normals(height, 1/SCALE)
    n[ids == 0] = (0,0,1)  # Prevent bank slopes bleeding into water normals.
    images = dict(albedo=albedo, roughness=np.rint(255*rough).astype(np.uint8),
                  normal=np.rint(127.5*(n+1)).astype(np.uint8),
                  displacement=np.rint(height/LIMIT*32767+32768).astype(np.uint16))
    for name, pixels in images.items():
        Image.fromarray(pixels).save(dest/(name+'.png'), compress_level=2)
    lit = Image.fromarray(render(albedo,n,rough))
    lit.resize((1024,1024),Image.Resampling.LANCZOS).save(dest/'lit.png')
    lit.crop((1760,2240,2784,3264)).save(dest/'approach.png')
    meta.update(inputs=inputs, pixelsPerMetre=SCALE, launchPixel=[v*SCALE for v in meta['launchPixel']],
                albedo='sRGB', normal='linear tangent XYZ, +X east, +Y north, +Z up',
                roughness='linear perceptual roughness', metallic=0, seed=args.seed,
                displacement='cosmetic metres = (uint16 - 32768) * 0.05 / 32767')
    (dest/'material.json').write_text(json.dumps(meta,indent=2)+'\n',encoding='utf-8')
    print(dest)


if __name__ == '__main__':
    main()

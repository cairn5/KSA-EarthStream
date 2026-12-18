import hashlib
import struct
import zlib

import numpy as np
from PIL import Image

from .bc7 import decode, encode
from .pack import FLAT, HEADER, block, kept, mips, pack
from .plants import density, write


def test_pack_layout_place_and_coverage(tmp_path):
    for name, color in [('albedo', (30, 40, 50)), ('normal', (128, 128, 255))]:
        Image.new('RGB', (4, 4), color).save(tmp_path/(name+'.png'))
    Image.new('L', (4, 4), 191).save(tmp_path/'roughness.png')
    Image.new('L', (4, 4), 77).save(tmp_path/'coverage.png')
    Image.fromarray(np.full((4, 4), 32768, np.uint16)).save(tmp_path/'displacement.png')
    target = tmp_path/'site.esmat'
    pack(tmp_path, target, dict(lat=28.5, lon=-80.5), (-512, -576, 512, 448), 4)
    data = target.read_bytes()
    assert struct.unpack_from('<4sIIIdd4f', data) == (b'ESMT', 3, 4, 2, 28.5, -80.5, -512, -576, 512, 448)
    payload = data[HEADER:-32]
    assert len(payload) == 2*3*16                           # a block each for 4, 2 and 1 texels
    for i, colour in enumerate([(30, 40, 50, 191), (128, 128, 128, 77)]):
        for mip, side in enumerate((4, 2, 1)):
            texels = decode(payload[(i*3+mip)*16:][:16], side, side)
            assert texels.shape == (side, side, 4) and np.abs(texels.astype(int)-colour).max() <= 1
    assert hashlib.sha256(payload).digest() == data[-32:]


def test_outside_the_coverage_is_one_block(tmp_path):
    side = 128
    y, x = np.mgrid[0:side, 0:side]
    rng = np.random.default_rng(1)
    Image.fromarray(rng.integers(0, 255, (side, side, 3), np.uint8)).save(tmp_path/'albedo.png')
    Image.fromarray(rng.integers(0, 255, (side, side, 3), np.uint8)).save(tmp_path/'normal.png')
    Image.fromarray(rng.integers(0, 255, (side, side), np.uint8)).save(tmp_path/'roughness.png')
    Image.fromarray(rng.integers(0, 65535, (side, side), np.uint16)).save(tmp_path/'displacement.png')
    coverage = np.where((x < 20) & (y < 12), 200, 0).astype(np.uint8)
    Image.fromarray(coverage).save(tmp_path/'coverage.png')
    target = tmp_path/'site.esmat'
    pack(tmp_path, target, dict(lat=0, lon=0), (-64, -64, 64, 64), side)
    whole = tmp_path/'whole.esmat'
    pack(tmp_path, whole, dict(lat=0, lon=0), (-64, -64, 64, 64), side, keep=10**6)
    a, b = target.read_bytes()[HEADER:-32], whole.read_bytes()[HEADER:-32]
    assert len(a) == len(b)
    blocks = lambda data: np.frombuffer(data, np.uint8).reshape(-1, 16)
    a, b = blocks(a), blocks(b)
    relief = np.dstack([np.zeros((side, side, 3), np.uint8), coverage])
    masks = np.concatenate([m.ravel() for m in (kept(i[:, :, 3]) for i in mips(relief))])
    assert masks[:(side//4)**2].reshape(side//4, side//4)[:7, :9].all()   # the covered 5 x 3 blocks and 4 round them
    assert not masks[:(side//4)**2].reshape(side//4, side//4)[8:, :].any()
    masks = np.concatenate([masks, masks])
    assert (a[masks] == b[masks]).all()                     # kept blocks as they were
    flat = np.frombuffer(block(FLAT), np.uint8)
    assert (a[~masks][-1] == flat).all() and len(set(map(bytes, a[~masks]))) == 2
    assert np.abs(decode(flat.tobytes(), 4, 4).astype(int)-FLAT).max() <= 1


def test_blocks_keep_the_picture():
    y, x = np.mgrid[0:64, 0:64]
    ramp = np.dstack([x*3, 60+y*2, 200-x*2, np.full_like(x, 180)]).astype(np.uint8)
    edge = np.where((x+y < 60)[..., None], (204, 200, 185, 170), (88, 103, 90, 220)).astype(np.uint8)
    for picture in (ramp, edge):
        back = decode(encode(picture), 64, 64).astype(int)
        assert np.abs(back-picture).max() <= 6 and np.abs(back-picture).mean() < 1.5


def test_plants(tmp_path):
    assert np.allclose(density(np.array([0, 1, 3, 10, 30])), [0, 0, .6, 1, 1])
    data = np.arange(12, dtype=np.uint8).reshape(2, 3, 2)
    write(tmp_path/'p', 3, 70, 80, data)
    raw = (tmp_path/'p').read_bytes()
    assert raw[:4] == b'ESCM' and struct.unpack_from('<8I', raw, 4) == (1, 3, 13, 70, 80, 3, 2, 2)
    assert zlib.decompress(raw[36:]) == data.tobytes()

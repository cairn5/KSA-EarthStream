import hashlib
import struct
import zlib

import numpy as np
from PIL import Image

from .pack import HEADER, pack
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
    assert struct.unpack_from('<4sIIIdd4f', data) == (b'ESMT', 2, 4, 2, 28.5, -80.5, -512, -576, 512, 448)
    payload = data[HEADER:-32]
    assert payload == bytes((30, 40, 50, 191))*21 + bytes((128, 128, 128, 77))*21
    assert hashlib.sha256(payload).digest() == data[-32:]


def test_plants(tmp_path):
    assert np.allclose(density(np.array([0, 1, 3, 10, 30])), [0, 0, .6, 1, 1])
    data = np.arange(12, dtype=np.uint8).reshape(2, 3, 2)
    write(tmp_path/'p', 3, 70, 80, data)
    raw = (tmp_path/'p').read_bytes()
    assert raw[:4] == b'ESCM' and struct.unpack_from('<8I', raw, 4) == (1, 3, 13, 70, 80, 3, 2, 2)
    assert zlib.decompress(raw[36:]) == data.tobytes()

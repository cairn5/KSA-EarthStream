import hashlib
import struct

import numpy as np
from PIL import Image

from .pack import pack


def test_facility_pack_mip_layout_and_zero_height(tmp_path):
    for name, color in [('albedo',(30,40,50)), ('normal',(128,128,255))]:
        Image.new('RGB',(4,4),color).save(tmp_path/(name+'.png'))
    Image.new('L',(4,4),191).save(tmp_path/'roughness.png')
    Image.fromarray(np.full((4,4),32768,np.uint16)).save(tmp_path/'displacement.png')
    target = tmp_path/'test.esmat'
    pack(tmp_path, target, 4)
    data = target.read_bytes()
    assert struct.unpack('<4sIII',data[:16]) == (b'LC39',1,4,2)
    assert data[16:-32] == bytes((30,40,50,191))*21 + bytes((128,128,128,0))*21
    assert hashlib.sha256(data[16:-32]).digest() == data[-32:]

"""ESPK pack writer/reader round trip and format details."""
import struct

import numpy as np
import pytest

from esbaker import pack
from esbaker.pages import page_key


def _page(seed):
    rng = np.random.default_rng(seed)
    a = rng.integers(0, 256, (256, 256, 4), dtype=np.uint8)
    a[:40] = 7  # some compressible structure
    return a


def test_encode_decode_and_constant():
    p = _page(1)
    blob, flags = pack.encode_page(p)
    assert flags == 0
    assert np.array_equal(pack.decode_page(blob, flags), p)
    c = np.zeros((256, 256, 4), np.uint8)
    c[..., 3] = 255
    blob, flags = pack.encode_page(c)
    assert flags == pack.FLAG_CONSTANT and blob == bytes([0, 0, 0, 255])
    assert np.array_equal(pack.decode_page(blob, flags), c)


def test_pack_round_trip(tmp_path):
    pages = {page_key(3, 17, x, y): _page(x * 31 + y) for x, y in [(5, 9), (4, 9), (5, 2), (100, 3)]}
    const = np.full((256, 256, 4), 9, np.uint8)
    pages[page_key(3, 17, 0, 0)] = const
    blobs = {k: pack.encode_page(v) for k, v in pages.items()}
    path = str(tmp_path / "f3" / "L17.pack")
    size = pack.write_pack(path, [(k, len(b), f) for k, (b, f) in blobs.items()], lambda k: blobs[k])

    raw = open(path, "rb").read()
    assert len(raw) == size
    magic, version, count, reserved = struct.unpack_from("<4sIII", raw, 0)
    assert (magic, version, count, reserved) == (b"ESPK", 1, 5, 0)
    keys = [struct.unpack_from("<QQII", raw, 16 + 24 * i)[0] for i in range(count)]
    assert keys == sorted(pages)
    # First blob starts right after the index.
    assert struct.unpack_from("<QQII", raw, 16)[1] == 16 + 24 * count

    with pack.PackReader(path) as r:
        assert r.keys() == sorted(pages)
        for k, v in pages.items():
            assert np.array_equal(r.page(k), v)
        assert r.by_key[page_key(3, 17, 0, 0)].flags == pack.FLAG_CONSTANT


def test_rejects_bad_input(tmp_path):
    with pytest.raises(ValueError):
        pack.encode_page(np.zeros((256, 256, 3), np.uint8))
    path = str(tmp_path / "bad.pack")
    open(path, "wb").write(b"NOPE" + bytes(12))
    with pytest.raises(ValueError):
        pack.PackReader(path)

"""The canopy tile index generator (on-demand vegetation): quadkeys, the bitmap and the checked-in .g.cs."""
import base64
import os
import re

import pytest

import canopy_tiles


def test_quadkey_to_xy_matches_the_launch_sites():
    # Tiles found in tiles.geojson for LC-39A, SLC-4E and Starbase (zoom 9, x east, y south).
    assert canopy_tiles.quadkey_to_xy("032021303") == (141, 213)
    assert canopy_tiles.quadkey_to_xy("023012122") == (84, 203)
    assert canopy_tiles.quadkey_to_xy("000000000") == (0, 0)
    assert canopy_tiles.quadkey_to_xy("333333333") == (511, 511)
    assert canopy_tiles.quadkey_to_xy("100000000") == (256, 0)
    assert canopy_tiles.quadkey_to_xy("200000000") == (0, 256)


def test_bitmap_sets_one_bit_per_tile():
    bits = canopy_tiles.bitmap(["032021303", "000000000", "333333333"])
    assert len(bits) == 512 * 512 // 8
    assert sum(bin(b).count("1") for b in bits) == 3
    i = 213 * 512 + 141
    assert bits[i >> 3] & (1 << (i & 7))
    assert bits[0] & 1 and bits[-1] & 0x80


@pytest.mark.parametrize("bad", ["03202130", "0320213034", "03202130x"])
def test_bitmap_refuses_bad_quadkeys(bad):
    with pytest.raises(ValueError):
        canopy_tiles.bitmap([bad])


def test_checked_in_index_decodes():
    if not os.path.exists(canopy_tiles.OUT):
        pytest.skip("no generated index")
    text = open(canopy_tiles.OUT, encoding="utf-8").read()
    count = int(re.search(r"TileCount = (\d+);", text).group(1))
    b64 = "".join(re.findall(r'"([A-Za-z0-9+/=]+)"', text))
    bits = base64.b64decode(b64)
    assert len(bits) == 512 * 512 // 8
    assert sum(bin(b).count("1") for b in bits) == count == 56145
    for x, y in [(141, 213), (84, 203)]:
        i = y * 512 + x
        assert bits[i >> 3] & (1 << (i & 7))
    rendered = canopy_tiles.render(bits, count)
    assert rendered == text.replace("\r\n", "\n")

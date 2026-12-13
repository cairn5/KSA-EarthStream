"""format.md section 1 and 2: the test vector, round trips and page keys."""
import numpy as np
import pytest

from esbaker import cubemap
from esbaker.pages import (GUTTER, PAYLOAD, Page, page_for_latlon, page_key, split_key,
                           texel_centre_uv, texel_index_of_uv, texel_size_at_centre_m)

OLM_A = (25.9967, -97.1544)


def test_format_test_vector():
    face, u, v = cubemap.latlon_to_face_uv(*OLM_A)
    assert int(face) == 3
    assert u == pytest.approx(0.437, abs=5e-4)
    assert v == pytest.approx(0.254, abs=5e-4)


def test_round_trip_10k_random_directions():
    rng = np.random.default_rng(1234)
    d = rng.normal(size=(10_000, 3))
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    f, u, v = cubemap.dir_to_face_uv(d)
    assert np.all((u >= 0) & (u <= 1) & (v >= 0) & (v <= 1))
    back = cubemap.face_uv_to_dir(f, u, v)
    back /= np.linalg.norm(back, axis=1, keepdims=True)
    assert cubemap.angle_between(d, back).max() < 1e-12


def test_round_trip_latlon():
    rng = np.random.default_rng(7)
    lat = np.degrees(np.arcsin(rng.uniform(-1, 1, 10_000)))
    lon = rng.uniform(-180, 180, 10_000)
    la, lo = cubemap.face_uv_to_latlon(*cubemap.latlon_to_face_uv(lat, lon))
    assert np.abs(la - lat).max() < 1e-9
    dlon = (lo - lon + 180) % 360 - 180
    assert np.abs(dlon * np.cos(np.radians(lat))).max() < 1e-9


def test_face_centres_and_tie_order():
    axes = np.array([[1, 0, 0], [-1, 0, 0], [0, 1, 0], [0, -1, 0], [0, 0, 1], [0, 0, -1.0]])
    f, u, v = cubemap.dir_to_face_uv(axes)
    assert f.tolist() == [0, 1, 2, 3, 4, 5]
    assert np.allclose(u, 0.5) and np.allclose(v, 0.5)
    # Ties go to X before Y before Z, as in the game's >= chain.
    f, _, _ = cubemap.dir_to_face_uv(np.array([[1, 1, 1], [0, -1, 1], [-1, 1, 0.0]]))
    assert f.tolist() == [0, 3, 1]


def test_face_axis_signs_match_game():
    """Spot-check each face's (u, v) axis directions against the game's formulas."""
    eps = 0.1
    cases = {  # face: (dir with +u nudge, dir with +v nudge) relative to the face centre
        0: ([1, 0, -eps], [1, -eps, 0]),
        1: ([-1, 0, eps], [-1, -eps, 0]),
        2: ([eps, 1, 0], [0, 1, eps]),
        3: ([eps, -1, 0], [0, -1, -eps]),
        4: ([eps, 0, 1], [0, -eps, 1]),
        5: ([-eps, 0, -1], [0, -eps, -1]),
    }
    for face, (du, dv) in cases.items():
        f, u, v = cubemap.dir_to_face_uv(np.array([du, dv], float))
        assert f.tolist() == [face, face]
        assert u[0] > 0.5 and v[0] == pytest.approx(0.5)
        assert v[1] > 0.5 and u[1] == pytest.approx(0.5)


def test_extended_plane_reaches_neighbour_face():
    # u slightly beyond 1 on face 3 is a direction on another face, continuous with the edge.
    d = cubemap.face_uv_to_dir(3, 1.02, 0.5)
    f, _, _ = cubemap.dir_to_face_uv(d)
    assert int(f) != 3


def test_page_key_layout():
    assert page_key(3, 17, 5, 9) == (3 << 61) | (17 << 56) | (9 << 28) | 5
    for args in [(0, 0, 0, 0), (5, 27, (1 << 27) - 1, 12345), (3, 18, 114000, 66000)]:
        f, L, x, y = args
        assert split_key(page_key(f, L, x, y)) == (f, L, y, x)
    with pytest.raises(ValueError):
        page_key(6, 1, 0, 0)
    with pytest.raises(ValueError):
        page_key(0, 3, 8, 0)


def test_texel_centres_follow_format():
    p = Page(3, 11, 894, 520)
    uu, vv = texel_centre_uv(p)
    n = 1 << 11
    for c in (0, 7, 8, 100, 247, 255):
        i = c - GUTTER
        assert uu[0, c] == pytest.approx((p.x + (i + 0.5) / PAYLOAD) / n, abs=1e-15)
        assert vv[c, 0] == pytest.approx((p.y + (i + 0.5) / PAYLOAD) / n, abs=1e-15)
    col, row = texel_index_of_uv(p, uu, vv)
    assert np.allclose(col, np.arange(256)[None, :]) and np.allclose(row, np.arange(256)[:, None])


def test_page_for_starbase_and_texel_size():
    p = page_for_latlon(17, *OLM_A)
    assert p.face == 3
    assert texel_size_at_centre_m(10) == pytest.approx(2 * 6_371_000 / (240 * 1024))
    assert texel_size_at_centre_m(17) == pytest.approx(0.405, abs=1e-3)

"""Cube-face addressing from docs/format.md section 1-2 (vectorised with numpy).

The face/uv mapping mirrors the game's DirectionToCubemap (KSAsource.cs:16419-16460):
the dominant axis picks the face, ties resolve X before Y before Z, and the two remaining
components are divided by the dominant magnitude with the game's sign choices.
"""

import numpy as np

EARTH_R = 6371000.0          # Earth MeanRadius in Astronomicals.xml (6371 km)
PAGE = 256                   # page image size in texels
GUTTER = 8
PAYLOAD = PAGE - 2 * GUTTER  # 240


def lonlat_to_dir(lon, lat):
    """CCF unit direction (x, y, z) for geodetic lat/lon in degrees (sphere, no correction)."""
    lam = np.radians(lon)
    phi = np.radians(lat)
    c = np.cos(phi)
    return c * np.cos(lam), c * np.sin(lam), np.sin(phi)


def dir_to_lonlat(x, y, z):
    return np.degrees(np.arctan2(y, x)), np.degrees(np.arctan2(z, np.hypot(x, y)))


def dir_to_face_uv(x, y, z):
    """Return (face, u, v) arrays exactly as the game's DirectionToCubemap."""
    x, y, z = np.broadcast_arrays(np.asarray(x, float), np.asarray(y, float), np.asarray(z, float))
    ax, ay, az = np.abs(x), np.abs(y), np.abs(z)
    use_x = (ax >= ay) & (ax >= az)
    use_y = ~use_x & (ay >= ax) & (ay >= az)
    use_z = ~use_x & ~use_y

    face = np.select(
        [use_x & (x > 0), use_x, use_y & (y > 0), use_y, use_z & (z > 0)],
        [0, 1, 2, 3, 4], default=5).astype(np.int64)

    with np.errstate(divide="ignore", invalid="ignore"):
        # Numerators per face, as in the C#: (a, b) / |dominant|.
        a = np.select([face == 0, face == 1, face == 2, face == 3, face == 4], [-z, z, x, x, x], default=-x)
        b = np.select([face == 0, face == 1, face == 2, face == 3, face == 4], [-y, -y, z, -z, -y], default=-y)
        m = np.select([use_x, use_y], [ax, ay], default=az)
        u = a / m * 0.5 + 0.5
        v = b / m * 0.5 + 0.5
    return face, u, v


def face_uv_to_dir(face, u, v):
    """Inverse of dir_to_face_uv (unit vector). Used by tests and the page-grid overlay."""
    face = np.asarray(face)
    a = 2 * np.asarray(u, float) - 1
    b = 2 * np.asarray(v, float) - 1
    one = np.ones_like(a)
    x = np.select([face == 0, face == 1, face == 2, face == 3, face == 4], [one, -one, a, a, a], default=-a)
    y = np.select([face == 0, face == 1, face == 2, face == 3, face == 4], [-b, -b, one, -one, -b], default=-b)
    z = np.select([face == 0, face == 1, face == 2, face == 3, face == 4], [-a, a, b, -b, one], default=-one)
    n = np.sqrt(x * x + y * y + z * z)
    return x / n, y / n, z / n


def page_key(face, level, y, x):
    """uint64 key face<<61 | L<<56 | y<<28 | x (format.md section 2)."""
    face = np.asarray(face, np.uint64)
    level = np.asarray(level, np.uint64)
    return (face << np.uint64(61)) | (level << np.uint64(56)) | (np.asarray(y, np.uint64) << np.uint64(28)) \
        | np.asarray(x, np.uint64)


def split_key(key):
    key = int(key)
    return key >> 61, (key >> 56) & 0x1F, (key >> 28) & 0x0FFFFFFF, key & 0x0FFFFFFF


def page_coords(u, v, level):
    """Page indices and continuous texel coordinates inside the 256x256 page image.

    The returned col/row are in image pixel units where an integer value is a texel centre,
    so bilinear sampling uses floor() and the fraction. The gutter keeps both taps inside
    the page for every u, v that belongs to it.
    """
    n = float(1 << int(level))
    su = np.asarray(u) * n
    sv = np.asarray(v) * n
    px = np.clip(np.floor(su), 0, n - 1).astype(np.int64)
    py = np.clip(np.floor(sv), 0, n - 1).astype(np.int64)
    col = (su - px) * PAYLOAD + GUTTER - 0.5
    row = (sv - py) * PAYLOAD + GUTTER - 0.5
    return px, py, col, row


def texel_size_m(level):
    """Texel size at face centre (format.md): 2R / (240 * 2^L)."""
    return 2 * EARTH_R / (PAYLOAD * (1 << int(level)))


def level_for_resolution(metres_per_pixel, min_level, max_level):
    """Coarsest level whose face-centre texel is no larger than the wanted pixel size."""
    want = np.log2(2 * EARTH_R / (PAYLOAD * max(metres_per_pixel, 1e-6)))
    return int(np.clip(np.ceil(want), min_level, max_level))

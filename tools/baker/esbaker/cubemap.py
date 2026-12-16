"""Cube-face addressing, exactly as docs/format.md section 1.

The face/uv mapping mirrors the game's `DirectionToCubemap` (KSAsource.cs:16419-16460,
SamplingFunctions.glsl:195-230): pick the dominant axis with `>=` ties in X, Y, Z order,
divide the two other components by it (gnomonic projection) and remap [-1, 1] to [0, 1].

Everything is vectorised over numpy arrays and done in float64.
"""
from __future__ import annotations

import numpy as np

# Face -> (sign of the dominant axis, dominant axis index). Kept for documentation and tests.
FACE_AXES = {0: (+1, 0), 1: (-1, 0), 2: (+1, 1), 3: (-1, 1), 4: (+1, 2), 5: (-1, 2)}


def latlon_to_dir(lat_deg, lon_deg):
    """Geodetic lat/lon (degrees, east positive) -> unit CCF direction, shape (..., 3).

    KSA treats Earth as a sphere and indexes its maps with WGS84 lat/lon directly,
    so there is deliberately no geocentric-latitude correction here.
    """
    lat = np.radians(np.asarray(lat_deg, dtype=np.float64))
    lon = np.radians(np.asarray(lon_deg, dtype=np.float64))
    c = np.cos(lat)
    return np.stack([c * np.cos(lon), c * np.sin(lon), np.sin(lat)], axis=-1)


def dir_to_latlon(d):
    """CCF direction (need not be normalised), shape (..., 3) -> (lat_deg, lon_deg)."""
    d = np.asarray(d, dtype=np.float64)
    x, y, z = d[..., 0], d[..., 1], d[..., 2]
    lat = np.degrees(np.arctan2(z, np.hypot(x, y)))
    lon = np.degrees(np.arctan2(y, x))
    return lat, lon


def dir_to_face_uv(d):
    """Direction(s) -> (face int array, u, v). Bit-for-bit the game's branch structure."""
    d = np.asarray(d, dtype=np.float64)
    x, y, z = d[..., 0], d[..., 1], d[..., 2]
    ax, ay, az = np.abs(x), np.abs(y), np.abs(z)

    x_major = (ax >= ay) & (ax >= az)
    y_major = ~x_major & (ay >= ax) & (ay >= az)
    z_major = ~x_major & ~y_major

    face = np.empty(x.shape, dtype=np.int64)
    s = np.empty(x.shape, dtype=np.float64)
    t = np.empty(x.shape, dtype=np.float64)

    # Each branch: (mask, face, s-numerator, t-numerator, divisor) exactly as in the game.
    with np.errstate(divide="ignore", invalid="ignore"):
        branches = (
            (x_major & (x > 0), 0, -z, -y, ax),
            (x_major & ~(x > 0), 1, z, -y, ax),
            (y_major & (y > 0), 2, x, z, ay),
            (y_major & ~(y > 0), 3, x, -z, ay),
            (z_major & (z > 0), 4, x, -y, az),
            (z_major & ~(z > 0), 5, -x, -y, az),
        )
        for mask, f, sn, tn, div in branches:
            face[mask] = f
            s[mask] = sn[mask] / div[mask]
            t[mask] = tn[mask] / div[mask]
    return face, s * 0.5 + 0.5, t * 0.5 + 0.5


def face_uv_to_dir(face, u, v):
    """Inverse of dir_to_face_uv on a face plane: (face, u, v) -> unnormalised direction.

    u, v may lie outside [0, 1]; the result is then the direction through the extended
    face plane, which lands on the neighbouring face. Page gutters rely on this.
    """
    face = np.asarray(face)
    s = 2.0 * np.asarray(u, dtype=np.float64) - 1.0
    t = 2.0 * np.asarray(v, dtype=np.float64) - 1.0
    face, s, t = np.broadcast_arrays(face, s, t)
    one = np.ones_like(s)
    # Solve each branch of dir_to_face_uv for the direction with |dominant| = 1.
    candidates = [
        np.stack([one, -t, -s], -1),    # 0 +X: s = -z, t = -y
        np.stack([-one, -t, s], -1),    # 1 -X: s =  z, t = -y
        np.stack([s, one, t], -1),      # 2 +Y: s =  x, t =  z
        np.stack([s, -one, -t], -1),    # 3 -Y: s =  x, t = -z
        np.stack([s, -t, one], -1),     # 4 +Z: s =  x, t = -y
        np.stack([-s, -t, -one], -1),   # 5 -Z: s = -x, t = -y
    ]
    out = np.zeros(s.shape + (3,), dtype=np.float64)
    for f, c in enumerate(candidates):
        m = face == f
        out[m] = c[m]
    return out


def latlon_to_face_uv(lat_deg, lon_deg):
    return dir_to_face_uv(latlon_to_dir(lat_deg, lon_deg))


def face_uv_to_latlon(face, u, v):
    return dir_to_latlon(face_uv_to_dir(face, u, v))


def angle_between(a, b):
    """Numerically robust angle (radians) between direction arrays (..., 3)."""
    a = np.asarray(a, dtype=np.float64)
    b = np.asarray(b, dtype=np.float64)
    cross = np.linalg.norm(np.cross(a, b), axis=-1)
    dot = np.sum(a * b, axis=-1)
    return np.arctan2(cross, dot)

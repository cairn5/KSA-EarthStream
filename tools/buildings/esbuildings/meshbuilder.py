"""Triangle soup accumulator that enforces outward-facing CCW winding.

Geometry is built in map coordinates (east, north, height), a right-handed frame
(east x north = up). The game's frame (+X up, +Y east, +Z north) is a cyclic
permutation of it, so winding is preserved by the final axis swap in `to_ksa`.
"""

from __future__ import annotations

import numpy as np


class MeshBuilder:
    def __init__(self):
        self._pos: list[np.ndarray] = []
        self._nrm: list[np.ndarray] = []
        self._uv: list[np.ndarray] = []
        self._idx: list[np.ndarray] = []
        self._count = 0
        self.flipped = 0   # triangles whose winding had to be reversed (diagnostic)

    @property
    def vertex_count(self) -> int:
        return self._count

    @property
    def triangle_count(self) -> int:
        return sum(len(i) for i in self._idx) // 3

    def add(self, pos, nrm, uv, tris, facing=None):
        """Append vertices (N x 3 east/north/height), normals, UVs and triangles (M x 3 local indices).

        `facing` is the direction the surface should face, either one vector or one per
        triangle; triangles whose geometric normal points the other way are flipped. When
        it is None the supplied vertex normals decide.
        """
        pos = np.asarray(pos, dtype=np.float64).reshape(-1, 3)
        nrm = np.asarray(nrm, dtype=np.float64).reshape(-1, 3)
        uv = np.asarray(uv, dtype=np.float64).reshape(-1, 2)
        tris = np.asarray(tris, dtype=np.int64).reshape(-1, 3)
        if len(tris) == 0:
            return
        a, b, c = pos[tris[:, 0]], pos[tris[:, 1]], pos[tris[:, 2]]
        geo = np.cross(b - a, c - a)
        area2 = np.linalg.norm(geo, axis=1)
        keep = area2 > 1e-9
        tris, geo = tris[keep], geo[keep]
        if len(tris) == 0:
            return
        if facing is None:
            want = nrm[tris].sum(axis=1)
        else:
            want = np.broadcast_to(np.asarray(facing, dtype=np.float64), geo.shape)
        flip = np.einsum("ij,ij->i", geo, want) < 0
        if flip.any():
            tris = tris.copy()
            tris[flip] = tris[flip][:, [0, 2, 1]]
            self.flipped += int(flip.sum())
        norms = np.linalg.norm(nrm, axis=1, keepdims=True)
        nrm = np.where(norms > 0, nrm / np.maximum(norms, 1e-12), np.array([0.0, 0.0, 1.0]))
        self._pos.append(pos)
        self._nrm.append(nrm)
        self._uv.append(uv)
        self._idx.append(tris + self._count)
        self._count += len(pos)

    def arrays(self):
        if not self._pos:
            return (np.zeros((0, 3)), np.zeros((0, 3)), np.zeros((0, 2)), np.zeros((0, 3), dtype=np.int64))
        return (np.concatenate(self._pos), np.concatenate(self._nrm),
                np.concatenate(self._uv), np.concatenate(self._idx))

    def extend(self, other: "MeshBuilder"):
        p, n, u, t = other.arrays()
        if len(t):
            # Already wound correctly; pass the vertex normals so nothing flips.
            self._pos.append(p)
            self._nrm.append(n)
            self._uv.append(u)
            self._idx.append(t + self._count)
            self._count += len(p)


def to_ksa(pos_enh: np.ndarray, nrm_enh: np.ndarray, x_offset: np.ndarray | float = 0.0):
    """Map (east, north, height) to the game's (+X up, +Y east, +Z north).

    `x_offset` is added to the up axis (per vertex), e.g. the drop of the sphere below
    the tile's tangent plane.
    """
    p = np.empty_like(pos_enh)
    p[:, 0] = pos_enh[:, 2] + x_offset
    p[:, 1] = pos_enh[:, 0]
    p[:, 2] = pos_enh[:, 1]
    n = np.empty_like(nrm_enh)
    n[:, 0] = nrm_enh[:, 2]
    n[:, 1] = nrm_enh[:, 0]
    n[:, 2] = nrm_enh[:, 1]
    return p, n

"""Checks on a finished tile mesh, read back from its glb."""

from __future__ import annotations

import numpy as np

from . import uvlayout as uvl


def triangle_bands(uv: np.ndarray, tris: np.ndarray, tol: float = 1e-4) -> np.ndarray:
    """Index of the band each triangle's V range fits in, or -1 if it straddles bands."""
    v = uv[tris, 1]
    lo, hi = v.min(axis=1), v.max(axis=1)
    out = np.full(len(tris), -1)
    for k, b in enumerate(uvl.ALL_BANDS):
        inside = (lo >= b.v0 - tol) & (hi <= b.v1 + tol) & (out < 0)
        out[inside] = k
    return out


def validate_mesh(pos: np.ndarray, nrm: np.ndarray, uv: np.ndarray, tris: np.ndarray) -> dict:
    """Index range, unit normals, winding vs normals, UVs within one band per triangle."""
    problems: list[str] = []
    if len(tris) == 0:
        return {"vertices": int(len(pos)), "triangles": 0, "problems": ["empty mesh"]}
    if tris.max() >= len(pos) or tris.min() < 0:
        problems.append("triangle index out of range")
    if not (np.isfinite(pos).all() and np.isfinite(nrm).all() and np.isfinite(uv).all()):
        problems.append("non-finite vertex data")
    ln = np.linalg.norm(nrm, axis=1)
    bad_n = int((np.abs(ln - 1.0) > 1e-3).sum())
    if bad_n:
        problems.append(f"{bad_n} non-unit normals")
    a, b, c = pos[tris[:, 0]], pos[tris[:, 1]], pos[tris[:, 2]]
    face = np.cross(b - a, c - a)
    vn = nrm[tris].sum(axis=1)
    dots = np.einsum("ij,ij->i", face, vn)
    back = int((dots < 0).sum())
    if back:
        problems.append(f"{back} triangles wound against their normals")
    straddle = int((triangle_bands(uv, tris) < 0).sum())
    if straddle:
        problems.append(f"{straddle} triangles straddle UV bands")
    return {"vertices": int(len(pos)), "triangles": int(len(tris)), "backfacing": back,
            "uvStraddle": straddle, "problems": problems}

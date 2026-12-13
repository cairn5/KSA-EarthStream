"""Planar segmentation of roof points.

1. Normals and surface variation from a k-nearest-neighbour PCA.
2. Region growing from the flattest seeds. A neighbour joins when its normal is within
   `angle_deg` of the region's *plane* normal (not its neighbour's, so a curved roof
   breaks into facets instead of chaining) and it lies within `dist_m` of the plane.
   The plane is refitted whenever the region has grown by half since the last fit.
3. Small regions are dropped; adjacent regions that are coplanar (normal angle and
   mutual offsets below thresholds) are merged and refitted.
4. Unassigned points close to a plane, next to its region, are absorbed.
"""

from __future__ import annotations

from collections import deque
from dataclasses import dataclass, field

import numpy as np
from scipy.spatial import cKDTree


@dataclass
class Plane:
    n: np.ndarray          # unit normal, n[2] >= 0
    d: float               # n . p + d = 0
    idx: np.ndarray        # member point indices
    rmse: float = 0.0
    meta: dict = field(default_factory=dict)

    def z_at(self, x, y):
        # n0 x + n1 y + n2 z + d = 0
        return -(self.n[0] * np.asarray(x) + self.n[1] * np.asarray(y) + self.d) / self.n[2]

    @property
    def slope_deg(self) -> float:
        return float(np.degrees(np.arccos(np.clip(abs(self.n[2]), 0, 1))))

    @property
    def aspect_deg(self) -> float:
        """Downslope direction, degrees clockwise from grid north."""
        return float(np.degrees(np.arctan2(self.n[0], self.n[1])) % 360.0)

    def abc(self):
        """z = a x + b y + c."""
        return -self.n[0] / self.n[2], -self.n[1] / self.n[2], -self.d / self.n[2]


def fit_plane(p: np.ndarray):
    c = p.mean(axis=0)
    q = p - c
    w, v = np.linalg.eigh(q.T @ q)
    n = v[:, 0]
    if n[2] < 0:
        n = -n
    d = -float(n @ c)
    r = q @ n
    return n, d, float(np.sqrt(np.mean(r * r)))


def fit_plane_robust(p: np.ndarray, iters: int = 4, k: float = 2.5):
    n, d, rm = fit_plane(p)
    keep = np.ones(len(p), bool)
    for _ in range(iters):
        r = np.abs(p @ n + d)
        s = max(1.4826 * np.median(r), 0.02)
        new = r < k * s
        if new.sum() < 3 or (new == keep).all():
            break
        keep = new
        n, d, rm = fit_plane(p[keep])
    return n, d, rm, keep


def normals_pca(xyz: np.ndarray, k: int = 12):
    k = min(k, len(xyz))
    tree = cKDTree(xyz)
    _, nb = tree.query(xyz, k)
    q = xyz[nb] - xyz[nb].mean(axis=1, keepdims=True)
    cov = np.einsum("nki,nkj->nij", q, q) / k
    w, v = np.linalg.eigh(cov)
    nrm = v[:, :, 0]
    nrm[nrm[:, 2] < 0] *= -1
    var = w[:, 0] / np.maximum(w.sum(axis=1), 1e-12)
    return nrm, var, nb, tree


def voxel_downsample(xyz: np.ndarray, size: float) -> np.ndarray:
    """Indices of one point per 3D voxel (the first one met)."""
    if size <= 0 or len(xyz) == 0:
        return np.arange(len(xyz))
    key = np.floor(xyz / size).astype(np.int64)
    key -= key.min(axis=0)
    flat = (key[:, 0] * (key[:, 1].max() + 1) + key[:, 1]) * (key[:, 2].max() + 1) + key[:, 2]
    _, first = np.unique(flat, return_index=True)
    return np.sort(first)


def region_grow(xyz, nrm, var, nb, angle_deg=12.0, dist_m=0.15, min_pts=12, max_var=0.08):
    n = len(xyz)
    labels = np.full(n, -1, np.int64)
    cos_t = np.cos(np.radians(angle_deg))
    order = np.argsort(var)
    lab = 0
    for seed in order:
        if labels[seed] >= 0 or var[seed] > max_var:
            continue
        labels[seed] = lab
        members = [seed]
        pn = nrm[seed].copy()
        pd = -float(pn @ xyz[seed])
        last_fit = 1
        q = deque([seed])
        while q:
            i = q.popleft()
            for j in nb[i]:
                if labels[j] >= 0:
                    continue
                if abs(float(nrm[j] @ pn)) < cos_t:
                    continue
                if abs(float(xyz[j] @ pn) + pd) > dist_m:
                    continue
                labels[j] = lab
                members.append(j)
                q.append(j)
            if len(members) >= 3 and len(members) > 1.5 * last_fit:
                pn, pd, _ = fit_plane(xyz[members])
                last_fit = len(members)
        if len(members) < min_pts:
            labels[np.asarray(members)] = -2          # tried; too small
        else:
            lab += 1
    labels[labels == -2] = -1
    return labels


def _adjacent_pairs(labels, nb):
    li = labels[:, None]
    lj = labels[nb]
    m = (li >= 0) & (lj >= 0) & (li != lj)
    a = np.broadcast_to(li, lj.shape)[m]
    b = lj[m]
    pairs = {}
    for x, y in zip(np.minimum(a, b), np.maximum(a, b)):
        pairs[(int(x), int(y))] = pairs.get((int(x), int(y)), 0) + 1
    return pairs


def merge_coplanar(xyz, labels, nb, angle_deg=5.0, dist_m=0.12):
    """Union adjacent segments whose planes agree; repeats until stable."""
    while True:
        ids = [l for l in np.unique(labels) if l >= 0]
        planes = {l: fit_plane(xyz[labels == l]) for l in ids}
        pairs = _adjacent_pairs(labels, nb)
        best = None
        for (a, b), cnt in pairs.items():
            if cnt < 3:
                continue
            na, da, _ = planes[a]
            nb_, db, _ = planes[b]
            ang = np.degrees(np.arccos(np.clip(abs(float(na @ nb_)), 0, 1)))
            if ang > angle_deg:
                continue
            pa = xyz[labels == a]
            pb = xyz[labels == b]
            off = max(np.median(np.abs(pb @ na + da)), np.median(np.abs(pa @ nb_ + db)))
            if off > dist_m:
                continue
            n, d, rm = fit_plane(np.vstack([pa, pb]))
            if rm > 1.5 * dist_m:
                continue
            score = ang + 10 * off
            if best is None or score < best[0]:
                best = (score, a, b)
        if best is None:
            break
        labels[labels == best[2]] = best[1]
    # compact ids
    out = np.full_like(labels, -1)
    for k, l in enumerate([l for l in np.unique(labels) if l >= 0]):
        out[labels == l] = k
    return out


def absorb(xyz, labels, nb, dist_m=0.15, rounds=3):
    for _ in range(rounds):
        ids = [l for l in np.unique(labels) if l >= 0]
        if not ids:
            return labels
        planes = {l: fit_plane(xyz[labels == l])[:2] for l in ids}
        un = np.flatnonzero(labels < 0)
        if len(un) == 0:
            return labels
        changed = 0
        for i in un:
            cand = {int(labels[j]) for j in nb[i] if labels[j] >= 0}
            best, bd = -1, dist_m
            for l in cand:
                n, d = planes[l]
                r = abs(float(xyz[i] @ n) + d)
                if r < bd:
                    best, bd = l, r
            if best >= 0:
                labels[i] = best
                changed += 1
        if not changed:
            break
    return labels


def segment(xyz: np.ndarray, spacing: float, angle_deg=12.0, dist_m=0.15, min_area_m2=2.0, k=12):
    """Segment roof points. Returns (labels, planes) over the input points."""
    if len(xyz) < 10:
        return np.full(len(xyz), -1), []
    nrm, var, nb, _ = normals_pca(xyz, k)
    density = 1.0 / max(spacing * spacing, 1e-3)
    min_pts = int(max(8, min_area_m2 * density * 0.6))
    labels = region_grow(xyz, nrm, var, nb, angle_deg, dist_m, min_pts)
    labels = merge_coplanar(xyz, labels, nb)
    labels = absorb(xyz, labels, nb, dist_m)
    planes = []
    out = np.full(len(xyz), -1)
    for l in [l for l in np.unique(labels) if l >= 0]:
        idx = np.flatnonzero(labels == l)
        if len(idx) < min_pts:
            continue
        n, d, rm, keep = fit_plane_robust(xyz[idx])
        if abs(n[2]) < 0.34:        # steeper than ~70 deg: a wall or clutter, not roof
            continue
        out[idx] = len(planes)
        planes.append(Plane(n, d, idx, rm))
    return out, planes

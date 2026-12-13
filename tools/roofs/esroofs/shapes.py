"""Special shapes found before general roof fitting: vertical cylinders (tanks, displayed
boosters/ships), horizontal tanks, and lattice/steel structures (towers, cranes).

Vertical cylinder: a circle is fitted to the rim of the lidar top surface (per angular bin the
point farthest from the centre, algebraic circle fit, then a few Gauss-Newton steps on the
geometric distance). The top is classified from the radial profile z(r) of the top surface:
flat (constant), cone (linear in r), dome (z = c - k r^2, a paraboloid standing in for a
spherical cap) or ogive (tangent ogive nose of length L: the displayed ships); a sloped model
must beat flat by 30 % RMSE and rise at least 0.3 m. Tall slender cylinders (height > 4 R) get a
taller window for the cap (up to 5 R), so a nose cone is seen whole instead of as its tip.

Lattice: tall (> 30 m above ground) with little of the footprint covered near the top and many
returns spread through the height (light passes through steel lattice). Tagged towers/masts/
cranes over 20 m are lattice regardless. No LoD2 roof is fitted to them; reconstruct emits the
LoD1 prism at the mapped height instead, so a tile never loses a tower (KSAStarship models Tower 1,
which exclusions.json removes; Tower 2 at Pad B is not modelled there and must be generated).
"""

from __future__ import annotations

import math

import numpy as np

from .mesh import BASE, ROOF, WALL, Soup, add_oriented


def circularity(poly) -> float:
    return 4 * math.pi * poly.area / max(poly.length ** 2, 1e-9)


def principal_rect(poly):
    """Minimum rotated rectangle: centre, unit long axis, length, width."""
    r = poly.minimum_rotated_rectangle
    c = np.asarray(r.exterior.coords)[:4]
    e1, e2 = c[1] - c[0], c[2] - c[1]
    l1, l2 = np.linalg.norm(e1), np.linalg.norm(e2)
    if l1 >= l2:
        ax, L, W = e1 / max(l1, 1e-9), l1, l2
    else:
        ax, L, W = e2 / max(l2, 1e-9), l2, l1
    return c.mean(axis=0), ax, L, W


def fit_circle(xy):
    """Algebraic (Kasa) fit refined by Gauss-Newton on geometric distance."""
    x, y = xy[:, 0], xy[:, 1]
    A = np.c_[x, y, np.ones(len(x))]
    sol, *_ = np.linalg.lstsq(A, x * x + y * y, rcond=None)
    cx, cy = sol[0] / 2, sol[1] / 2
    R = math.sqrt(max(sol[2] + cx * cx + cy * cy, 1e-9))
    for _ in range(10):
        dx, dy = x - cx, y - cy
        d = np.hypot(dx, dy)
        d[d < 1e-9] = 1e-9
        r = d - R
        J = np.c_[-dx / d, -dy / d, -np.ones(len(x))]
        step, *_ = np.linalg.lstsq(J, -r, rcond=None)
        cx, cy, R = cx + step[0], cy + step[1], R + step[2]
        if np.abs(step).max() < 1e-4:
            break
    res = np.hypot(x - cx, y - cy) - R
    return cx, cy, abs(R), float(np.sqrt(np.mean(res ** 2)))


def top_surface(xyz, cell=0.5):
    """Highest point per XY cell."""
    if len(xyz) == 0:
        return xyz
    ij = np.floor((xyz[:, :2] - xyz[:, :2].min(axis=0)) / cell).astype(np.int64)
    flat = ij[:, 0] * (ij[:, 1].max() + 1) + ij[:, 1]
    order = np.lexsort((-xyz[:, 2], flat))
    _, first = np.unique(flat[order], return_index=True)
    return xyz[order[first]]


def lidar_circle(xyz, centre0, nbins=36):
    top = top_surface(xyz, 0.4)
    if len(top) < 20:
        return None
    d = top[:, :2] - centre0
    ang = np.arctan2(d[:, 1], d[:, 0])
    r = np.hypot(d[:, 0], d[:, 1])
    b = ((ang + math.pi) / (2 * math.pi) * nbins).astype(int) % nbins
    rim = []
    for k in range(nbins):
        m = np.flatnonzero(b == k)
        if len(m):
            rim.append(top[m[np.argmax(r[m])], :2])
    if len(rim) < 0.6 * nbins:
        return None
    rim = np.array(rim)
    cx, cy, R, rms = fit_circle(rim)
    return {"cx": cx, "cy": cy, "R": R, "rms": rms, "bins": len(rim)}


def ogive_rho(R, L):
    """Radius of the tangent-ogive arc for a nose of base radius R and length L."""
    return (R * R + L * L) / (2.0 * R)


def cap_z(cap, r, R, z_eave, rise):
    """Cap height at radius r (vectorised) for the cap models of top_profile."""
    r = np.clip(np.asarray(r, float), 0.0, R)
    if cap == "cone":
        return z_eave + rise * (1.0 - r / R)
    if cap == "dome":
        return z_eave + rise * (1.0 - (r / R) ** 2)
    if cap == "ogive":
        rho = ogive_rho(R, rise)
        return z_eave + np.sqrt(np.clip(rho * rho - (r - R + rho) ** 2, 0.0, None))
    return np.full(r.shape, float(z_eave))


def wall_circle(xyz, ground, centre0, R0):
    """Axis of a tall slender cylinder from its side returns: a circle fitted to the points in a
    mid-height band (the displayed ships stand a few metres off their OSM outlines). Returns the best
    acceptable fit as dict(cx, cy, R, rms, band) or None."""
    if ground is None or len(xyz) < 50:
        return None
    h = xyz[:, 2] - ground
    H = float(np.percentile(h, 99))
    best = None
    for lo, hi in ((0.3, 0.65), (0.5, 0.7), (0.4, 0.6), (0.2, 0.5)):
        m = (h > lo * H) & (h < hi * H)
        if m.sum() < 30:
            continue
        try:
            cx, cy, R, rms = fit_circle(xyz[m, :2])
        except Exception:
            continue
        if not (np.isfinite([cx, cy, R, rms]).all()):
            continue
        if rms > max(0.15, 0.03 * R) or abs(R - R0) > 0.3 * R0 + 0.5 or math.hypot(cx - centre0[0], cy - centre0[1]) > R0:
            continue
        if best is None or rms < best["rms"]:
            best = {"cx": float(cx), "cy": float(cy), "R": float(R), "rms": float(rms), "band": [lo, hi], "n": int(m.sum())}
    return best


def top_profile(xyz, cx, cy, R, ground=None):
    """Classify the cap from the radial profile. Returns dict(cap, z_eave, rise, rmse...)."""
    top = top_surface(xyz, 0.5)
    # side returns and things seen below the cap: keep the top within ~2 R of the high cap surface;
    # a tall slender cylinder (a ship on display) may carry a nose up to ~5 R long, so look further down
    window = max(1.5, 2.2 * R)
    slender = False
    if len(top) >= 8:
        zhi = np.percentile(top[:, 2], 95)
        if ground is not None and zhi - ground > 4.0 * R:
            slender = True
            window = max(window, min(5.0 * R, 0.6 * (zhi - ground)))
        top = top[top[:, 2] >= zhi - window]
    r = np.hypot(top[:, 0] - cx, top[:, 1] - cy)
    sel = r < 0.95 * R
    if sel.sum() < 8:
        return None
    r, z = r[sel], top[sel, 2]
    # flat
    zf = float(np.median(z))
    rm_flat = float(np.sqrt(np.mean((z - zf) ** 2)))
    best = ("flat", zf, 0.0, rm_flat)
    for kind, f in (("cone", r), ("dome", r * r)):
        A = np.c_[np.ones(len(r)), -f]
        (c, k), *_ = np.linalg.lstsq(A, z, rcond=None)
        if k <= 0:
            continue
        rm = float(np.sqrt(np.mean((z - (c - k * f)) ** 2)))
        rise = float(k * (R if kind == "cone" else R * R))
        if rm < 0.7 * best[3] and rise > 0.3 and rm < (rm_flat if best[0] == "flat" else best[3]):
            best = (kind, float(c), rise, rm)
    if slender:
        # tangent ogive: one parameter (the nose length); the eave follows from the median offset
        for L in np.linspace(0.5 * R, window, 48):
            h = cap_z("ogive", r, R, 0.0, L)
            ze = float(np.median(z - h))
            rm = float(np.sqrt(np.mean((z - ze - h) ** 2)))
            if rm < 0.7 * rm_flat and rm < best[3]:
                best = ("ogive", ze + L, float(L), rm)
    kind, c, rise, rm = best
    if kind == "flat":
        # robust flat top: upper-middle of the top surface (ignores handrails above, gaps below)
        c = float(np.percentile(z, 60))
        rm = float(np.sqrt(np.mean((z - c) ** 2)))
    return {"cap": kind, "z_top": c, "z_eave": c - rise, "rise": rise, "rmse_m": rm, "rmse_flat_m": rm_flat,
            "n": int(len(z)), "window_m": round(window, 2), "points": np.c_[top[sel], ]}


def lattice_score(xyz, ground, poly):
    """(is_lattice, stats). Uses vertical distribution and the footprint fill near the top."""
    if len(xyz) < 30 or ground is None:
        return False, {}
    h = xyz[:, 2] - ground
    H = float(np.percentile(h, 99))
    if H < 30:
        return False, {"height": round(H, 1)}
    near_top = h > 0.85 * H
    cell = 1.0
    ij = np.floor((xyz[near_top, :2] - np.array(poly.bounds[:2])) / cell).astype(int)
    fill = len({(a, b) for a, b in ij}) * cell * cell / max(poly.area, 1.0)
    low = float(np.mean(h < 0.5 * H))
    stats = {"height": round(H, 1), "top_fill": round(fill, 3), "below_half_fraction": round(low, 3)}
    # lattice towers and cranes stand on small footprints; a big outline with a crane in it is a building
    return bool(fill < 0.3 and low > 0.25 and poly.area < 1500), stats


# ---------------------------------------------------------------------------- meshes

def vertical_cylinder(cx, cy, R, z_found, z_eave, cap, rise, segs, rings=6) -> Soup:
    s = Soup()
    th = np.linspace(0, 2 * math.pi, segs + 1)[:-1]
    ring = np.c_[cx + R * np.cos(th), cy + R * np.sin(th)]
    radial = np.c_[np.cos(th), np.sin(th), np.zeros(segs)]
    for k in range(segs):
        j = (k + 1) % segs
        a0 = np.r_[ring[k], z_found]
        a1 = np.r_[ring[j], z_found]
        b0 = np.r_[ring[k], z_eave]
        b1 = np.r_[ring[j], z_eave]
        s0, s1 = R * th[k], R * (th[k] + 2 * math.pi / segs)
        s.add([a0, a1, b1], [radial[k], radial[j], radial[j]], WALL, [s0, s1, s1])
        s.add([a0, b1, b0], [radial[k], radial[j], radial[k]], WALL, [s0, s1, s0])
        cb = np.array([cx, cy, z_found])
        s.add([cb, a1, a0], (0, 0, -1.0), BASE)
    # cap
    if cap == "flat" or rise <= 0.05:
        c = np.array([cx, cy, z_eave])
        for k in range(segs):
            j = (k + 1) % segs
            s.add([c, np.r_[ring[k], z_eave], np.r_[ring[j], z_eave]], (0, 0, 1.0), ROOF, face=0)
        return s
    if cap == "cone":
        apex = np.array([cx, cy, z_eave + rise])
        slope = rise / R
        for k in range(segs):
            j = (k + 1) % segs
            nk = np.r_[np.cos(th[k]) * slope, np.sin(th[k]) * slope, 1.0]
            nj = np.r_[np.cos(th[j]) * slope, np.sin(th[j]) * slope, 1.0]
            na = (nk + nj) / 2
            s.add([np.r_[ring[k], z_eave], np.r_[ring[j], z_eave], apex],
                  [nk / np.linalg.norm(nk), nj / np.linalg.norm(nj), na / np.linalg.norm(na)], ROOF, face=0)
        return s
    # dome (paraboloid) and ogive: rings of a surface of revolution r(h), h = height above the eave
    if cap == "ogive":
        rho = ogive_rho(R, rise)
        nr = max(rings, 10)
        hh = rise * np.linspace(0.0, 1.0, nr + 1)
        rr = np.sqrt(np.clip(rho * rho - hh * hh, 0, None)) + R - rho
        drdh = -hh / np.maximum(np.sqrt(np.clip(rho * rho - hh * hh, 0, None)), 1e-9)
    else:
        rr = R * np.cos(np.linspace(0, math.pi / 2, rings + 1))   # denser near the rim
        hh = rise * (1 - (rr / R) ** 2)
        drdh = -1.0 / np.maximum(2 * rise * rr / (R * R), 1e-9)
    rr[0], rr[-1] = R, 0.0

    def P(i, t):
        return np.array([cx + rr[i] * math.cos(t), cy + rr[i] * math.sin(t), z_eave + hh[i]])

    def N(i, t):
        # surface of revolution: normal ~ (cos t, sin t, -dr/dh)
        n = np.array([math.cos(t), math.sin(t), -drdh[i]])
        if i == len(rr) - 1 and cap != "ogive":
            n = np.array([0.0, 0.0, 1.0])
        return n / np.linalg.norm(n)
    for i in range(len(rr) - 1):
        for k in range(segs):
            t0, t1 = th[k], th[(k + 1) % segs] if k + 1 < segs else 2 * math.pi
            if rr[i + 1] > 1e-9:
                s.add([P(i, t0), P(i, t1), P(i + 1, t1)], [N(i, t0), N(i, t1), N(i + 1, t1)], ROOF, face=0)
                s.add([P(i, t0), P(i + 1, t1), P(i + 1, t0)], [N(i, t0), N(i + 1, t1), N(i + 1, t0)], ROOF, face=0)
            else:
                tip = np.array([cx, cy, z_eave + hh[i + 1]])
                s.add([P(i, t0), P(i, t1), tip], [N(i, t0), N(i, t1), N(i + 1, 0.5 * (t0 + t1))], ROOF, face=0)
    return s


def horizontal_tank(centre, axis, L, R, z_axis, segs, head_frac=0.5) -> Soup:
    """Lying cylinder with ellipsoidal heads (depth head_frac * R); closed surface."""
    s = Soup()
    ax = np.r_[axis / np.linalg.norm(axis), 0.0]
    side = np.array([-ax[1], ax[0], 0.0])
    up = np.array([0.0, 0.0, 1.0])
    c = np.r_[centre, z_axis]
    hd = head_frac * R
    body = max(L / 2 - hd, 0.1)
    th = np.linspace(0, 2 * math.pi, segs + 1)
    dirs = [math.cos(t) * side + math.sin(t) * up for t in th]
    hr = 3
    for k in range(segs):
        d0, d1 = dirs[k], dirs[k + 1]
        a0, a1 = c - body * ax + R * d0, c - body * ax + R * d1
        b0, b1 = c + body * ax + R * d0, c + body * ax + R * d1
        s0, s1 = R * th[k], R * th[k + 1]
        part = ROOF if (d0[2] + d1[2]) > 0 else WALL      # upper half of the shell is the roof
        s.add([a0, b0, b1], [d0, d0, d1], part, [s0, s0, s1], face=0 if part == ROOF else -1)
        s.add([a0, b1, a1], [d0, d1, d1], part, [s0, s1, s1], face=0 if part == ROOF else -1)
        for sign in (1, -1):
            # ellipsoidal head: rings at phi from 0 (rim) to pi/2 (tip)
            ph = np.linspace(0, math.pi / 2, hr + 1)
            for i in range(hr):
                def P(p, d):
                    return c + sign * (body + hd * math.sin(p)) * ax + R * math.cos(p) * d

                def Nn(p, d):
                    n = sign * math.sin(p) / hd * ax + math.cos(p) / R * d
                    return n / np.linalg.norm(n)
                p0, p1 = ph[i], ph[i + 1]
                q = [P(p0, d0), P(p0, d1), P(p1, d1), P(p1, d0)]
                nq = [Nn(p0, d0), Nn(p0, d1), Nn(p1, d1), Nn(p1, d0)]
                tri = [(0, 1, 2), (0, 2, 3)] if sign > 0 else [(0, 2, 1), (0, 3, 2)]
                for t in tri:
                    pp = np.array([q[t[0]], q[t[1]], q[t[2]]])
                    if np.linalg.norm(np.cross(pp[1] - pp[0], pp[2] - pp[0])) < 1e-10:
                        continue
                    part = ROOF if pp[:, 2].mean() > z_axis + 1e-9 else WALL
                    s.add(pp, [nq[t[0]], nq[t[1]], nq[t[2]]], part, [s0, s1, s1], face=0 if part == ROOF else -1)
    return s


def saddles(centre, axis, L, R, z_axis, z_found, head_frac=0.5) -> Soup:
    """Two concrete saddles under a lying tank, from the foundation up into the shell (their tops are
    hidden inside the tank and carry the BASE part, so tiles drop them). Closed boxes."""
    s = Soup()
    ax = np.r_[axis / np.linalg.norm(axis), 0.0]
    side = np.array([-ax[1], ax[0], 0.0])
    c = np.r_[centre, 0.0]
    body = max(L / 2 - head_frac * R, 0.1)
    off = min(0.3 * L, 0.8 * body)
    t = max(0.3, min(0.06 * L, 1.0)) / 2
    w = 0.7 * R
    z_top = z_axis - 0.5 * R
    if z_top <= z_found + 0.05:
        return s
    for sign in (-1.0, 1.0):
        m = c + sign * off * ax
        q = [m - t * ax - w * side, m + t * ax - w * side, m + t * ax + w * side, m - t * ax + w * side]
        lo = [np.r_[p[:2], z_found] for p in q]
        hi = [np.r_[p[:2], z_top] for p in q]
        acc = 0.0
        for k in range(4):
            j = (k + 1) % 4
            e = q[j][:2] - q[k][:2]
            Lk = float(np.hypot(*e))
            out = np.array([e[1], -e[0], 0.0]) / max(Lk, 1e-9)
            if np.dot(out[:2], (q[k][:2] + q[j][:2]) / 2 - m[:2]) < 0:
                out = -out
            add_oriented(s, [lo[k], lo[j], hi[j]], out, WALL, s=[acc, acc + Lk, acc + Lk])
            add_oriented(s, [lo[k], hi[j], hi[k]], out, WALL, s=[acc, acc + Lk, acc])
            acc += Lk
        add_oriented(s, [lo[0], lo[1], lo[2]], (0, 0, -1.0), BASE)
        add_oriented(s, [lo[0], lo[2], lo[3]], (0, 0, -1.0), BASE)
        add_oriented(s, [hi[0], hi[1], hi[2]], (0, 0, 1.0), BASE)
        add_oriented(s, [hi[0], hi[2], hi[3]], (0, 0, 1.0), BASE)
    return s

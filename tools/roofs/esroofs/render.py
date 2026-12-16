"""Preview renders: a small numpy z-buffer rasteriser (flat-shaded triangles, an ortho-textured ground
plane by ray casting, depth-tested lidar points coloured by residual) plus top-down ortho overlays.

Residual colours (point z minus model z): red = lidar above the model (model too low / missing
detail), blue = lidar below the model (model too high), white = within +-0.3 m. Points far below
a roof are hidden by the depth test (tolerance 2 m), so blue dots mark the visible part of
'model too high'.
"""

from __future__ import annotations

import json
import math
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

from . import config
from .mesh import BASE, ROOF, WALL
from .pipeline import footprint_rings

TYPE_COLOURS = {"flat": (0.80, 0.80, 0.78), "gable": (0.85, 0.45, 0.35), "hip": (0.90, 0.65, 0.30),
                "shed": (0.55, 0.75, 0.45), "complex": (0.65, 0.50, 0.80), "cylinder": (0.55, 0.75, 0.90),
                "fallback": (0.95, 0.35, 0.65), "lattice_prism": (0.3, 0.3, 0.3)}
WALL_COLOUR = (0.72, 0.70, 0.66)


def residual_colours(r):
    r = np.asarray(r, float)
    c = np.ones((len(r), 3))
    t = np.clip((np.abs(r) - 0.3) / 1.2, 0, 1)
    up = r > 0.3
    dn = r < -0.3
    c[up] = np.c_[np.ones(up.sum()), 1 - t[up], 1 - t[up]]
    c[dn] = np.c_[1 - t[dn], 1 - 0.6 * t[dn], np.ones(dn.sum())]
    c[np.isnan(r)] = (1.0, 0.9, 0.2)
    return c


class Camera:
    def __init__(self, target, azimuth_deg, elevation_deg, distance, W, H, fov_deg=35.0):
        az, el = math.radians(azimuth_deg), math.radians(elevation_deg)
        # azimuth: direction the camera looks FROM, clockwise from north
        d = np.array([math.sin(az) * math.cos(el), math.cos(az) * math.cos(el), math.sin(el)])
        self.eye = np.asarray(target, float) + distance * d
        f = np.asarray(target, float) - self.eye
        f /= np.linalg.norm(f)
        r = np.cross(f, [0, 0, 1.0])
        r /= np.linalg.norm(r)
        u = np.cross(r, f)
        self.R = np.stack([r, u, f])
        self.W, self.H = W, H
        self.fpx = 0.5 * W / math.tan(math.radians(fov_deg) / 2)

    def project(self, p):
        q = (np.asarray(p, float) - self.eye) @ self.R.T
        z = q[..., 2]
        x = self.W / 2 + self.fpx * q[..., 0] / z
        y = self.H / 2 - self.fpx * q[..., 1] / z
        return x, y, z

    def rays(self):
        xs = (np.arange(self.W) + 0.5 - self.W / 2) / self.fpx
        ys = -(np.arange(self.H) + 0.5 - self.H / 2) / self.fpx
        X, Y = np.meshgrid(xs, ys)
        d = X[..., None] * self.R[0] + Y[..., None] * self.R[1] + self.R[2]
        return d / np.linalg.norm(d, axis=-1, keepdims=True)


def fit_camera(pts, azimuth, elevation, W, H, fov=35.0, margin=1.0):
    c = 0.5 * (pts.min(0) + pts.max(0))
    rad = np.linalg.norm(pts - c, axis=1).max() * margin
    dist = rad / math.sin(math.radians(fov) / 2 * min(1.0, H / W))
    return Camera(c, azimuth, elevation, dist, W, H, fov)


def rasterise(cam: Camera, tri, col, zbuf=None, img=None):
    W, H = cam.W, cam.H
    if zbuf is None:
        zbuf = np.full((H, W), np.inf)
        img = np.zeros((H, W, 3))
    x, y, z = cam.project(tri.reshape(-1, 3))
    x, y, z = x.reshape(-1, 3), y.reshape(-1, 3), z.reshape(-1, 3)
    vis = (z > 0.5).all(axis=1)
    for t in np.flatnonzero(vis):
        xs, ys, zs = x[t], y[t], z[t]
        x0, x1 = max(int(xs.min()), 0), min(int(xs.max()) + 1, W - 1)
        y0, y1 = max(int(ys.min()), 0), min(int(ys.max()) + 1, H - 1)
        if x1 < x0 or y1 < y0:
            continue
        px, py = np.meshgrid(np.arange(x0, x1 + 1) + 0.5, np.arange(y0, y1 + 1) + 0.5)
        d = (ys[1] - ys[2]) * (xs[0] - xs[2]) + (xs[2] - xs[1]) * (ys[0] - ys[2])
        if abs(d) < 1e-12:
            continue
        a = ((ys[1] - ys[2]) * (px - xs[2]) + (xs[2] - xs[1]) * (py - ys[2])) / d
        b = ((ys[2] - ys[0]) * (px - xs[2]) + (xs[0] - xs[2]) * (py - ys[2])) / d
        c = 1 - a - b
        m = (a >= -1e-6) & (b >= -1e-6) & (c >= -1e-6)
        if not m.any():
            continue
        zz = 1.0 / (a / zs[0] + b / zs[1] + c / zs[2])
        sub = zbuf[y0:y1 + 1, x0:x1 + 1]
        w = m & (zz < sub)
        sub[w] = zz[w]
        img[y0:y1 + 1, x0:x1 + 1][w] = col[t]
    return zbuf, img


def shade(tri, base, light=(0.4, -0.5, 0.75)):
    L = np.asarray(light, float)
    L /= np.linalg.norm(L)
    n = np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0])
    n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-12)
    k = 0.45 + 0.55 * np.clip(n @ L, 0, 1)
    return np.clip(base * k[:, None], 0, 1)


def ground_layer(cam, zbuf, img, ortho, z_ground):
    """Ray-cast the ground plane z = z_ground, textured with ortho = (rgb, e0, n1, res)."""
    d = cam.rays()
    with np.errstate(divide="ignore", invalid="ignore"):
        t = (z_ground - cam.eye[2]) / d[..., 2]
    hit = (t > 0) & np.isfinite(t)
    pe = cam.eye[0] + t * d[..., 0]
    pn = cam.eye[1] + t * d[..., 1]
    depth = t * (d @ cam.R[2])
    col = np.full(img.shape, 0.55)
    if ortho is not None:
        rgb, e0, n1, res, have = ortho
        c = ((pe - e0) / res).astype(np.int64)
        r = ((n1 - pn) / res).astype(np.int64)
        ok = hit & (c >= 0) & (c < rgb.shape[1]) & (r >= 0) & (r < rgb.shape[0])
        ok[ok] = have[r[ok], c[ok]]
        col[ok] = rgb[r[ok], c[ok]] / 255.0
        col[hit & ~ok] = (0.45, 0.47, 0.42)
    sky = ~hit
    w = hit & (depth < zbuf)
    img[w] = col[w] * 0.9
    zbuf[w] = depth[w]
    img[sky & ~np.isfinite(zbuf)] = (0.78, 0.84, 0.92)
    return zbuf, img


def draw_points(cam, zbuf, img, pts, cols, tol=2.0, size=1):
    x, y, z = cam.project(pts)
    W, H = cam.W, cam.H
    ok = (z > 0.5) & (x >= 0) & (x < W) & (y >= 0) & (y < H)
    xi, yi = x[ok].astype(int), y[ok].astype(int)
    zz = z[ok]
    cc = cols[ok]
    vis = zz < zbuf[yi, xi] + tol
    order = np.argsort(-zz[vis])
    xi, yi, cc = xi[vis][order], yi[vis][order], cc[vis][order]
    for dx in range(size):
        for dy in range(size):
            img[np.clip(yi + dy, 0, H - 1), np.clip(xi + dx, 0, W - 1)] = cc
    return img


# ------------------------------------------------------------------------------------------ data

def load_scene(out: Path, keys=None):
    """Triangles (abs E,N,z) with colours, and lidar points with residuals, for the given buildings."""
    tris, cols, pts, res, meta = [], [], [], [], {}
    for f in sorted((out / "buildings").glob("*.json")):
        m = json.loads(f.read_text())
        if keys is not None and m["osm"] not in keys:
            continue
        meta[m["osm"]] = m
        npz = f.with_suffix(".npz")
        if not npz.exists():
            continue
        z = np.load(npz)
        part = z["part"]
        sel = part != BASE
        t = z["pos"][sel]
        base = np.array(TYPE_COLOURS.get(m.get("roof_type"), (0.7, 0.7, 0.7)))
        c = np.where((part[sel] == ROOF)[:, None], base[None], np.array(WALL_COLOUR)[None])
        tris.append(t)
        cols.append(c)
        if "pts" in z:
            pts.append(z["pts"])
            res.append(z["pts_res"])
    T = np.concatenate(tris) if tris else np.zeros((0, 3, 3))
    C = np.concatenate(cols) if cols else np.zeros((0, 3))
    P = np.concatenate(pts) if pts else np.zeros((0, 3))
    Rr = np.concatenate(res) if res else np.zeros(0)
    return T, C, P, Rr, meta


def ortho_for(rasters, e0, n0, e1, n1, res):
    if rasters is None:
        return None
    rgb, have = rasters.ortho_rgb(e0, n0, e1, n1, res, config.ORTHO_URLS if not rasters.ortho_files else None)
    if not have.any():
        return None
    return rgb, e0, n1, res, have


def render_view(out_png, T, C, P, Rr, azimuth, elevation, W=1800, H=1100, rasters=None, title="", focus=None,
                ortho_res=0.5, point_size=2, max_points=400000, fov=35.0, ground_z=None, margin=1.0):
    pts_for_fit = focus if focus is not None else T.reshape(-1, 3)
    cam = fit_camera(pts_for_fit, azimuth, elevation, W, H, fov, margin)
    zbuf, img = rasterise(cam, T, shade(T, C))
    gz = ground_z if ground_z is not None else float(np.percentile(T.reshape(-1, 3)[:, 2], 2))
    lo, hi = pts_for_fit.min(0), pts_for_fit.max(0)
    span = float(np.max(hi - lo))
    pad = max(60.0, 1.2 * span)
    ortho = ortho_for(rasters, lo[0] - pad, lo[1] - pad, hi[0] + pad, hi[1] + pad, ortho_res) if rasters else None
    zbuf, img = ground_layer(cam, zbuf, img, ortho, gz + 0.02)
    if len(P):
        if len(P) > max_points:
            k = np.random.default_rng(1).choice(len(P), max_points, replace=False)
            P, Rr = P[k], Rr[k]
        img = draw_points(cam, zbuf, img, P, residual_colours(Rr), size=point_size)
    im = Image.fromarray((np.clip(img, 0, 1) * 255).astype(np.uint8))
    _caption(im, title)
    im.save(out_png)
    return out_png


def _caption(im, title):
    d = ImageDraw.Draw(im)
    W = im.size[0]
    d.rectangle([0, 0, W, 22], fill=(20, 20, 20))
    d.text((8, 5), title, fill=(255, 255, 255))
    # legend
    x = 8
    y = im.size[1] - 20
    d.rectangle([0, y - 4, W, im.size[1]], fill=(20, 20, 20))
    for name, c in TYPE_COLOURS.items():
        d.rectangle([x, y, x + 12, y + 12], fill=tuple(int(255 * v) for v in c))
        d.text((x + 16, y), name, fill=(230, 230, 230))
        x += 16 + 7 * len(name) + 14
    for name, c in (("lidar above model", (1, 0.2, 0.2)), ("within 0.3 m", (1, 1, 1)), ("lidar below model", (0.2, 0.5, 1))):
        d.rectangle([x, y + 3, x + 6, y + 9], fill=tuple(int(255 * v) for v in c))
        d.text((x + 10, y), name, fill=(230, 230, 230))
        x += 10 + 7 * len(name) + 14


# ------------------------------------------------------------------------------------------ top-down

def topdown(out_png, meta, P, Rr, rasters, bounds, res=0.3, title="", max_px=2600, show_points=True):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    from matplotlib.patches import Polygon as MPoly
    e0, n0, e1, n1 = bounds
    res = max(res, max(e1 - e0, n1 - n0) / max_px)
    o = ortho_for(rasters, e0, n0, e1, n1, res)
    fig_w = 16
    fig_h = fig_w * (n1 - n0) / (e1 - e0)
    fig, ax = plt.subplots(figsize=(fig_w, max(4, fig_h)), dpi=150)
    if o is not None:
        ax.imshow(o[0], extent=(e0, e1, n0, n1), interpolation="bilinear")
    for k, m in meta.items():
        fp = footprint_rings(m)
        tcol = TYPE_COLOURS.get(m.get("roof_type"), (0.7, 0.7, 0.7))
        for ring in fp:
            r = np.asarray(ring)
            ax.add_patch(MPoly(r, closed=True, fill=False, ec=tcol, lw=1.6))
        for fc in m.get("faces") or []:
            r = np.asarray(fc["exterior"])
            ax.add_patch(MPoly(r, closed=True, fill=False, ec=(1, 1, 0.2), lw=0.6, alpha=0.9))
        cyl = m.get("cylinder")
        if cyl and "centre_6343" in cyl:
            ax.add_patch(matplotlib.patches.Circle(cyl["centre_6343"], cyl["radius_m"], fill=False, ec=(0.2, 1, 1), lw=1.0))
    if show_points and len(P):
        sel = (P[:, 0] > e0) & (P[:, 0] < e1) & (P[:, 1] > n0) & (P[:, 1] < n1)
        Pp, Rp = P[sel], Rr[sel]
        bad = np.abs(Rp) > 0.5
        if len(Pp) > 300000:
            k = np.random.default_rng(2).choice(len(Pp), 300000, replace=False)
            Pp, Rp, bad = Pp[k], Rp[k], bad[k]
        ax.scatter(Pp[bad, 0], Pp[bad, 1], s=0.3, c=residual_colours(Rp[bad]), linewidths=0)
    ax.set_xlim(e0, e1)
    ax.set_ylim(n0, n1)
    ax.set_aspect("equal")
    ax.set_title(title + "  (outline colour = roof type; yellow = roof faces; cyan = fitted circles; dots = lidar points off the model by > 0.5 m)", fontsize=9)
    hand = [matplotlib.lines.Line2D([], [], color=c, lw=2, label=n) for n, c in TYPE_COLOURS.items()]
    ax.legend(handles=hand, loc="lower right", fontsize=7, framealpha=0.8)
    ax.tick_params(labelsize=6)
    fig.tight_layout()
    fig.savefig(out_png)
    plt.close(fig)
    return out_png


# ------------------------------------------------------------------------------------------ all

def _bounds_of(meta, keys, pad):
    pts = np.vstack([np.asarray(r) for k in keys for r in footprint_rings(meta[k])])
    return (pts[:, 0].min() - pad, pts[:, 1].min() - pad, pts[:, 0].max() + pad, pts[:, 1].max() + pad)


def _clusters(meta, keys, dist=80.0):
    cs = []
    for k in keys:
        c = np.array([meta[k]["centroid"]["e"], meta[k]["centroid"]["n"]])
        for cl in cs:
            if min(np.linalg.norm(c - meta[j]["centroid_xy"]) for j in cl) < dist:
                cl.append(k)
                break
        else:
            cs.append([k])
        meta[k]["centroid_xy"] = c
    # merge clusters that grew together
    merged = True
    while merged:
        merged = False
        for i in range(len(cs)):
            for j in range(i + 1, len(cs)):
                if min(np.linalg.norm(meta[a]["centroid_xy"] - meta[b]["centroid_xy"]) for a in cs[i] for b in cs[j]) < dist:
                    cs[i] += cs[j]
                    del cs[j]
                    merged = True
                    break
            if merged:
                break
    return sorted(cs, key=len, reverse=True)


def all_previews(args, log):
    from .rasters import Rasters
    out = Path(args.out)
    pv = Path(args.previews)
    pv.mkdir(parents=True, exist_ok=True)
    R = Rasters(None, None, config.ORTHO_DIR)
    T, C, P, Rr, meta = load_scene(out)
    log(f"previews: {len(meta)} buildings, {len(T)} triangles, {len(P)} points")
    made = []
    # whole site: points subsampled; the buildings spread over ~4 km, so also the build site
    made.append(render_view(pv / "site_oblique.png", T, C, P, Rr, 200, 30, 2400, 1300, R,
                            "Starbase LoD2 roofs - whole site (build site left, launch site right), oblique from SSW",
                            ortho_res=1.0, point_size=1, max_points=300000, margin=0.55))
    for n_, cl in enumerate(_clusters(meta, list(meta.keys()), 300.0)[:2]):
        keys = set(cl)
        T2, C2, P2, R2, _ = load_scene(out, keys)
        made.append(render_view(pv / f"site_oblique_area{n_ + 1}.png", T2, C2, P2, R2, 205, 32, 2400, 1400, R,
                                f"Area {n_ + 1}: {len(cl)} buildings, oblique from SSW, lidar residuals", ortho_res=0.5,
                                point_size=1, margin=0.6))
    by = {k: m for k, m in meta.items()}
    mega = [k for k, m in by.items() if (m.get("name") or "").lower().startswith("mega bay")]
    if mega:
        keys = set(mega)
        b = _bounds_of(meta, mega, 40)
        near = {k for k, m in by.items() if b[0] < m["centroid"]["e"] < b[2] and b[1] < m["centroid"]["n"] < b[3]}
        T2, C2, P2, R2, m2 = load_scene(out, near)
        foc = np.vstack([np.c_[np.asarray(r), np.full(len(r), meta[k]["ground"]["navd88_m"])] for k in keys for r in footprint_rings(meta[k])])
        foc = np.vstack([foc, foc + [0, 0, 70]])
        for az, nm in ((215, "a"), (35, "b")):
            made.append(render_view(pv / f"megabays_{nm}.png", T2, C2, P2, R2, az, 25, 1800, 1100, R,
                                    f"Mega Bays 1 and 2 (+ neighbours) with lidar residuals, view from az {az}", focus=foc, ortho_res=0.25,
                                    point_size=2, margin=1.15))
    # tank farms: the largest clusters of cylinders
    cyl = [k for k, m in by.items() if m.get("roof_type") == "cylinder"]
    for n_, cl in enumerate(_clusters(meta, cyl)[:3]):
        if len(cl) < 3:
            continue
        b = _bounds_of(meta, cl, 25)
        near = {k for k, m in by.items() if b[0] < m["centroid"]["e"] < b[2] and b[1] < m["centroid"]["n"] < b[3]}
        T2, C2, P2, R2, _ = load_scene(out, near)
        foc = np.vstack([np.c_[np.asarray(r), np.full(len(r), meta[k]["ground"]["navd88_m"])] for k in cl for r in footprint_rings(meta[k])])
        top = max((meta[k].get("heights") or {}).get("ridge_above_ground_m", 6.0) for k in cl)
        foc = np.vstack([foc, foc + [0, 0, top]])          # frame the whole height of the tanks
        made.append(render_view(pv / f"tankfarm_{n_ + 1}.png", T2, C2, P2, R2, 210, 30, 1800, 1100, R,
                                f"Tank cluster {n_ + 1}: {len(cl)} cylinders, lidar residuals", focus=foc, ortho_res=0.25, point_size=2))
        made.append(topdown(pv / f"tankfarm_{n_ + 1}_topdown.png", {k: meta[k] for k in near}, P2, R2, R, b, 0.25,
                            f"Tank cluster {n_ + 1} on NOAA 2022 ortho"))
    # residential / office examples: well-supported gable/hip houses plus the office block
    picks = []
    for t in ("gable", "hip", "complex", "shed"):
        cand = sorted([m for m in by.values() if m.get("roof_type") == t and m.get("building") in ("house", "residential", "static_caravan", "yes")
                       and (m.get("fit") or {}).get("n", 0) > 200], key=lambda m: -(m.get("fit") or {}).get("within_0_5m", 0))
        picks += [m["osm"] for m in cand[:2]]
    office = [k for k, m in by.items() if m.get("building") == "office"]
    picks += office[:1]
    for k in picks:
        m = meta[k]
        b = _bounds_of(meta, [k], 12)
        near = {j for j, mm in by.items() if b[0] - 20 < mm["centroid"]["e"] < b[2] + 20 and b[1] - 20 < mm["centroid"]["n"] < b[3] + 20}
        T2, C2, P2, R2, _ = load_scene(out, near)
        foc = np.vstack([np.c_[np.asarray(r), np.full(len(r), m["ground"]["navd88_m"])] for r in footprint_rings(m)])
        foc = np.vstack([foc, foc + [0, 0, max(4.0, (m.get("heights") or {}).get("ridge_above_ground_m", 6))]])
        title = f"{k} {m.get('name') or ''} [{m.get('building')}] roof={m.get('roof_type')} rmse={(m.get('fit') or {}).get('rmse_m')} m"
        made.append(render_view(pv / f"building_{k.replace('/', '_')}.png", T2, C2, P2, R2, 210, 35, 1200, 800, R, title,
                                focus=foc, ortho_res=0.25, point_size=3, margin=1.8))
    # top-down overlays: build site and launch site
    cs = _clusters(meta, list(meta.keys()), 300.0)
    for n_, cl in enumerate(cs[:3]):
        b = _bounds_of(meta, cl, 30)
        Psel = (P[:, 0] > b[0]) & (P[:, 0] < b[2]) & (P[:, 1] > b[1]) & (P[:, 1] < b[3]) if len(P) else np.zeros(0, bool)
        made.append(topdown(pv / f"topdown_area{n_ + 1}.png", {k: meta[k] for k in cl}, P[Psel], Rr[Psel], R, b, 0.3,
                            f"Area {n_ + 1}: {len(cl)} buildings on NOAA 2022 ortho"))
    if mega:
        b = _bounds_of(meta, mega, 120)
        near = {k: m for k, m in by.items() if b[0] < m["centroid"]["e"] < b[2] and b[1] < m["centroid"]["n"] < b[3]}
        Psel = (P[:, 0] > b[0]) & (P[:, 0] < b[2]) & (P[:, 1] > b[1]) & (P[:, 1] < b[3])
        made.append(topdown(pv / "topdown_megabays.png", near, P[Psel], Rr[Psel], R, b, 0.25, "Build site around the Mega Bays"))
    log(f"previews: {len(made)} images in {pv}")
    return made

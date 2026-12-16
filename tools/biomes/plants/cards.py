"""The far levels of detail: three upright pictures crossed at 60 degrees and one lying flat, for the view from above.
All plants' pictures share one 2048 x 1024 texture: 256 px for a tree, 128 px for a shrub."""
import numpy as np
from scipy.ndimage import gaussian_filter

import render
from plants import PLANTS, build

WIDTH, HEIGHT = 2048, 1024


def slots():
    """(x, y, size) for each (plant, view); trees fill the first squares, shrubs quarter the rest."""
    first = 2 * sum(p[2] for p in PLANTS.values())
    out, t, s = {}, 0, 0
    for plant, p in PLANTS.items():
        for view in ("side", "top"):
            if p[2]:
                out[plant, view] = (t % 8 * 256, t // 8 * 256, 256)
                t += 1
            else:
                q = first + s // 4
                out[plant, view] = (q % 8 * 256 + s % 2 * 128, q // 8 * 256 + s % 4 // 2 * 128, 128)
                s += 1
    return out


def make(rgb, alpha):
    """Returns (card colour, card opacity, {plant: mesh arrays})."""
    colour, cover = np.zeros((HEIGHT, WIDTH, 3), np.float32), np.zeros((HEIGHT, WIDTH), np.float32)
    meshes, place = {}, slots()
    for plant in PLANTS:
        mesh = build(plant, 0)
        pos, nrm = mesh[0], mesh[1]
        # Light and shade are painted in: a flat picture gets one tone from the game's light, and looked like a cloth. Leaves that
        # look up and stand high are lit, those underneath and between the branches are not.
        crown = pos[:, 1].max() - np.percentile(pos[:, 1], 10)
        high = np.clip((pos[:, 1] - np.percentile(pos[:, 1], 10)) / crown, 0, 1)
        shade = (0.78 + 0.26 * nrm[:, 1]) * (0.66 + 0.5 * high)
        P, N, U, T = [], [], [], []
        outer = np.hypot(pos[:, 0], pos[:, 2])
        flat_y, shrink = pos[outer > 0.6 * outer.max(), 1].mean(), 1.0
        if plant == "conifer_tree":                               # a cone: smaller and higher, or it wears a skirt
            flat_y, shrink = 0.40 * pos[:, 1].max(), 0.6
        if plant == "pine":                                       # an open crown: the flat picture hides in its thick part
            flat_y, shrink = 0.80 * pos[:, 1].max(), 0.85
        for view in ("side", "top"):
            R = render.rotation(0, 0 if view == "side" else 90)
            v = pos @ R.T
            lo, hi = v[:, :2].min(0), v[:, :2].max(0)
            mid, half = (lo + hi) / 2, (hi - lo) / 2 * 1.04
            if view == "side":                                    # symmetric, so that it can turn about the trunk
                half[0], mid[0] = np.abs(v[:, 0]).max() * 1.04, 0
            box = (mid[0] - half[0], mid[1] - half[1], mid[0] + half[0], mid[1] + half[1])
            x, y, s = place[plant, view]
            c, a = render.render(*mesh, rgb, alpha, R, box, (s - 8, s - 8), 4, extra=shade)
            soft = np.stack([gaussian_filter(c[..., i], 5) for i in range(3)], -1)
            c = np.clip(soft + 1.7 * (c - soft), 0, 255)         # the mips eat the leaves' own contrast
            colour[y + 4:y + s - 4, x + 4:x + s - 4], cover[y + 4:y + s - 4, x + 4:x + s - 4] = c, np.clip(a * 1.35, 0, 1)
            u0, v0, u1, v1 = (x + 4) / WIDTH, (y + 4) / HEIGHT, (x + s - 4) / WIDTH, (y + s - 4) / HEIGHT
            quad = [(box[0], box[1], u0, v1), (box[2], box[1], u1, v1), (box[2], box[3], u1, v0), (box[0], box[3], u0, v0)]
            for turn in (0, 60, 120) if view == "side" else (0,):
                base = len(P)
                for vx, vy, tu, tv in quad:
                    if view == "side":
                        w = render.rotation(turn, 0).T @ np.array([vx, vy, 0])
                    else:
                        w = R.T @ np.array([vx * shrink, vy * shrink, 0]) + np.array([0, flat_y, 0])
                    # One rule for all four pictures, so that no seam shows where they cross.
                    n = np.array([w[0], 0, w[2]]) / outer.max() * 0.9 + np.array([0, 0.35 + 0.6 * w[1] / pos[:, 1].max(), 0])
                    P.append(w)
                    N.append(n / np.linalg.norm(n))
                    U.append((tu, tv))
                T += [(base, base + 1, base + 2), (base, base + 2, base + 3)]
        meshes[plant] = tuple(np.array(q, d) for q, d in ((P, np.float32), (N, np.float32), (U, np.float32), (T, np.int64)))
    return colour, cover, meshes

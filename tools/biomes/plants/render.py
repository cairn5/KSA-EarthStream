"""A small software renderer (no graphics card): parallel view, depth buffer, cut-out leaves. Used for the far card
pictures and the contact sheet."""
import numpy as np


def rotation(yaw, pitch):
    """World to view: turn about y, then look down by pitch (degrees). View x right, y up, z towards the eye."""
    a, p = np.radians(yaw), np.radians(pitch)
    ry = np.array([[np.cos(a), 0, -np.sin(a)], [0, 1, 0], [np.sin(a), 0, np.cos(a)]])
    rx = np.array([[1, 0, 0], [0, np.cos(p), -np.sin(p)], [0, np.sin(p), np.cos(p)]])
    return rx @ ry


def render(pos, nrm, uv, tri, rgb, alpha, view, box, size, ss=3, sun=None, extra=None):
    """box = (left, bottom, right, top) in view metres, size = (w, h) pixels. Returns (colour h x w x 3, cover h x w).
    sun = world direction for daylight shading, None for the plain texture colour. extra scales each vertex's colour."""
    w, h = size[0] * ss, size[1] * ss
    v = pos @ view.T
    sx, sy = (v[:, 0] - box[0]) / (box[2] - box[0]) * w, (box[3] - v[:, 1]) / (box[3] - box[1]) * h
    light = np.ones(len(pos))
    if sun is not None:
        sun = np.asarray(sun, float) / np.linalg.norm(sun)
        light = 0.42 + 0.13 * nrm[:, 1] + 0.62 * np.clip(nrm @ sun, 0, 1)
    if extra is not None:
        light = light * extra
    th, tw = alpha.shape
    depth, out = np.full((h, w), -1e9), np.zeros((h, w, 3), np.float32)
    cover = np.zeros((h, w), bool)
    for a, b, c in tri:
        x0, y0, x1, y1, x2, y2 = sx[a], sy[a], sx[b], sy[b], sx[c], sy[c]
        area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0)
        if abs(area) < 1e-6:
            continue
        l, r = max(0, int(np.ceil(min(x0, x1, x2) - 0.5))), min(w - 1, int(np.floor(max(x0, x1, x2) - 0.5)))
        t, m = max(0, int(np.ceil(min(y0, y1, y2) - 0.5))), min(h - 1, int(np.floor(max(y0, y1, y2) - 0.5)))
        if l > r or t > m:
            continue
        X, Y = np.meshgrid(np.arange(l, r + 1) + 0.5, np.arange(t, m + 1) + 0.5)
        wb = ((X - x0) * (y2 - y0) - (x2 - x0) * (Y - y0)) / area
        wc = ((x1 - x0) * (Y - y0) - (X - x0) * (y1 - y0)) / area
        wa = 1 - wb - wc
        z = wa * v[a, 2] + wb * v[b, 2] + wc * v[c, 2]
        ok = (wa >= 0) & (wb >= 0) & (wc >= 0) & (z > depth[t:m + 1, l:r + 1])
        if not ok.any():
            continue
        tx = np.clip(((wa * uv[a, 0] + wb * uv[b, 0] + wc * uv[c, 0]) * tw).astype(int), 0, tw - 1)
        ty = np.clip(((wa * uv[a, 1] + wb * uv[b, 1] + wc * uv[c, 1]) * th).astype(int), 0, th - 1)
        ok &= alpha[ty, tx] >= 0.5
        shade = (wa * light[a] + wb * light[b] + wc * light[c])[..., None]
        depth[t:m + 1, l:r + 1][ok] = z[ok]
        out[t:m + 1, l:r + 1][ok] = (rgb[ty, tx] * shade)[ok]
        cover[t:m + 1, l:r + 1] |= ok
    out, cover = out.reshape(size[1], ss, size[0], ss, 3), cover.reshape(size[1], ss, size[0], ss)
    c = cover.mean((1, 3))
    return out.sum((1, 3)) / np.maximum(cover.sum((1, 3)), 1)[..., None], c

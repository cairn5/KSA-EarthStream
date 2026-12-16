"""Reads the RESOLVE Ecoregions 2017 shapefile and draws it on a latitude/longitude grid.

Only numpy is needed. Each record is filled by the even-odd rule over all of its rings, row by row, so holes come out
right without sorting rings into outer and inner ones.
"""
import struct
from pathlib import Path

import numpy as np


def read_dbf(path):
    """The attribute table, as one dict of strings per record."""
    b = Path(path).read_bytes()
    count, header, size = struct.unpack("<IHH", b[4:12])
    fields, p = [], 32
    while b[p] != 13:
        fields.append((b[p:p + 11].split(b"\0")[0].decode(), b[p + 16]))
        p += 32
    out = []
    for i in range(count):
        q, row = header + i * size + 1, {}
        for name, length in fields:
            row[name] = b[q:q + length].decode("latin1").strip()
            q += length
        out.append(row)
    return out


def shapes(path):
    """Yields (record index, ring start offsets, points N x 2) for each polygon record."""
    b = np.memmap(path, np.uint8, "r")
    p, i = 100, 0
    while p < len(b):
        words = struct.unpack(">I", bytes(b[p + 4:p + 8]))[0]
        q = p + 8
        if struct.unpack("<i", bytes(b[q:q + 4]))[0] == 5:
            parts, points = struct.unpack("<ii", bytes(b[q + 36:q + 44]))
            starts = np.frombuffer(bytes(b[q + 44:q + 44 + 4 * parts]), "<i4")
            at = q + 44 + 4 * parts
            yield i, starts, np.frombuffer(bytes(b[at:at + 16 * points]), "<f8").reshape(-1, 2)
        p = q + words * 2
        i += 1


def rasterize(path, values, per_degree):
    """int16 grid, north up, -180..180 by 90..-90: values[record] where a cell's centre is inside the record, else -1."""
    w, h = 360 * per_degree, 180 * per_degree
    grid = np.full((h, w), -1, np.int16)
    for i, starts, pts in shapes(path):
        x, y = (pts[:, 0] + 180) * per_degree - 0.5, (90 - pts[:, 1]) * per_degree - 0.5   # cell centres on integers
        a = np.ones(len(pts), bool)
        a[starts[1:] - 1] = False                                                         # no edge between two rings
        a[-1] = False
        a = np.flatnonzero(a)
        x0, y0, x1, y1 = x[a], y[a], x[a + 1], y[a + 1]
        lo, hi = np.ceil(np.minimum(y0, y1)).astype(int), np.ceil(np.maximum(y0, y1)).astype(int)
        n = hi - lo
        e = np.repeat(np.arange(len(n)), n)
        row = lo[e] + np.arange(len(e)) - np.repeat(np.cumsum(n) - n, n)
        cross = x0[e] + (row - y0[e]) * (x1[e] - x0[e]) / (y1[e] - y0[e])
        order = np.lexsort((cross, row))
        row, cross = row[order], cross[order]
        left = np.clip(np.ceil(cross[0::2]).astype(int), 0, w)
        right = np.clip(np.ceil(cross[1::2]).astype(int), 0, w)
        for r, s, t in zip(row[0::2], left, right):
            if 0 <= r < h and t > s:
                grid[r, s:t] = values[i]
    return grid

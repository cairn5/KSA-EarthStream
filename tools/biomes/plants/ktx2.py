"""Block compression (BC7 mode 6, BC5, BC4) and KTX2 files as the game ships them: full mip chain, zstd per level."""
import struct
import sys

import numpy as np

try:
    import zstandard
except ImportError:
    zstandard = None

BC4, BC5, BC7 = 139, 141, 145           # VkFormat, all plain (not sRGB), like the stock clutter textures
W4 = np.array([0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64])


def blocks(a):
    """h x w x c -> n x 16 x c, the edges repeated to whole blocks."""
    h, w, c = a.shape
    a = np.pad(a, ((0, -h % 4), (0, -w % 4), (0, 0)), mode="edge")
    h, w = a.shape[:2]
    return a.reshape(h // 4, 4, w // 4, 4, c).swapaxes(1, 2).reshape(-1, 16, c)


def bc4(a):
    b = blocks(a[..., None].astype(float))[..., 0]
    hi, lo = np.round(b.max(1)).astype(np.int64), np.round(b.min(1)).astype(np.int64)
    span = np.maximum(hi - lo, 1)[:, None]
    q = np.round((hi[:, None] - b) / span * 7).astype(np.int64).clip(0, 7)      # 0 = hi, 7 = lo
    code = np.where(q == 0, 0, np.where(q == 7, 1, q + 1))
    code = np.where((hi == lo)[:, None], 0, code)
    bits = (code.astype(np.uint64) << (np.arange(16, dtype=np.uint64) * np.uint64(3))).sum(1, dtype=np.uint64)
    return (hi.astype(np.uint64) | lo.astype(np.uint64) << np.uint64(8) | bits << np.uint64(16)).astype("<u8")


def bc5(a):
    return np.stack([bc4(a[..., 0]), bc4(a[..., 1])], 1)


def bc7(a):
    """Mode 6: one RGBA line per block, 16 steps."""
    b = blocks(a.astype(float))
    mean = b.mean(1, keepdims=True)
    d = b - mean
    axis = np.linalg.eigh(np.einsum("nki,nkj->nij", d, d))[1][:, :, -1]
    t = np.einsum("nki,ni->nk", d, axis)
    best = None
    for p0 in (0, 1):
        for p1 in (0, 1):
            e = [mean[:, 0] + axis * k[:, None] for k in (t.min(1), t.max(1))]
            q = [np.clip(np.round((x - p) / 2), 0, 127).astype(np.int64) for x, p in zip(e, (p0, p1))]
            c0, c1 = q[0] * 2 + p0, q[1] * 2 + p1
            ramp = (c0[:, None] * (64 - W4)[None, :, None] + c1[:, None] * W4[None, :, None] + 32) >> 6
            err = ((b[:, :, None] - ramp[:, None]) ** 2).sum(3)
            i = err.argmin(2)
            total = np.take_along_axis(err, i[..., None], 2).sum((1, 2))
            new = [total, q[0], q[1], np.full(len(b), p0), np.full(len(b), p1), i]
            if best is None:
                best = new
            else:
                m = total < best[0]
                best = [np.where(m.reshape((-1,) + (1,) * (o.ndim - 1)), n, o) for n, o in zip(new, best)]
    _, e0, e1, p0, p1, i = best
    swap = i[:, 0] >= 8                                           # the first index must fit three bits
    e0, e1 = np.where(swap[:, None], e1, e0), np.where(swap[:, None], e0, e1)
    p0, p1 = np.where(swap, p1, p0), np.where(swap, p0, p1)
    i = np.where(swap[:, None], 15 - i, i)
    out, at = np.zeros((len(b), 2), np.uint64), 0

    def put(v, n):
        nonlocal at
        v = v.astype(np.uint64)
        out[:, at // 64] |= v << np.uint64(at % 64)
        if at % 64 + n > 64:
            out[:, 1] |= v >> np.uint64(64 - at % 64)
        at += n
    put(np.full(len(b), 64), 7)
    for c in range(4):
        put(e0[:, c], 7)
        put(e1[:, c], 7)
    put(p0, 1)
    put(p1, 1)
    for k in range(16):
        put(i[:, k], 3 if k == 0 else 4)
    assert at == 128
    return out.astype("<u8")


def halve(a):
    h, w = a.shape[:2]
    a = a[:h // 2 * 2 or 1, :w // 2 * 2 or 1]
    if h > 1:
        a = (a[0::2] + a[1::2]) / 2
    return (a[:, 0::2] + a[:, 1::2]) / 2 if w > 1 else a


def colour_mips(rgb, opacity):
    """Colour weighted by opacity on the way down, so leaves keep their own colour; alpha 0 = "use this colour as it is"
    (Solid.frag tints by the ground colour where alpha is 1)."""
    w = np.maximum(opacity, 0.004)[..., None]
    a, out = np.dstack([rgb * w, w]).astype(np.float64), []
    while True:
        out.append(np.dstack([a[..., :3] / a[..., 3:], np.zeros(a.shape[:2])]).clip(0, 255))
        if a.shape[0] == a.shape[1] == 1:
            return out
        a = halve(a)


def opacity_mips(opacity, tile):
    """Opacity 0..255. The game cuts leaves out at 0.5, which makes blurred mips lose them, so each tile of each mip is
    scaled until as much of it is over 0.5 as in the full picture."""
    a, out = opacity.astype(np.float64), []
    full = None
    while True:
        b, t = a.copy(), tile >> len(out)
        if t >= 4:
            h, w = a.shape
            g = a.reshape(h // t, t, w // t, t)
            share = (g >= 0.5).mean((1, 3))
            if full is None:
                full = share
            lo, hi = np.full(full.shape, 0.25), np.full(full.shape, 4.0)
            for _ in range(14):
                mid = (lo + hi) / 2
                more = ((g * mid[:, None, :, None]) >= 0.5).mean((1, 3)) < full
                lo, hi = np.where(more, mid, lo), np.where(more, hi, mid)
            k = (lo + hi) / 2 if len(out) else np.ones(full.shape)
            b = (g * k[:, None, :, None]).reshape(h, w)
        out.append((b * 255).clip(0, 255))
        if a.shape[0] == a.shape[1] == 1:
            return out
        a = halve(a)


def plain_mips(a):
    out = [np.asarray(a, float)]
    while out[-1].shape[0] > 1 or out[-1].shape[1] > 1:
        out.append(halve(out[-1]))
    return out


def descriptor(fmt):
    """The basic data format descriptor of the Khronos specification for these three formats."""
    model = {BC4: 131, BC5: 132, BC7: 134}[fmt]
    size = 8 if fmt == BC4 else 16
    samples = {BC4: [(0, 63, 0)], BC5: [(0, 63, 0), (64, 63, 1)], BC7: [(0, 127, 0)]}[fmt]
    body = struct.pack("<IHHBBBB4B8B", 0, 2, 24 + 16 * len(samples), model, 1, 1, 0, 3, 3, 0, 0, size, *[0] * 7)
    for offset, length, channel in samples:
        body += struct.pack("<HBBIII", offset, length, channel, 0, 0, 0xFFFFFFFF)
    return struct.pack("<I", len(body) + 4) + body


def write(path, mips, fmt):
    pack = {BC4: bc4, BC5: bc5, BC7: bc7}[fmt]
    raw = [pack(m).tobytes() for m in mips]
    data = [zstandard.ZstdCompressor(level=20).compress(r) if zstandard else r for r in raw]
    h, w = mips[0].shape[:2]
    dfd = descriptor(fmt)
    kv = b"KTXwriter\0EarthStream tools/biomes\0"
    kvd = struct.pack("<I", len(kv)) + kv + b"\0" * (-len(kv) % 4)
    at = 80 + 24 * len(mips)
    head = b"\xabKTX 20\xbb\r\n\x1a\n" + struct.pack("<9I", fmt, 1, w, h, 0, 0, 1, len(mips), 2 if zstandard else 0)
    head += struct.pack("<4I2Q", at, len(dfd), at + len(dfd), len(kvd), 0, 0)
    pos = at + len(dfd) + len(kvd)
    align = 1 if zstandard else (8 if fmt == BC4 else 16)
    index, body = [None] * len(mips), b""
    for k in range(len(mips) - 1, -1, -1):                        # smallest first, as the format asks
        body += b"\0" * (-(pos + len(body)) % align)
        index[k] = struct.pack("<3Q", pos + len(body), len(data[k]), len(raw[k]))
        body += data[k]
    path.write_bytes(head + b"".join(index) + dfd + kvd + body)
    return sum(map(len, raw))


if zstandard is None:
    print("zstandard is not installed: the textures are written without zstd, about twice the size", file=sys.stderr)

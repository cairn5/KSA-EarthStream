"""BC7 blocks of RGBA8 pictures, mode 6 only: one line through a block's 16 colours, 16 steps along it. A quarter of
the memory, and little is lost on ground, whose blocks mostly hold one surface.
"""
import numpy as np

WEIGHTS = np.array([0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64], np.int32)
# Texel order within the block is by rows.


def blocks(image):
    """(blocks, 16, 4) of a picture. Sides under four texels repeat their last."""
    h, w = image.shape[:2]
    if h < 4 or w < 4:
        image = np.pad(image, ((0, max(0, 4-h)), (0, max(0, 4-w)), (0, 0)), mode='edge')
        h, w = image.shape[:2]
    return image.reshape(h//4, 4, w//4, 4, 4).transpose(0, 2, 1, 3, 4).reshape(-1, 16, 4)


def ends(p):
    """Both ends of the line that fits each block best, as 7 bits a channel and one shared lowest bit."""
    centre = p.mean(axis=1, keepdims=True)
    d = p-centre
    cov = np.einsum('nki,nkj->nij', d, d)
    axis = cov[np.arange(len(p)), np.argmax(np.einsum('nii->ni', cov), axis=1)]+1e-6
    for _ in range(6):
        axis = np.einsum('nij,nj->ni', cov, axis)+1e-9
        axis /= np.linalg.norm(axis, axis=1, keepdims=True)
    t = np.einsum('nki,ni->nk', d, axis)
    found = []
    for at in (t.min(axis=1), t.max(axis=1)):
        e = (centre[:, 0]+at[:, None]*axis).clip(0, 255)
        options = [np.rint((e-bit)/2).clip(0, 127) for bit in (0, 1)]
        error = [((o*2+bit-e)**2).sum(axis=1) for bit, o in enumerate(options)]
        bit = (error[1] < error[0]).astype(np.int64)
        found.append((np.where(bit[:, None] == 1, options[1], options[0]).astype(np.int64), bit))
    return found


def encode(image, chunk=1 << 17, keep=None, fill=None):
    """16 bytes a block. Where `keep` (one flag a block, by rows) is False the block is `fill` (16 bytes) instead,
    and is not encoded. Every block is encoded on its own, so a kept block is the same either way."""
    source = blocks(image)
    if keep is None:
        return _encode(source, chunk)
    keep = np.asarray(keep, bool).ravel()
    if keep.shape != (len(source),) or len(fill) != 16:
        raise ValueError('Expected a flag a block and a 16-byte fill')
    out = np.tile(np.frombuffer(fill, np.uint8), (len(source), 1))
    if keep.any():
        out[keep] = np.frombuffer(_encode(source[keep], chunk), np.uint8).reshape(-1, 16)
    return out.tobytes()


def _encode(source, chunk):
    out = []
    for i in range(0, len(source), chunk):
        p = source[i:i+chunk].astype(np.float32)
        (a, abit), (b, bbit) = ends(p)
        full = [(e*2+bit[:, None]).astype(np.int32) for e, bit in ((a, abit), (b, bbit))]
        line = (full[1]-full[0]).astype(np.float32)
        t = np.einsum('nki,ni->nk', p-full[0][:, None], line)/np.maximum((line*line).sum(axis=1), 1)[:, None]
        index = np.abs(t.clip(0, 1)[..., None]*64-WEIGHTS).argmin(axis=-1).astype(np.uint64)
        # The first texel's index has no highest bit: turn the line round where it would need one.
        turn = index[:, 0] > 7
        index[turn] = 15-index[turn]
        a[turn], b[turn] = b[turn], a[turn].copy()
        abit[turn], bbit[turn] = bbit[turn], abit[turn].copy()
        low, shift = np.full(len(p), 1 << 6, np.uint64), 7
        for c in range(4):
            for e in (a, b):
                low |= e[:, c].astype(np.uint64) << np.uint64(shift)
                shift += 7
        low |= abit.astype(np.uint64) << np.uint64(63)
        high = bbit.astype(np.uint64) | index[:, 0] << np.uint64(1)
        for k in range(1, 16):
            high |= index[:, k] << np.uint64(4*k)
        out.append(np.stack([low, high], axis=1).astype('<u8').tobytes())
    return b''.join(out)


def decode(data, width, height):
    """Back to RGBA8, for the tests."""
    low, high = np.frombuffer(data, '<u8').reshape(-1, 2).T
    if not np.all(low & np.uint64(127) == 64):
        raise ValueError('Expected mode 6')
    get = lambda v, at, bits: ((v >> np.uint64(at)) & np.uint64((1 << bits)-1)).astype(np.int32)
    a, b = (np.stack([get(low, 7+14*c+7*e, 7)*2 for c in range(4)], axis=1) for e in (0, 1))
    a += get(low, 63, 1)[:, None]
    b += get(high, 0, 1)[:, None]
    index = np.stack([get(high, 1, 3)]+[get(high, 4*k, 4) for k in range(1, 16)], axis=1)
    w = WEIGHTS[index][..., None]
    texels = ((64-w)*a[:, None]+w*b[:, None]+32) >> 6
    rows, cols = max(1, height//4), max(1, width//4)
    return texels.reshape(rows, cols, 4, 4, 4).transpose(0, 2, 1, 3, 4).reshape(rows*4, cols*4, 4)[:height, :width].astype(np.uint8)

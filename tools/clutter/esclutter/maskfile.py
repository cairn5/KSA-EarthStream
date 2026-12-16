"""ESCM clutter mask files (docs/format.md section 3b).

Layout, all integers little-endian:

    offset 0   magic "ESCM"
    offset 4   uint32 version (1)
    offset 8   uint32 face, level, x0, y0, width, height, channels (2)
    offset 36  zlib (RFC 1950) stream of height rows x width texels x channels bytes,
               row 0 = smallest v, texel (i, j) centred at u = (x0 + i + 0.5) / (240 * 2^level),
               v = (y0 + j + 0.5) / (240 * 2^level).

Channel 0 (R) is vegetation density 0..255, channel 1 (G) imagery coverage 0..255.
"""
from __future__ import annotations

import os
import struct
import zlib
from dataclasses import dataclass

import numpy as np

MAGIC = b"ESCM"
VERSION = 1
HEADER = struct.Struct("<4s8I")
CHANNELS = 2
MAX_DIM = 16384  # Vulkan's guaranteed-ish 2D image limit on desktop GPUs; the runtime refuses larger


@dataclass
class Mask:
    face: int
    level: int
    x0: int
    y0: int
    data: np.ndarray  # (height, width, 2) uint8

    @property
    def width(self) -> int:
        return int(self.data.shape[1])

    @property
    def height(self) -> int:
        return int(self.data.shape[0])


def write_mask(path: str, mask: Mask, level: int = 9) -> int:
    """Write atomically (temp file + replace). Returns the file size in bytes."""
    d = np.ascontiguousarray(mask.data, dtype=np.uint8)
    if d.ndim != 3 or d.shape[2] != CHANNELS:
        raise ValueError(f"mask data must be (h, w, {CHANNELS}) uint8, got {d.shape}")
    if not (0 <= mask.face < 6 and 0 <= mask.level <= 27):
        raise ValueError(f"bad face/level {mask.face}/{mask.level}")
    if not (0 < d.shape[0] <= MAX_DIM and 0 < d.shape[1] <= MAX_DIM):
        raise ValueError(f"mask {d.shape[1]}x{d.shape[0]} exceeds {MAX_DIM}")
    edge = 240 << mask.level
    if mask.x0 < 0 or mask.y0 < 0 or mask.x0 + d.shape[1] > edge or mask.y0 + d.shape[0] > edge:
        raise ValueError("mask rectangle leaves the face")
    head = HEADER.pack(MAGIC, VERSION, mask.face, mask.level, mask.x0, mask.y0, d.shape[1], d.shape[0], CHANNELS)
    body = zlib.compress(d.tobytes(), level)
    tmp = path + ".tmp"
    with open(tmp, "wb") as f:
        f.write(head)
        f.write(body)
    os.replace(tmp, path)
    return len(head) + len(body)


def read_mask(path: str) -> Mask:
    with open(path, "rb") as f:
        raw = f.read()
    if len(raw) < HEADER.size:
        raise ValueError(f"{path}: too short")
    magic, version, face, level, x0, y0, w, h, ch = HEADER.unpack_from(raw, 0)
    if magic != MAGIC or version != VERSION or ch != CHANNELS:
        raise ValueError(f"{path}: not an ESCM v1 two-channel mask")
    body = zlib.decompress(raw[HEADER.size:])
    if len(body) != w * h * ch:
        raise ValueError(f"{path}: payload {len(body)} bytes, expected {w * h * ch}")
    return Mask(face, level, x0, y0, np.frombuffer(body, np.uint8).reshape(h, w, ch).copy())


def mask_name(level: int) -> str:
    return f"clutter_L{level}.esmk"

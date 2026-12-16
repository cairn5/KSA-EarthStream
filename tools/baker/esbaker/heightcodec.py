"""Texel code h22c10 (design 09, section 3.2): one little-endian uint32 per page texel.

Bits 0-21 hold code22, height = (code22 - 2,200,000) * 0.005 m; bits 22-31 hold coverage 0..1023.
Written independently of the C# twin (HeightCodec.cs); the two are tied by the golden vectors only.
"""
from __future__ import annotations

import numpy as np

STEP_M = 0.005
ZERO_CODE = 2_200_000
MAX_CODE22 = (1 << 22) - 1
COV_MAX = 1023

# (height m, coverage, bytes in file order), design 3.2.
GOLDEN = (
    (2.67, 1.0, bytes.fromhex("D693E1FF")),
    (-0.30, 0.5, bytes.fromhex("84912180")),
    (0.0, 0.0, bytes.fromhex("C0912100")),
)


def height_to_code(h) -> np.ndarray:
    code = np.floor(np.asarray(h, np.float64) / STEP_M + 0.5) + ZERO_CODE
    return np.clip(code, 0, MAX_CODE22).astype(np.uint32)


def code_to_height(code22) -> np.ndarray:
    return (np.asarray(code22, np.int64) - ZERO_CODE).astype(np.float64) * STEP_M


def coverage_to_code(c, dither=None) -> np.ndarray:
    """floor(c * 1023 + 0.5), or floor(c * 1023 + u) with u in [0, 1) when a dither is given."""
    u = 0.5 if dither is None else np.asarray(dither, np.float64)
    return np.clip(np.floor(np.asarray(c, np.float64) * COV_MAX + u), 0, COV_MAX).astype(np.uint32)


def encode(h, c, dither=None) -> np.ndarray:
    """Heights (m) and coverage (0..1), same shape -> uint8 array of shape (..., 4), bytes in file order."""
    word = height_to_code(h) | (coverage_to_code(c, dither) << np.uint32(22))
    return np.ascontiguousarray(word.astype("<u4")).view(np.uint8).reshape(word.shape + (4,))


def words(rgba: np.ndarray) -> np.ndarray:
    a = np.ascontiguousarray(rgba, np.uint8)
    return a.view("<u4").reshape(a.shape[:-1]).astype(np.uint32)


def decode(rgba: np.ndarray):
    """uint8 (..., 4) -> (height m float64, coverage code 0..1023 uint32)."""
    w = words(rgba)
    return code_to_height(w & np.uint32(MAX_CODE22)), (w >> np.uint32(22)).astype(np.uint32)


def code22(rgba: np.ndarray) -> np.ndarray:
    return (words(rgba) & np.uint32(MAX_CODE22)).astype(np.int64)

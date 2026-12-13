"""Transfer functions and tone curves.

All filtering happens in linear light on premultiplied RGBA; these functions convert
source values into that domain and the filtered result back to 8-bit page texels.
"""
from __future__ import annotations

import numpy as np


def srgb_to_linear(c):
    """sRGB-encoded [0, 1] -> linear [0, 1] (IEC 61966-2-1 piecewise curve)."""
    c = np.asarray(c, dtype=np.float32)
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4).astype(np.float32)


def linear_to_srgb(c):
    c = np.clip(np.asarray(c, dtype=np.float32), 0.0, 1.0)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * np.power(c, 1.0 / 2.4) - 0.055).astype(np.float32)


# 8-bit sRGB decode table: cheaper than evaluating the power curve per pixel.
SRGB8_TO_LINEAR = srgb_to_linear(np.arange(256, dtype=np.float32) / 255.0)


def gamma_to_linear(c, gamma: float):
    return np.power(np.clip(np.asarray(c, dtype=np.float32), 0.0, 1.0), gamma).astype(np.float32)


def linear_to_gamma(c, gamma: float):
    return np.power(np.clip(np.asarray(c, dtype=np.float32), 0.0, 1.0), 1.0 / gamma).astype(np.float32)


def quantise8(c):
    """[0, 1] float -> uint8 with round-to-nearest."""
    return np.clip(np.rint(np.asarray(c, dtype=np.float32) * 255.0), 0, 255).astype(np.uint8)


def reflectance_tone(refl, gain: float, black: float, knee: float, exposure_gamma: float):
    """Surface reflectance -> display-linear value in [0, 1] for a true-colour image.

    reflectance is already linear light, so this is a camera-style exposure:
      1. subtract a small `black` offset (Rayleigh haze in the blue band is the usual reason),
      2. multiply by `gain` (exposure),
      3. optional `exposure_gamma` < 1 lifts the dark vegetation and water-edge tones,
      4. above `knee` roll off smoothly towards 1 instead of clipping, so bright sand,
         salt flats and concrete keep their texture.
    The caller then encodes with linear_to_srgb, which supplies the display gamma.
    """
    x = np.maximum(np.asarray(refl, dtype=np.float32) - black, 0.0) * gain
    if exposure_gamma != 1.0:
        x = np.power(x, exposure_gamma)
    over = x > knee
    if np.any(over):
        head = 1.0 - knee
        x = np.where(over, knee + head * np.tanh((x - knee) / head), x)
    return x.astype(np.float32)


def apply_lut(values, lut_in, lut_out):
    """Monotone piecewise-linear remap per channel. values (..., C); lut_* (C, N)."""
    out = np.empty_like(values)
    for ch in range(values.shape[-1]):
        out[..., ch] = np.interp(values[..., ch], lut_in[ch], lut_out[ch])
    return out

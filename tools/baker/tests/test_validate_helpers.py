"""The shift estimator used by the real-imagery checks."""
import numpy as np
import pytest
from scipy import ndimage

from esbaker.validate import ncc_shift


@pytest.mark.parametrize("dx,dy", [(0, 0), (3, -2), (-5, 4)])
def test_ncc_shift_recovers_a_known_offset(dx, dy):
    rng = np.random.default_rng(1)
    b = ndimage.gaussian_filter(rng.random((96, 96)), 1.5)
    a = np.roll(b, (dy, dx), axis=(0, 1))     # a[y + dy, x + dx] == b[y, x]
    ex, ey, score = ncc_shift(a, b, 8)
    assert ex == pytest.approx(dx, abs=0.15) and ey == pytest.approx(dy, abs=0.15) and score > 0.95

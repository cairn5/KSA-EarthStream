import numpy as np
from .facility import point
from .materials import AMPLITUDE, ROUGH, bake, normals, render


def test_material_grid_alignment():
    assert point(0,0,4) == (2048,1792)
    assert point(-512,448,4) == (0,0)


def test_height_gradient_is_east_north_and_unit_length():
    y,x = np.indices((8,8),dtype=np.float32)
    n = normals(.25*(x+y),.25)
    assert np.allclose(n, np.array([-1,1,1])/np.sqrt(3))
    assert np.allclose(np.linalg.norm(n,axis=-1),1)


def test_bounded_cosmetic_materials():
    ids = np.repeat(np.arange(5),12).reshape(5,12)
    rgb = np.full((5,12,3),130,np.float32)
    ai = np.zeros(ids.shape,np.float32)
    ai[:,6:] = 255
    mapped = np.ones(ids.shape,bool)
    color,r,z = bake(rgb,ai,ids,mapped,45)
    assert not z[0].any()
    assert np.all(r[0] == ROUGH[0])
    assert np.all(abs(z) <= AMPLITUDE[ids])
    assert np.all((r > 0) & (r < 1))
    assert np.array_equal(z,bake(rgb,ai,ids,mapped,45)[2])
    assert render(color,normals(z,.25),r).shape == rgb.shape

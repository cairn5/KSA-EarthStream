"""The stock Earth colour map as a colour reference (research 04 section 4.3).

Earth_Diffuse.ktx2 is BC7 sRGB, 4096^2 x 6 faces, zstd-supercompressed. The venv has no zstd
module, so the file is opened through the game's own libktx build (Ktx.dll, read only), whose
exports carry a "1" suffix (ktxTexture2_CreateFromNamedFile1 ...). Loading with the image-data
flag inflates the levels; the wanted mips are then decoded with Pillow's BC7 decoder and written out
as sRGB PNGs under the work folder (mip 0, about 2.4 km texels, is the level the game samples at
low altitude: the open-sea fill fades to it; mips 2 and 3 feed the Landsat <- stock gain). Nothing
from the game is shipped: only fields derived from it (a low-pass gain field, the fill's target
colour along the Starbase coast) end up in the pages.

The dump is indexed like format.md's faces: image column = u, image row = v (row 0 = smallest v).
`orientation_scores` checks that against Landsat's land mask (stock_test / pytest), because KTX
face order and Vulkan cube sampling have to agree with DirectionToCubemap for this to be right.
"""
from __future__ import annotations

import ctypes as C
import os

import numpy as np

from . import colour, cubemap

GAME_DIR = r"C:\Program Files\Ahwoo\Games\Kitten Space Agency"
DIFFUSE = os.path.join("Content", "Core", "Textures", "Earth_Diffuse.ktx2")
VK_FORMAT_BC7_SRGB_BLOCK = 146
KTX_TEXTURE_CREATE_LOAD_IMAGE_DATA_BIT = 1


def stock_dir(work_root: str) -> str:
    return os.path.join(os.path.dirname(work_root.rstrip("/\\")), "stock")


def face_path(work_root: str, mip: int, face: int) -> str:
    return os.path.join(stock_dir(work_root), f"earth_diffuse_m{mip}_f{face}.png")


def dump(work_root: str, mips=(0, 2, 3), game_dir: str = GAME_DIR) -> list[str]:
    from PIL import Image
    dll = C.CDLL(os.path.join(game_dir, "Ktx.dll"))
    create = dll.ktxTexture2_CreateFromNamedFile1
    create.argtypes = [C.c_char_p, C.c_uint32, C.POINTER(C.c_void_p)]
    create.restype = C.c_int
    get_data = dll.ktxTexture_GetData1
    get_data.argtypes = [C.c_void_p]
    get_data.restype = C.c_void_p
    get_offset = dll.ktxTexture_GetImageOffset1
    get_offset.argtypes = [C.c_void_p, C.c_uint32, C.c_uint32, C.c_uint32, C.POINTER(C.c_size_t)]
    get_offset.restype = C.c_int
    get_size = dll.ktxTexture_GetImageSize1
    get_size.argtypes = [C.c_void_p, C.c_uint32]
    get_size.restype = C.c_size_t
    vk_format = dll.ktxTexture2_GetVkFormat1
    vk_format.argtypes = [C.c_void_p]
    vk_format.restype = C.c_uint32
    destroy = dll.ktxTexture_Destroy1
    destroy.argtypes = [C.c_void_p]
    destroy.restype = None

    tex = C.c_void_p()
    path = os.path.join(game_dir, DIFFUSE)
    rc = create(path.encode("mbcs"), KTX_TEXTURE_CREATE_LOAD_IMAGE_DATA_BIT, C.byref(tex))
    if rc != 0:
        raise RuntimeError(f"libktx could not open {path} (error {rc})")
    written = []
    try:
        fmt = vk_format(tex)
        if fmt != VK_FORMAT_BC7_SRGB_BLOCK:
            raise RuntimeError(f"Earth_Diffuse is vkFormat {fmt}, expected BC7_SRGB (146); the decoder needs updating")
        base = get_data(tex)
        os.makedirs(stock_dir(work_root), exist_ok=True)
        for m in mips:
            size = get_size(tex, m)
            n = 4096 >> m
            if size != n * n:
                raise RuntimeError(f"mip {m}: image size {size}, expected {n * n} bytes of BC7")
            for face in range(6):
                off = C.c_size_t()
                if get_offset(tex, m, 0, face, C.byref(off)) != 0:
                    raise RuntimeError(f"no image offset for mip {m} face {face}")
                data = C.string_at(base + off.value, size)
                im = Image.frombytes("RGBA", (n, n), data, "bcn", 7)
                p = face_path(work_root, m, face)
                im.convert("RGB").save(p)
                written.append(p)
    finally:
        destroy(tex)
    return written


class StockMap:
    """The dumped faces as linear-light float arrays, sampled bilinearly by lat/lon."""

    def __init__(self, work_root: str, mip: int = 2, variant: int = 0):
        from PIL import Image
        self.faces = []
        for f in range(6):
            p = face_path(work_root, mip, f)
            if not os.path.exists(p):
                raise FileNotFoundError(f"{p} missing; run `bake.py stock` first")
            with Image.open(p) as im:
                a = np.asarray(im.convert("RGB"))
            self.faces.append(colour.SRGB8_TO_LINEAR[a])
        self.n = self.faces[0].shape[0]
        self.variant = variant

    def sample_linear(self, lat, lon) -> np.ndarray:
        from .fields import bilinear
        lat = np.asarray(lat, np.float64)
        f, u, v = cubemap.latlon_to_face_uv(lat.ravel(), np.asarray(lon, np.float64).ravel())
        u, v = apply_variant(u, v, self.variant)
        out = np.zeros((lat.size, 3), np.float32)
        for face in np.unique(f):
            m = f == face
            out[m] = bilinear(self.faces[int(face)], u[m] * self.n - 0.5, v[m] * self.n - 0.5, 0.0)
        return out.reshape(lat.shape + (3,))


def apply_variant(u, v, variant: int):
    """The 8 flips/swaps of a face's (u, v): bit 0 flips u, bit 1 flips v, bit 2 swaps them."""
    if variant & 1:
        u = 1.0 - u
    if variant & 2:
        v = 1.0 - v
    if variant & 4:
        u, v = v, u
    return u, v


def stock_land(rgb_lin: np.ndarray) -> np.ndarray:
    """Stock texels that are land: stock water is a very dark blue (about sRGB 0, 4, 19)."""
    luma = rgb_lin @ np.array([0.2126, 0.7152, 0.0722], np.float32)
    return (luma > 0.008) & (rgb_lin[..., 2] < 4.0 * np.maximum(rgb_lin[..., 0], 1e-4))


def orientation_scores(work_root: str, lat, lon, land_ref: np.ndarray, mip: int = 2) -> list[float]:
    """IoU of `land_ref` (e.g. Landsat valid) with stock land, for each of the 8 uv variants."""
    scores = []
    for variant in range(8):
        sm = StockMap(work_root, mip, variant)
        land = stock_land(sm.sample_linear(lat, lon))
        inter = np.logical_and(land, land_ref).sum()
        union = np.logical_or(land, land_ref).sum()
        scores.append(float(inter / max(union, 1)))
    return scores

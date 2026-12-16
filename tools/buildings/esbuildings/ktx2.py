"""A minimal KTX2 writer and reader for uncompressed RGBA8 textures with a full mip chain.

Written from the Khronos KTX 2.0 specification (file layout, level index, Basic Data Format Descriptor). Only what
the building materials need: one 2D image, one layer, one face, VK_FORMAT_R8G8B8A8_UNORM, no supercompression.

The game loads textures through Brutal.TextureApi (libktx underneath) and binds them as UNORM; its mesh shaders
apply gammaToLinear to the diffuse themselves, so a diffuse is stored sRGB-encoded in a UNORM format, as the stock
textures are (research 06 §5.1).
"""

from __future__ import annotations

import struct
from pathlib import Path

import numpy as np

IDENTIFIER = bytes([0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A])
VK_FORMAT_R8G8B8A8_UNORM = 37

# Data Format Descriptor constants (Khronos Data Format Specification 1.3, basic descriptor block).
KHR_DF_MODEL_RGBSDA = 1
KHR_DF_PRIMARIES_BT709 = 1
KHR_DF_TRANSFER_LINEAR = 1
KHR_DF_CHANNEL_R, KHR_DF_CHANNEL_G, KHR_DF_CHANNEL_B, KHR_DF_CHANNEL_A = 0, 1, 2, 15


def _dfd_rgba8() -> bytes:
    samples = []
    for i, channel in enumerate((KHR_DF_CHANNEL_R, KHR_DF_CHANNEL_G, KHR_DF_CHANNEL_B, KHR_DF_CHANNEL_A)):
        bit_offset, bit_length = 8 * i, 8 - 1
        word0 = bit_offset | (bit_length << 16) | (channel << 24)
        samples.append(struct.pack("<IIII", word0, 0, 0, 255))
    block_size = 24 + 16 * len(samples)
    header = struct.pack("<II", 0, 2 | (block_size << 16))           # vendor 0, type 0; version 2, size
    header += struct.pack("<BBBB", KHR_DF_MODEL_RGBSDA, KHR_DF_PRIMARIES_BT709, KHR_DF_TRANSFER_LINEAR, 0)
    header += struct.pack("<BBBB", 0, 0, 0, 0)                          # texel block 1x1x1x1 (stored minus one)
    header += bytes([4, 0, 0, 0, 0, 0, 0, 0])                           # bytesPlane0 = 4
    block = header + b"".join(samples)
    assert len(block) == block_size
    return struct.pack("<I", 4 + len(block)) + block


def _kvd(pairs: dict[str, str]) -> bytes:
    out = bytearray()
    for key in sorted(pairs):
        kv = key.encode("utf-8") + b"\x00" + pairs[key].encode("utf-8") + b"\x00"
        out += struct.pack("<I", len(kv)) + kv
        out += b"\x00" * ((-len(kv)) % 4)
    return bytes(out)


def write_ktx2_rgba8(path: Path, levels: list[np.ndarray], writer: str = "EarthStream tools/buildings") -> int:
    """Write mip levels (level 0 first, each H x W x 4 uint8, each half the previous) as KTX2. Returns bytes."""
    if not levels:
        raise ValueError("no levels")
    h0, w0 = levels[0].shape[:2]
    for k, lv in enumerate(levels):
        want = (max(1, h0 >> k), max(1, w0 >> k), 4)
        if lv.shape != want or lv.dtype != np.uint8:
            raise ValueError(f"level {k} is {lv.shape} {lv.dtype}, expected {want} uint8")
    n = len(levels)
    header_size = 12 + 4 * 9 + 4 * 4 + 8 * 2        # identifier, 9 u32 fields, dfd/kvd offsets, sgd offset/length
    index_size = 24 * n
    dfd = _dfd_rgba8()
    kvd = _kvd({"KTXwriter": writer, "KTXorientation": "rd"})
    dfd_offset = header_size + index_size
    kvd_offset = dfd_offset + len(dfd)
    data_start = kvd_offset + len(kvd)
    data_start += (-data_start) % 16
    # Level data is stored smallest first; every level starts on a 4-byte boundary (lcm of texel size 4 and 4).
    offsets = [0] * n
    blob = bytearray()
    for k in reversed(range(n)):
        blob += b"\x00" * ((-(data_start + len(blob))) % 4)
        offsets[k] = data_start + len(blob)
        blob += np.ascontiguousarray(levels[k]).tobytes()
    out = bytearray()
    out += IDENTIFIER
    out += struct.pack("<IIIIIIIII", VK_FORMAT_R8G8B8A8_UNORM, 1, w0, h0, 0, 0, 1, n, 0)
    out += struct.pack("<IIII", dfd_offset, len(dfd), kvd_offset if kvd else 0, len(kvd))
    out += struct.pack("<QQ", 0, 0)
    for k in range(n):
        size = levels[k].nbytes
        out += struct.pack("<QQQ", offsets[k], size, size)
    assert len(out) == dfd_offset
    out += dfd + kvd
    out += b"\x00" * (data_start - len(out))
    out += blob
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_bytes(bytes(out))
    tmp.replace(path)
    return len(out)


def read_ktx2_rgba8(path: Path) -> list[np.ndarray]:
    """Read back what write_ktx2_rgba8 wrote (tests and previews): the levels, level 0 first."""
    raw = Path(path).read_bytes()
    if raw[:12] != IDENTIFIER:
        raise ValueError("not a KTX2 file")
    fmt, type_size, w, h, depth, layers, faces, n, scheme = struct.unpack_from("<IIIIIIIII", raw, 12)
    if fmt != VK_FORMAT_R8G8B8A8_UNORM or scheme != 0 or faces != 1 or depth != 0:
        raise ValueError(f"unsupported KTX2: format {fmt}, supercompression {scheme}, faces {faces}, depth {depth}")
    n = max(n, 1)
    base = 12 + 36 + 16 + 16
    levels = []
    for k in range(n):
        off, size, _ = struct.unpack_from("<QQQ", raw, base + 24 * k)
        lh, lw = max(1, h >> k), max(1, w >> k)
        if size != lh * lw * 4:
            raise ValueError(f"level {k}: {size} bytes for {lw}x{lh}")
        levels.append(np.frombuffer(raw, dtype=np.uint8, count=size, offset=off).reshape(lh, lw, 4))
    return levels

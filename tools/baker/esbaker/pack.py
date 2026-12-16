"""ESPK pack files (docs/format.md section 3).

Layout, little-endian:
    0   "ESPK", uint32 version=1, uint32 pageCount, uint32 reserved
    16  index: pageCount x {uint64 key, uint64 offset, uint32 length, uint32 flags}, sorted by key
    ..  page blobs
`offset` is absolute from the start of the file.
"""
from __future__ import annotations

import os
import struct
import zlib
from dataclasses import dataclass
from typing import Callable, Iterable

import numpy as np

from .pages import PAGE_SIZE

MAGIC = b"ESPK"
VERSION = 1
HEADER = struct.Struct("<4sIII")
ENTRY = struct.Struct("<QQII")
FLAG_CONSTANT = 1

RAW_BYTES = PAGE_SIZE * PAGE_SIZE * 4


@dataclass(frozen=True)
class Entry:
    key: int
    offset: int
    length: int
    flags: int


def encode_page(rgba: np.ndarray, level: int = 6) -> tuple[bytes, int]:
    """RGBA8 page (256, 256, 4) -> (blob, flags). Uniform pages become 4-byte constants."""
    if rgba.shape != (PAGE_SIZE, PAGE_SIZE, 4) or rgba.dtype != np.uint8:
        raise ValueError(f"page must be uint8 (256,256,4), got {rgba.dtype} {rgba.shape}")
    flat = rgba.reshape(-1, 4)
    first = flat[0]
    if np.all(flat == first):
        return first.tobytes(), FLAG_CONSTANT
    return zlib.compress(np.ascontiguousarray(rgba).tobytes(), level), 0


def decode_page(blob: bytes, flags: int) -> np.ndarray:
    if flags & FLAG_CONSTANT:
        if len(blob) != 4:
            raise ValueError("constant page blob must be 4 bytes")
        return np.broadcast_to(np.frombuffer(blob, np.uint8), (PAGE_SIZE, PAGE_SIZE, 4)).copy()
    raw = zlib.decompress(blob)
    if len(raw) != RAW_BYTES:
        raise ValueError(f"page inflates to {len(raw)} bytes, expected {RAW_BYTES}")
    return np.frombuffer(raw, np.uint8).reshape(PAGE_SIZE, PAGE_SIZE, 4).copy()


class PackReader:
    """Random access to one pack. Use as a context manager."""

    def __init__(self, path: str):
        self.path = path
        self._f = open(path, "rb")
        magic, version, count, _ = HEADER.unpack(self._f.read(HEADER.size))
        if magic != MAGIC or version != VERSION:
            raise ValueError(f"{path}: not an ESPK v1 pack")
        raw = self._f.read(ENTRY.size * count)
        self.entries = [Entry(*ENTRY.unpack_from(raw, i * ENTRY.size)) for i in range(count)]
        self.by_key = {e.key: e for e in self.entries}
        keys = [e.key for e in self.entries]
        if keys != sorted(keys) or len(set(keys)) != len(keys):
            raise ValueError(f"{path}: index is not strictly sorted by key")

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()

    def close(self):
        self._f.close()

    def keys(self) -> list[int]:
        return [e.key for e in self.entries]

    def blob(self, key: int) -> tuple[bytes, int]:
        e = self.by_key[key]
        self._f.seek(e.offset)
        return self._f.read(e.length), e.flags

    def page(self, key: int) -> np.ndarray:
        return decode_page(*self.blob(key))


def write_pack(path: str, items: Iterable[tuple[int, int, int]], read_blob: Callable[[int], tuple[bytes, int]],
               before_replace: Callable[[], None] | None = None):
    """Write a pack atomically.

    `items` gives (key, length, flags) for every page; `read_blob(key)` returns the blob.
    Blobs are laid out in key order so neighbouring pages sit together on disk.
    `before_replace` runs after the temp file is complete and before it replaces `path`;
    use it to close readers of the old pack (Windows cannot replace an open file).
    Returns the file size in bytes.
    """
    items = sorted(items)
    if len({k for k, _, _ in items}) != len(items):
        raise ValueError("duplicate page keys")
    tmp = path + ".tmp"
    os.makedirs(os.path.dirname(path), exist_ok=True)
    offset = HEADER.size + ENTRY.size * len(items)
    with open(tmp, "wb") as f:
        f.write(HEADER.pack(MAGIC, VERSION, len(items), 0))
        for key, length, flags in items:
            f.write(ENTRY.pack(key, offset, length, flags))
            offset += length
        for key, length, flags in items:
            blob, fl = read_blob(key)
            if len(blob) != length or fl != flags:
                raise ValueError(f"blob for key {key:#x} changed between index and write")
            f.write(blob)
    if before_replace is not None:
        before_replace()
    os.replace(tmp, path)
    return os.path.getsize(path)

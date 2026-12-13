"""Reader for baked EarthStream pyramids (docs/format.md section 3) and a sampler that
renders them into any lon/lat grid, so baked pages can be compared against raw sources.
"""

import json
import os
import struct
import threading
import zlib
from collections import OrderedDict

import numpy as np

from . import cube
from .log import log

INDEX_DTYPE = np.dtype([("key", "<u8"), ("offset", "<u8"), ("length", "<u4"), ("flags", "<u4")])
HEADER = struct.Struct("<4sIII")
FLAG_CONSTANT = 1


class StalePack(Exception):
    """The pack on disk is no longer the one whose index we hold (rebaked, or mid-write)."""


def file_identity(st):
    # Nanosecond mtime: a same-size rebake within one second must still count as a change.
    return st.st_size, st.st_mtime_ns


def dir_signature(root):
    """Identity of a baked layer folder: every pack and layer.json/coverage.json, by size and
    ns mtime. Temp files the baker writes before its atomic replace are ignored."""
    parts = []
    for dirpath, _, files in os.walk(root):
        for fn in files:
            if fn.endswith(".pack") or fn in ("layer.json", "coverage.json"):
                p = os.path.join(dirpath, fn)
                try:
                    size, mtime = file_identity(os.stat(p))
                except OSError:
                    continue
                parts.append(f"{os.path.relpath(p, root)}:{size}:{mtime}")
    return "|".join(sorted(parts))


class PackFile:
    """One f<face>/L<level>.pack: header + sorted index, blobs read on demand."""

    def __init__(self, path):
        self.path = path
        with open(path, "rb") as f:
            self.identity = file_identity(os.fstat(f.fileno()))
            head = f.read(HEADER.size)
            if len(head) < HEADER.size:
                raise ValueError(f"{path}: truncated header")
            magic, version, count, _ = HEADER.unpack(head)
            if magic != b"ESPK":
                raise ValueError(f"{path}: bad magic {magic!r}")
            if version != 1:
                raise ValueError(f"{path}: unsupported pack version {version}")
            raw = f.read(count * INDEX_DTYPE.itemsize)
            if len(raw) < count * INDEX_DTYPE.itemsize:
                raise ValueError(f"{path}: truncated index")
            self.index = np.frombuffer(raw, dtype=INDEX_DTYPE)
        self.data_start = HEADER.size + count * INDEX_DTYPE.itemsize
        # format.md does not say whether offsets count from the file start or from the blob
        # area. A file-absolute offset can never point inside the header/index, so any offset
        # below data_start means the baker wrote blob-relative offsets.
        self.offset_base = 0
        if count and int(self.index["offset"].min()) < self.data_start:
            self.offset_base = self.data_start
        self._lock = threading.Lock()

    def __len__(self):
        return len(self.index)

    def find(self, key):
        i = int(np.searchsorted(self.index["key"], np.uint64(key)))
        if i < len(self.index) and int(self.index["key"][i]) == int(key):
            return self.index[i]
        return None

    def read_page(self, key):
        """(256, 256, 4) uint8 RGBA page, or None if the key is absent.

        Raises StalePack if the file was replaced since its index was read, or the blob does
        not decode: offsets from an old index would otherwise return garbage.
        """
        e = self.find(key)
        if e is None:
            return None
        try:
            # Opened per read and closed at once, so the baker can still replace the file.
            with self._lock, open(self.path, "rb") as f:
                if file_identity(os.fstat(f.fileno())) != self.identity:
                    raise StalePack(self.path)
                f.seek(self.offset_base + int(e["offset"]))
                blob = f.read(int(e["length"]))
        except FileNotFoundError as err:
            raise StalePack(self.path) from err
        if len(blob) != int(e["length"]):
            raise StalePack(self.path)
        if int(e["flags"]) & FLAG_CONSTANT:
            return np.broadcast_to(np.frombuffer(blob[:4], np.uint8), (cube.PAGE, cube.PAGE, 4))
        try:
            raw = zlib.decompress(blob)
            return np.frombuffer(raw, np.uint8).reshape(cube.PAGE, cube.PAGE, 4)
        except (zlib.error, ValueError) as err:
            raise StalePack(self.path) from err


class Pyramid:
    """Snapshot of a baked layer directory: layer.json plus f<face>/L<level>.pack files.

    `load_signature` is the folder identity taken *before* anything was read, so if the
    baker writes while we load, the next check sees a different folder and loads afresh.
    A Pyramid is never refreshed in place: a rebake means a new Pyramid (see
    sources.PyramidLayer), so its pack indexes and decoded pages can never outlive the bake
    they came from. `stale` is set when a read notices the files moved underneath it.
    """

    def __init__(self, root):
        self.root = root
        self.load_signature = dir_signature(root)
        self.stale = False
        with open(os.path.join(root, "layer.json"), encoding="utf-8") as f:
            self.meta = json.load(f)
        self.name = self.meta.get("name", os.path.basename(root))
        self.min_level = int(self.meta.get("minLevel", 0))
        self.max_level = int(self.meta.get("maxLevel", 18))
        self._packs = {}
        self._pages = OrderedDict()
        self._lock = threading.Lock()

    def pack(self, face, level):
        k = (int(face), int(level))
        with self._lock:
            if k in self._packs:
                return self._packs[k]
            p = os.path.join(self.root, f"f{face}", f"L{level}.pack")
            if not os.path.exists(p):
                self._packs[k] = None       # fine to remember: a new pack changes the signature
                return None
            try:
                pf = PackFile(p)
            except (OSError, ValueError, struct.error) as e:
                # Probably mid-write; do not remember the failure, let the layer re-check.
                self.stale = True
                log(f"pack {p} unreadable for now: {e}")
                return None
            self._packs[k] = pf
            return pf

    def page(self, face, level, py, px):
        key = int(cube.page_key(face, level, py, px))
        with self._lock:
            if key in self._pages:
                self._pages.move_to_end(key)
                return self._pages[key]
        pf = self.pack(face, level)
        try:
            img = pf.read_page(key) if pf is not None else None
        except StalePack:
            self.stale = True               # not cached: the next snapshot reads it properly
            return None
        with self._lock:
            self._pages[key] = img
            while len(self._pages) > 256:       # ~64 MB of decoded pages
                self._pages.popitem(last=False)
        return img

    def signature(self):
        """Folder identity as it is on disk now (compare with load_signature)."""
        return dir_signature(self.root)

    def sample(self, lon, lat, level):
        """Bilinearly sample RGBA at lon/lat arrays, starting at `level` and falling back to
        the finest available ancestor like the runtime does. Returns float32 (H, W, 4)."""
        face, u, v = cube.dir_to_face_uv(*cube.lonlat_to_dir(lon, lat))
        out = np.zeros(lon.shape + (4,), np.float32)
        todo = np.ones(lon.shape, bool)
        for lv in range(level, self.min_level - 1, -1):
            if not todo.any():
                break
            px, py, col, row = cube.page_coords(u, v, lv)
            idx = np.nonzero(todo)
            groups = np.stack([face[idx], py[idx], px[idx]], axis=1)
            for f, y, x in np.unique(groups, axis=0):
                img = self.page(f, lv, y, x)
                if img is None:
                    continue
                sel = todo & (face == f) & (py == y) & (px == x)
                out[sel] = _bilinear(img, col[sel], row[sel])
                todo &= ~sel
        return out


def _bilinear(img, col, row):
    c0 = np.clip(np.floor(col).astype(np.int64), 0, cube.PAGE - 2)
    r0 = np.clip(np.floor(row).astype(np.int64), 0, cube.PAGE - 2)
    fc = np.clip(col - c0, 0, 1)[:, None]
    fr = np.clip(row - r0, 0, 1)[:, None]
    im = img.astype(np.float32)
    top = im[r0, c0] * (1 - fc) + im[r0, c0 + 1] * fc
    bot = im[r0 + 1, c0] * (1 - fc) + im[r0 + 1, c0 + 1] * fc
    return top * (1 - fr) + bot * fr


def discover(pyramid_root):
    """All baked layers under pyramid_root (dirs with a readable layer.json)."""
    found = []
    if not os.path.isdir(pyramid_root):
        return found
    for name in sorted(os.listdir(pyramid_root)):
        d = os.path.join(pyramid_root, name)
        if os.path.isfile(os.path.join(d, "layer.json")):
            try:
                found.append(Pyramid(d))
            except (OSError, ValueError) as e:
                print(f"[viewer] skipping pyramid {d}: {e}")
    return found


def write_pack(path, pages):
    """Write a pack from {key: rgba(256,256,4) uint8 or 4-byte constant}. Test helper and a
    reference for the format; file-absolute offsets."""
    items = sorted(pages.items())
    blobs, flags = [], []
    for _, img in items:
        a = np.asarray(img, np.uint8)
        if a.size == 4:
            blobs.append(a.tobytes())
            flags.append(FLAG_CONSTANT)
        else:
            blobs.append(zlib.compress(a.tobytes(), 6))
            flags.append(0)
    index = np.zeros(len(items), INDEX_DTYPE)
    off = HEADER.size + len(items) * INDEX_DTYPE.itemsize
    for i, ((key, _), blob) in enumerate(zip(items, blobs)):
        index[i] = (key, off, len(blob), flags[i])
        off += len(blob)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(HEADER.pack(b"ESPK", 1, len(items), 0))
        f.write(index.tobytes())
        for b in blobs:
            f.write(b)

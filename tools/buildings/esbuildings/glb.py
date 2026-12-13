"""Minimal glb writer for one mesh, one primitive, one material.

The game reads POSITION, NORMAL and TEXCOORD_0 per primitive and ignores node
transforms (KSAsource.cs MeshReference.Load ~106515 and GltfUtils.LoadMeshAssetForPrim),
and a MeshAtlas names each MeshReference after its glTF mesh name, so the mesh name
must be unique across everything the game loads.
"""

from __future__ import annotations

from pathlib import Path

import numpy as np
import pygltflib as g

ARRAY_BUFFER = 34962
ELEMENT_ARRAY_BUFFER = 34963


def write_glb(path: Path, mesh_name: str, material_name: str, positions: np.ndarray, normals: np.ndarray,
              uvs: np.ndarray, triangles: np.ndarray, generator: str = "EarthStream buildings") -> int:
    """Write the mesh and return the file size in bytes."""
    pos = np.ascontiguousarray(positions, dtype=np.float32)
    nrm = np.ascontiguousarray(normals, dtype=np.float32)
    uv = np.ascontiguousarray(uvs, dtype=np.float32)
    idx = np.asarray(triangles).reshape(-1)
    if len(pos) and idx.max() >= len(pos):
        raise ValueError("triangle index out of range")
    if len(pos) <= 65535:
        idx = np.ascontiguousarray(idx, dtype=np.uint16)
        idx_type = g.UNSIGNED_SHORT
    else:
        idx = np.ascontiguousarray(idx, dtype=np.uint32)
        idx_type = g.UNSIGNED_INT

    blobs = [pos.tobytes(), nrm.tobytes(), uv.tobytes(), idx.tobytes()]
    views, offset, data = [], 0, bytearray()
    for k, b in enumerate(blobs):
        pad = (-len(data)) % 4
        data += b"\x00" * pad
        offset = len(data)
        data += b
        views.append(g.BufferView(buffer=0, byteOffset=offset, byteLength=len(b),
                                  target=ELEMENT_ARRAY_BUFFER if k == 3 else ARRAY_BUFFER))
    data += b"\x00" * ((-len(data)) % 4)

    accessors = [
        g.Accessor(bufferView=0, componentType=g.FLOAT, count=len(pos), type=g.VEC3,
                   min=pos.min(axis=0).tolist() if len(pos) else [0, 0, 0],
                   max=pos.max(axis=0).tolist() if len(pos) else [0, 0, 0]),
        g.Accessor(bufferView=1, componentType=g.FLOAT, count=len(nrm), type=g.VEC3),
        g.Accessor(bufferView=2, componentType=g.FLOAT, count=len(uv), type=g.VEC2),
        g.Accessor(bufferView=3, componentType=idx_type, count=len(idx), type=g.SCALAR),
    ]
    gltf = g.GLTF2(
        asset=g.Asset(version="2.0", generator=generator),
        scene=0,
        scenes=[g.Scene(nodes=[0])],
        nodes=[g.Node(mesh=0, name=mesh_name)],
        meshes=[g.Mesh(name=mesh_name, primitives=[g.Primitive(
            attributes=g.Attributes(POSITION=0, NORMAL=1, TEXCOORD_0=2), indices=3, material=0, mode=g.TRIANGLES)])],
        materials=[g.Material(name=material_name, doubleSided=False,
                              pbrMetallicRoughness=g.PbrMetallicRoughness(
                                  baseColorFactor=[0.8, 0.8, 0.78, 1.0], metallicFactor=0.0, roughnessFactor=0.8))],
        accessors=accessors,
        bufferViews=views,
        buffers=[g.Buffer(byteLength=len(data))],
    )
    gltf.set_binary_blob(bytes(data))
    path.parent.mkdir(parents=True, exist_ok=True)
    gltf.save_binary(str(path))
    return path.stat().st_size


def read_glb(path: Path):
    """Read back positions, normals, uvs and triangles (for previews and tests)."""
    gltf = g.GLTF2().load_binary(str(path))
    blob = gltf.binary_blob()
    prim = gltf.meshes[0].primitives[0]

    def acc(i, dtype, width):
        a = gltf.accessors[i]
        v = gltf.bufferViews[a.bufferView]
        start = (v.byteOffset or 0) + (a.byteOffset or 0)
        arr = np.frombuffer(blob, dtype=dtype, count=a.count * width, offset=start)
        return arr.reshape(a.count, width) if width > 1 else arr

    pos = acc(prim.attributes.POSITION, np.float32, 3)
    nrm = acc(prim.attributes.NORMAL, np.float32, 3)
    uv = acc(prim.attributes.TEXCOORD_0, np.float32, 2)
    ia = gltf.accessors[prim.indices]
    idx = acc(prim.indices, np.uint16 if ia.componentType == g.UNSIGNED_SHORT else np.uint32, 1)
    return pos, nrm, uv, idx.reshape(-1, 3).astype(np.int64), gltf.meshes[0].name


def write_glb_meshes(path: Path, meshes: list, material_name: str, extras: dict | None = None,
                     generator: str = "EarthStream buildings merge") -> int:
    """Write several meshes into one glb and return the file size in bytes.

    `meshes` is a list of (name, positions, normals, uvs, triangles). Each mesh gets one primitive with
    POSITION (with min/max, which the game reads for its bounds), NORMAL, TEXCOORD_0 and uint32 indices
    (the game's interleaved path always uses 32-bit indices), all sharing material 0, and one node of its
    own with no transform (the game ignores node transforms anyway).
    """
    data = bytearray()
    views, accessors, gl_meshes, nodes = [], [], [], []

    def add_view(blob: bytes, target: int) -> int:
        data.extend(b"\x00" * ((-len(data)) % 4))
        views.append(g.BufferView(buffer=0, byteOffset=len(data), byteLength=len(blob), target=target))
        data.extend(blob)
        return len(views) - 1

    for name, positions, normals, uvs, triangles in meshes:
        pos = np.ascontiguousarray(positions, dtype=np.float32)
        nrm = np.ascontiguousarray(normals, dtype=np.float32)
        uv = np.ascontiguousarray(uvs, dtype=np.float32)
        idx = np.ascontiguousarray(np.asarray(triangles).reshape(-1), dtype=np.uint32)
        if len(pos) == 0 or len(idx) == 0:
            raise ValueError(f"mesh {name} is empty")
        if idx.max() >= len(pos):
            raise ValueError(f"mesh {name}: triangle index out of range")
        if not (len(nrm) == len(uv) == len(pos)):
            raise ValueError(f"mesh {name}: attribute counts differ")
        base = len(accessors)
        accessors.append(g.Accessor(bufferView=add_view(pos.tobytes(), ARRAY_BUFFER), componentType=g.FLOAT,
                                    count=len(pos), type=g.VEC3, min=pos.min(axis=0).tolist(),
                                    max=pos.max(axis=0).tolist()))
        accessors.append(g.Accessor(bufferView=add_view(nrm.tobytes(), ARRAY_BUFFER), componentType=g.FLOAT,
                                    count=len(nrm), type=g.VEC3))
        accessors.append(g.Accessor(bufferView=add_view(uv.tobytes(), ARRAY_BUFFER), componentType=g.FLOAT,
                                    count=len(uv), type=g.VEC2))
        accessors.append(g.Accessor(bufferView=add_view(idx.tobytes(), ELEMENT_ARRAY_BUFFER),
                                    componentType=g.UNSIGNED_INT, count=len(idx), type=g.SCALAR))
        gl_meshes.append(g.Mesh(name=name, primitives=[g.Primitive(
            attributes=g.Attributes(POSITION=base, NORMAL=base + 1, TEXCOORD_0=base + 2), indices=base + 3,
            material=0, mode=g.TRIANGLES)]))
        nodes.append(g.Node(mesh=len(gl_meshes) - 1, name=name))
    data.extend(b"\x00" * ((-len(data)) % 4))

    gltf = g.GLTF2(
        asset=g.Asset(version="2.0", generator=generator),
        scene=0,
        scenes=[g.Scene(nodes=list(range(len(nodes))))],
        nodes=nodes,
        meshes=gl_meshes,
        materials=[g.Material(name=material_name, doubleSided=False,
                              pbrMetallicRoughness=g.PbrMetallicRoughness(
                                  baseColorFactor=[0.8, 0.8, 0.78, 1.0], metallicFactor=0.0, roughnessFactor=0.8))],
        accessors=accessors,
        bufferViews=views,
        buffers=[g.Buffer(byteLength=len(data))],
        extras=extras or {},
    )
    gltf.set_binary_blob(bytes(data))
    path.parent.mkdir(parents=True, exist_ok=True)
    gltf.save_binary(str(path))
    return path.stat().st_size


def read_glb_meshes(path: Path) -> list:
    """Read every mesh of a glb back: [(name, positions, normals, uvs, triangles, primitive_count, index_bytes)]."""
    gltf = g.GLTF2().load_binary(str(path))
    blob = gltf.binary_blob()

    def acc(i, dtype, width):
        a = gltf.accessors[i]
        v = gltf.bufferViews[a.bufferView]
        start = (v.byteOffset or 0) + (a.byteOffset or 0)
        arr = np.frombuffer(blob, dtype=dtype, count=a.count * width, offset=start)
        return arr.reshape(a.count, width) if width > 1 else arr

    out = []
    for m in gltf.meshes:
        prim = m.primitives[0]
        ia = gltf.accessors[prim.indices]
        idx_dtype = {g.UNSIGNED_SHORT: np.uint16, g.UNSIGNED_INT: np.uint32}[ia.componentType]
        out.append((m.name, acc(prim.attributes.POSITION, np.float32, 3), acc(prim.attributes.NORMAL, np.float32, 3),
                    acc(prim.attributes.TEXCOORD_0, np.float32, 2),
                    acc(prim.indices, idx_dtype, 1).reshape(-1, 3).astype(np.int64), len(m.primitives),
                    np.dtype(idx_dtype).itemsize))
    return out

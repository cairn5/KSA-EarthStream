"""Makes every plant asset of mod/: BiomePlants.glb, its textures (KTX2) and BiomePlantsAssets.xml.

    python tools/biomes/plants/build_plants.py [--preview DIR]

Needs numpy, scipy, pillow and (for small files) zstandard. No graphics card, about a minute on one core. Same input, same
output: every random number is seeded. Everything is drawn by these scripts, so there is no outside licence to carry.
"""
import argparse
import json
import pickle
import struct
from pathlib import Path

import numpy as np

import cards
import ktx2
import leaves
from plants import PLANTS, build

MOD = Path(__file__).resolve().parents[3] / "mod"
MESHES, TEXTURES = "Meshes/Biomes", "Textures/Biomes"
PREFIX = "EarthStream_"
# Pixels, trees and shrubs. The third model is cheap (about 260 triangles) and looks far better than the cards, which are for
# what is less than 60 px tall: beyond about 200 m for a tree.
SCREEN = {True: (400, 200, 60, 30, 0.001), False: (300, 150, 40, 20, 0.001)}


def glb(path, objects):
    """objects: {plant: [4 meshes]}. One node per plant with a child per level, as the game's own asset tool expects."""
    buf, views, accessors, meshes, nodes, roots = bytearray(), [], [], [], [], []

    def accessor(a, kind, target, bounds=False):
        buf.extend(b"\0" * (-len(buf) % 4))
        views.append({"buffer": 0, "byteOffset": len(buf), "byteLength": a.nbytes, "target": target})
        buf.extend(a.tobytes())
        d = {"bufferView": len(views) - 1, "componentType": 5123 if a.dtype == np.uint16 else 5126, "count": a.size if kind == "SCALAR" else len(a), "type": kind}
        if bounds:
            d |= {"min": [float(v) for v in a.min(0)], "max": [float(v) for v in a.max(0)]}
        accessors.append(d)
        return len(accessors) - 1

    for plant, lods in objects.items():
        kids = []
        for k, (pos, nrm, uv, tri) in enumerate(lods):
            assert len(pos) < 65536
            side = np.cross(nrm, (0, 0, 1.0))
            side = np.where(np.linalg.norm(side, axis=1, keepdims=True) < 1e-3, (1.0, 0, 0), side)
            tangent = np.hstack([side / np.linalg.norm(side, axis=1, keepdims=True), np.ones((len(pos), 1))]).astype(np.float32)
            name = f"{PREFIX}{plant}_Lod{k}"
            meshes.append({"name": name, "primitives": [{
                "attributes": {"POSITION": accessor(pos, "VEC3", 34962, True), "NORMAL": accessor(nrm, "VEC3", 34962),
                               "TANGENT": accessor(tangent, "VEC4", 34962), "TEXCOORD_0": accessor(uv, "VEC2", 34962)},
                "indices": accessor(tri.astype(np.uint16).ravel(), "SCALAR", 34963), "material": 0 if k < 3 else 1}]})
            nodes.append({"name": name, "mesh": len(meshes) - 1})
            kids.append(len(nodes) - 1)
        nodes.append({"name": PREFIX + plant, "children": kids, "extras": {"lodScreenSizes": list(SCREEN[PLANTS[plant][2]])}})
        roots.append(len(nodes) - 1)
    buf.extend(b"\0" * (-len(buf) % 4))
    doc = {"asset": {"version": "2.0", "generator": "EarthStream tools/biomes/plants"}, "scene": 0, "scenes": [{"nodes": roots}],
           "nodes": nodes, "meshes": meshes, "accessors": accessors, "bufferViews": views, "buffers": [{"byteLength": len(buf)}],
           "materials": [{"name": PREFIX + m, "doubleSided": True, "alphaMode": "MASK", "alphaCutoff": 0.5} for m in ("Foliage", "Cards")]}
    js = json.dumps(doc, separators=(",", ":")).encode()
    js += b" " * (-len(js) % 4)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(struct.pack("<4sIIII", b"glTF", 2, 28 + len(js) + len(buf), len(js), 0x4E4F534A) + js + struct.pack("<II", len(buf), 0x004E4942) + buf)


def xml(path):
    out = ['<?xml version="1.0" encoding="utf-8"?>',
           "<!-- Written by tools/biomes/plants/build_plants.py. See docs/research/12-biome-plants.md. -->", "<Assets>",
           f'  <MeshAtlas Id="{PREFIX}BiomePlants" Path="{MESHES}/BiomePlants.glb" HostOnly="true" />']
    for t in ("Foliage_Diffuse", "Foliage_Opacity", "Cards_Diffuse", "Cards_Opacity", "Flat_Normal", "Flat_Pbr", "Flat_Thickness"):
        out.append(f'  <Texture Id="{PREFIX}{t}" Path="{TEXTURES}/{t}.ktx2" Category="Terrain" />')
    for m in ("Foliage", "Cards"):
        out += [f'  <GroundClutterMaterial Id="{PREFIX}{m}">', f'    <Diffuse Ref="{PREFIX}{m}_Diffuse" />', f'    <Normal Ref="{PREFIX}Flat_Normal" />',
                f'    <AoRoughMetal Ref="{PREFIX}Flat_Pbr" />', f'    <Opacity Ref="{PREFIX}{m}_Opacity" />', f'    <Thickness Ref="{PREFIX}Flat_Thickness" />']
        out += [f'    <{k} Value="true" />' for k in ("DoubleSided", "KeepBackfaceNormals", "DistanceFadeDither", "UsesCustomNormals")]
        out.append("  </GroundClutterMaterial>")
    for plant, (_, _, tree, capsule, wood) in PLANTS.items():
        out += [f'  <ClutterObject Id="{PREFIX}{plant}" AngularDamping="{0.5 if tree else 0}">', f'    <Atlas Ref="{PREFIX}BiomePlants" />']
        if tree:
            out += ["    <Substances>", '      <Substance Ref="Wood.OakWhite" Phase="Solid">', f'        <Volume M3="{wood}" />', "      </Substance>", "    </Substances>"]
        out.append("    <LODs>")
        for k, size in enumerate(SCREEN[tree]):
            out += [f'      <LOD MinScreenSize="{size}">', f'        <Meshes><Mesh Ref="{PREFIX}{plant}_Lod{min(k, 3)}" /></Meshes>',
                    f'        <Materials><Material Ref="{PREFIX}{"Foliage" if k < 3 else "Cards"}" /></Materials>', "      </LOD>"]
        out.append("    </LODs>")
        if capsule:
            r, h = capsule
            out += ["    <Colliders>", '      <Capsule Key="Trunk">', f'        <LocationAsmb X="0" Y="{h / 2:g}" Z="0" />', '        <Collider2Asmb X="0" Y="0" Z="0" />',
                    f'        <LengthY M="{h - 2 * r:g}" />', f'        <Radius M="{r:g}" />', "      </Capsule>", "    </Colliders>"]
        else:
            out.append("    <Colliders />")
        out.append("  </ClutterObject>")
    path.write_text("\n".join(out + ["</Assets>", ""]), encoding="utf-8", newline="\n")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--preview", type=Path, help="also keep the raw pictures and meshes here, for contact_sheet.py")
    args = ap.parse_args()
    rgb, alpha = leaves.draw()
    card_rgb, card_alpha, card_mesh = cards.make(rgb, alpha)
    objects = {p: [build(p, k) for k in range(3)] + [card_mesh[p]] for p in PLANTS}
    glb(MOD / MESHES / "BiomePlants.glb", objects)
    out = MOD / TEXTURES
    out.mkdir(parents=True, exist_ok=True)
    flat = lambda *c: np.full((4, 4, len(c)), c, float)
    gpu = ktx2.write(out / "Foliage_Diffuse.ktx2", ktx2.colour_mips(rgb, alpha), ktx2.BC7)
    gpu += ktx2.write(out / "Foliage_Opacity.ktx2", ktx2.opacity_mips(alpha, 256), ktx2.BC4)
    gpu += ktx2.write(out / "Cards_Diffuse.ktx2", ktx2.colour_mips(card_rgb, card_alpha), ktx2.BC7)
    gpu += ktx2.write(out / "Cards_Opacity.ktx2", ktx2.opacity_mips(card_alpha, 128), ktx2.BC4)
    gpu += ktx2.write(out / "Flat_Normal.ktx2", ktx2.plain_mips(flat(128, 128)), ktx2.BC5)
    gpu += ktx2.write(out / "Flat_Pbr.ktx2", ktx2.plain_mips(flat(164, 220, 0, 255)), ktx2.BC7)      # the stock tree cards' values
    gpu += ktx2.write(out / "Flat_Thickness.ktx2", [m[..., 0] for m in ktx2.plain_mips(flat(160))], ktx2.BC4)
    xml(MOD / "BiomePlantsAssets.xml")
    if args.preview:
        args.preview.mkdir(parents=True, exist_ok=True)
        (args.preview / "plants.pickle").write_bytes(pickle.dumps((rgb, alpha, card_rgb, card_alpha, objects)))
    print(f"{'plant':18}{'height':>8}{'width':>8}   triangles per level")
    for p, lods in objects.items():
        pos = lods[0][0]
        print(f"{p:18}{pos[:, 1].max():8.1f}{np.ptp(pos[:, 0]):8.1f}   {' / '.join(str(len(m[3])) for m in lods)}")
    print(f"textures {gpu / 1e6:.1f} MB on the graphics card, {sum(f.stat().st_size for f in out.iterdir()) / 1e6:.1f} MB on disk; "
          f"meshes {(MOD / MESHES / 'BiomePlants.glb').stat().st_size / 1e6:.1f} MB")


main()

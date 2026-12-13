# EarthStream conventions and on-disk format (v0)

**This file is the single source of truth.** Every component (C# core, mod, Python baker, viewer) must match it. If the code disagrees with it, fix the code or change this file in the same commit.

## 1. Cube-face addressing

- **Direction:** CCF unit direction `d = (cosφ cosλ, cosφ sinλ, sinφ)`, with φ = geodetic latitude and λ = longitude (east positive). KSA treats Earth as a sphere and stock equirect maps are indexed this way. Use WGS84 lat/lon directly; no geocentric correction.
- **Face and (u, v):** exactly the game's `DirectionToCubemap`.
  - KSAsource.cs:16419-16460 (`C:\Users\Oliver\Code\KSAsource.cs`).
  - GLSL twin: `Content\Core\Shaders\Common\SamplingFunctions.glsl:195-230`.
  - Faces 0..5, u and v in [0, 1].
  - Read the game code and replicate it bit-for-bit in intent: gnomonic projection, the same face order and the same axis signs.
- **Test vector:** Starbase OLM-A (25.9967 N, -97.1544 E) lies on **face 3** at about **(u, v) = (0.437, 0.254)**.
  - The C# core and the Python baker each carry a unit test for this point.
  - They also each carry a round-trip test: dir → face/uv → dir for 10k random directions, error < 1e-12 rad.

## 2. Pages

- **Level split:** at level `L` each face is split into `2^L × 2^L` pages.
  - Page `(x, y)` covers `u ∈ [x/2^L, (x+1)/2^L)` and `v ∈ [y/2^L, (y+1)/2^L)`.
  - x grows with u and y grows with v.
- **Page image:** 256 × 256 texels = a 240 × 240 payload plus an 8-texel gutter on every side.
  - Image column `c` (0..255) is payload index `i = c - 8`, and its texel centre is at `u = (x + (i + 0.5)/240) / 2^L`.
  - Rows use the same formula with v and y.
  - Image row 0 is the smallest v.
  - Gutter texels are real data, computed by reprojecting the source at their own u, v. Where u or v falls outside [0, 1], go through the direction and the neighbouring face.
- **Texel size** at face centre is `2R / (240 · 2^L)`, with R = 6,371,000 m (check against Earth's `MeanRadius` in Astronomicals.xml).
- **Levels in use:**

  | Use | Levels | Approx. resolution |
  |---|---|---|
  | Global layer | L5..L10 | L10 ≈ 52 m centre |
  | Starbase | L11..L18 | L17 ≈ 0.41 m, L18 ≈ 0.2 m at face centre; at Starbase, scale by the gnomonic stretch |

- **Page key** (uint64): `face << 61 | L << 56 | y << 28 | x`. L ≤ 27 fits. This is used in packs and in the runtime.

## 3. Layers on disk (`D:\KSAData\pyramid\<layer>\`)

**`layer.json`**

```json
{ "name": "starbase_noaa2022", "kind": "albedo", "format": "rgba8-deflate",
  "pageSize": 256, "gutter": 8, "minLevel": 11, "maxLevel": 18,
  "priority": 100, "attribution": "...", "licence": "CC0",
  "source": ["..."], "built": "2026-12-13T..Z", "builderVersion": "0.1" }
```

Optional keys, which readers may ignore: `feather` `{ "edgeM": 250 }`; `waterCut` `{ "mode": "sea"|"all"|"none", "featherM": 10, "source": "ndwi+polygon" }`; `colourFit` `{ "reference": "<layer>"|"stock", "global": [[g, o] x3], "localSigmaM": .., "taperM": .., "gainFields": [..] }`.

- `kind`: `albedo`, `night` or `water`.
- `format` in v0: `rgba8-deflate`. Later: `bc1-zstd`, `bc7-zstd`, `bc4-zstd`.
- `priority`: higher wins when layers overlap. Starbase is 100, global is 10.

**Pack file `f<face>/L<level>.pack`** (all integers little-endian):

| Offset | Content |
|---|---|
| 0 | magic `"ESPK"`, uint32 version = 1, uint32 pageCount, uint32 reserved |
| 16 | index: pageCount entries, sorted by key, each { uint64 key, uint64 offset, uint32 length, uint32 flags } |
| after | page blobs |

- `flags` bit0 = `constant`: the blob is 4 bytes of RGBA and the whole page is that colour (e.g. all-nodata or all-black night).
- `rgba8-deflate` blob: zlib (RFC 1950) stream of 256·256·4 bytes, row-major, row 0 first.
- **Alpha** = coverage weight, straight (not premultiplied) and linear (not sRGB-encoded): 255 means the layer fully covers the texel, 0 means it does not (the runtime shows the layers beneath, or stock). Values in between are blend weights. Footprint-edge feathers, cutouts and the open-sea cut are baked into alpha. Every alpha factor is a function of ground position only: it is evaluated per texel from lat/lon and prefiltered over the texel's ground size, so a point has the same alpha at every level and in every gutter. Never derive alpha from per-page image operations.
- **Water:** open sea (water connected to the ocean, seaward of the shoreline) has alpha 0 in albedo layers, feathered across the waterline. Inland water stays as imagery unless the layer's `waterCut.mode` is `"all"`. A per-texel water class is still not stored; a later `water` layer holds it.

**`coverage.json`** (optional, per layer): a list of `{ "level": L, "face": f, "x0": .., "y0": .., "x1": .., "y1": .. }` rectangles of present pages, so the runtime can skip requests for pages that are not there.

## 4. Runtime residency (summary; details live in the code)

- Every frame the runtime picks a wanted set of page keys:
  - from the camera, by screen-space error;
  - from the trajectory predictor, by closest-approach distance and time-until-needed.
- **Levels L0..L4 of every layer are pinned resident**, so there is never a hole.
- Pages load on IO worker threads (pack index plus inflate) and are uploaded on the main thread in the `PlanetRenderer.OnPreRender` prefix, at most K per frame.
- The shader samples the finest resident ancestor through an indirection (page-table) texture.
- Albedo layers form two classes: **base** layers start at the clip-stack minimum level (L5); all others are **detail** layers. The IO workers composite each page within its class by priority (straight-alpha "over", in linear light) and fill only from ancestors of the same class. The shader composites the base class under the detail class per texel, so coverage and stock-detail suppression stay per contribution.

## 5. Units and frames

- Positions are metres, CCF (celestial-centred, body-fixed, rotating with Earth), in double precision on the CPU.
- Time uses KSA `UniverseTime` on the game side and seconds (double) in pure code.
- Altitude is above `MeanRadius` (+ ocean Level, which is 0 for Earth).

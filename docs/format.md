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

Optional keys, which readers may ignore: `feather` `{ "edgeM": 250 }`; `waterCut` `{ "mode": "sea"|"all"|"none", "featherM": 10, "source": "ndwi+polygon", "seaFill": { "alphaM": [500, 1600], "colourM": [0, 1100], "noiseM": 400, "colourTo": "stock Earth_Diffuse mip 0", "alongShoreTaperM": 4000 } }`; `colourFit` `{ "reference": "<layer>"|"stock", "global": [[g, o] x3], "localSigmaM": .., "taperM": .., "gainFields": [..] }`.

- `kind`: `albedo`, `night`, `water` or `height` (§3c).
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
- **Sea fill** (`waterCut.seaFill`, optional): under the open-sea cut the layer paints a fill under the photo from a ground field shared along the coast: coverage 1 from the waterline to `alphaM[0]` metres out to sea, fading to 0 at `alphaM[1]`; colour the stock colour map (`colourTo`) brightened towards the adjacent photographed beach at the waterline, back to the plain stock colour over `colourM`; both ramps bent by up to `noiseM` of band-limited ground noise and faded out over `alongShoreTaperM` towards the ends of the coastline, so no straight edge or corner remains. Under datum A this dissolves the beach into KSA's stock land instead of ending it in a hard line. It is an alpha factor like the others (a function of ground position, prefiltered over the texel); readers need do nothing with the key. (Until 2026-12-13 it was `seaFillM`: beach colour, alpha 1 -> 0 over that many metres.)

**`coverage.json`** (optional, per layer): a list of `{ "level": L, "face": f, "x0": .., "y0": .., "x1": .., "y1": .. }` rectangles of present pages, so the runtime can skip requests for pages that are not there.

## 3b. Clutter density masks (`<layer>\clutter_L<level>.esmk`)

One mask per albedo layer (research 05), baked by `tools\clutter` from the layer's own sources and its pages' alpha. The mod uses them to thin the game's stock ground clutter under the imagery.

- **Grid:** one rectangle of the face-uv payload grid at one level, without gutters. Texel `(i, j)` is centred at `u = (x0 + i + 0.5) / (240·2^L)`, `v = (y0 + j + 0.5) / (240·2^L)`, so it is payload texel `(x0 + i) mod 240` of page `(x0 + i) div 240` (likewise for v). Row 0 is the smallest v. Width and height are at most 16384.
- **Channels (RG8 UNORM):**
  - R = vegetation density 0..255: the fraction of the texel's ground that is vegetated, by a per-layer index (NDVI from the NIR band for the aerials, (G - R)/(G + R) for Landsat) through a per-layer smoothstep. Water, sand, roofs, roads and pads are 0. With a `greenCap` c < 1 (clutter.json) R is two-tier: `min(green, c) + (1 - c)·tall`, so green ground without tall vegetation tops out at c and only ground the layer also shows as tall (Landsat: green and dark) reaches 1. The ecotype policies then keep grass and shrubs on green ground but not trees.
  - G = coverage 0..255: the layer's albedo alpha at that level (so feathers, sea cut, sea fill and cutouts carry over) times the fraction of valid source pixels. A **window** mask (below) uses its box instead.
- **File** (integers little-endian):

  | Offset | Content |
  |---|---|
  | 0 | magic `"ESCM"`, uint32 version = 1 |
  | 8 | uint32 face, level, x0, y0, width, height, channels (= 2) |
  | 36 | zlib (RFC 1950) stream of height × width × 2 bytes, row-major |

- **`clutter.json`** beside it records the index parameters, sources, build time and per-mask statistics, and the layer's thinning `strength` (0..1, default 1 when missing). A `masks` entry may carry its own `strength`, which replaces the layer's for that file. The mod reads only these strengths; mod.toml `clutterLayerStrength` overrides them for every mask of a layer.
- **Window masks** (`clutter_<name>_L<level>.esmk`, a `masks` entry with `"window"`): a finer mask of the same layer over a lat/lon box, with its own strength and index. Its G is the box feathered inside its edge (times the layer's footprint feather), not the albedo alpha: inside the box the ground is known whether or not the photo is drawn. With `"water": "bare"` source nodata (Landsat: water) counts as covered bare ground, so stock clutter also goes where the real world is water but KSA has land.
- **Runtime composite:** masks are taken in layer priority order (highest first), and within a layer the finer level first (a window before the layer's main mask). With coverage g, density r and strength s of a layer, a candidate is kept with probability `Σ left·g·(1 - s·(1 - cap·smoothstep(lo, hi, r))) + left_end`, where `left` starts at 1 and is multiplied by `1 - g` after each layer; ground no layer covers keeps the stock density. s = 1 applies the ecotype policy in full, s = 0 leaves the stock clutter. The region directory carries s in texel `2r+1` `.w`.

## 3c. Height layers (`kind: "height"`, design 09 §3)

Same keys, pages (256 px, 240 payload + 8 gutter), ESPK packs and `coverage.json` as imagery. Data folder `D:\KSAData\pyramid_h1\<layer>\`.

**`layer.json`** adds, for `height` only:

```json
{ "name": "starbase_heights", "kind": "height", "format": "rgba8-deflate", "minLevel": 5, "maxLevel": 15, "priority": 100,
  "heightCoding": { "name": "h22c10", "stepM": 0.005, "zeroCode": 2200000 },
  "verticalDatum": { "source": "NAVD88", "offsetM": 0.02 },
  "seaBand": { "waterMaxM": -0.3, "landMinM": 0.15 },
  "sources": ["..."] }
```

- `heightCoding` is required; a reader refuses any other name, step or zero code. The other keys are informative.
- Level range must lie in 5..15 (the atlas holds L5..L15).
- One layer wins per point: the highest `priority` that has its `minLevel` page there (ties: the order the runtime lists the layers). No per-texel compositing across height layers.
- The pyramid is closed upward: every page above `minLevel` has its parent. Pages at a level may stop where finer sources stop (L12..L15 only where a fine source contributes); the reader then uses the finest level present at the point.

**Texel code `h22c10`:** each texel's four bytes are one little-endian uint32.

| Bits | Content |
|---|---|
| 0-21 | `code22`; height = `(code22 - 2200000) * 0.005` m (range -11000 to +9971.515 m), metres above KSA 0 m = NAVD88 + 0.02 m |
| 22-31 | coverage `cov` 0..1023; weight = `cov / 1023` |

- Encode: `code22 = clamp(floor(h / 0.005 + 0.5) + 2200000, 0, 4194303)`, `cov = floor(clamp(c, 0, 1) * 1023 + 0.5)`. `floor(x + 0.5)` rounds halves up (towards +infinity), also for negative heights. Compute `h / 0.005` in float64 as a division (not `h * 200`, not in float32), so both codecs land on the same code at a half step. NaN is never written.
- Golden vectors (bytes in file order): h 2.67, c 1 -> `D6 93 E1 FF`; h -0.30, c 0.5 -> `84 91 21 80`; h 0, c 0 -> `C0 91 21 00`.
- The alpha byte is the top 8 bits of coverage. A constant page is a 4-byte blob (flag bit 0) like any other.
- Coverage is a function of ground position only, prefiltered per texel, equal at every level and in gutters; its quantisation dither and any edge noise are pure functions of (face, level, face-grid texel x, y), never of the page key, tile or bake order. So a gutter texel equals the neighbour's payload texel byte for byte.
- Height is defined at least 2 texels beyond coverage > 0. Water texels are at -0.3 m or lower, land at +0.15 m or higher (except across a shoreline).
- Never filter, mip or byte-blend these pages.

**Reading (the one bilinear, `HeightSampling.Bilinear`):** for image coordinates `(x, y)` in the 256² page, gutter included, texel centres at +0.5 (payload texel i of page X has its centre at `8 + i + 0.5`, i.e. `x = (u * 2^L - X) * 240 + 8`): `i0 = floor(x - 0.5)`, `f = x - 0.5 - i0`, same for y; the four texels `i0, i0 + 1` x `j0, j0 + 1` with weights `(1 - f)(1 - g)`, `f(1 - g)`, `(1 - f)g`, `fg`. Coverage-premultiplied: `C = Σ w c`, `H = Σ w c h / C`. When `C = 0`, `H` is the plain `Σ w h` (it has no weight anywhere it is used). Final height = `mix(stock, H, C)`.

**Coverage box** (where the runtime anchors coarse windows): per face, the page bounding box of the layer's `coverage.json` rectangles at `minLevel`, then at each finer level in turn while that level's box lies inside the previous one and is smaller by less than one page of the previous level on every side. The last box kept is the layer's coverage box on that face. Without `coverage.json` the runtime lists the pack indexes instead, so the file is optional but saves opening every pack.

**Header and atlas** (runtime only, not on disk): design 09 §1.4; the magic is the bytes `45 53 48 31`.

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

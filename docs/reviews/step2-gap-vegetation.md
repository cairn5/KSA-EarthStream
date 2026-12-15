# Step 2 gap: the on-demand vegetation tier (tree mask from a canopy height map)

Design 08's tier table lists a "canopy height map, about 1 m" tier that was never built. Without it the stock trees
stand wherever no hand-baked clutter mask reaches, so LC-39A and Vandenberg SLC-4E keep pines on pads, roads and open
ground. This change adds an on-demand tree mask that works anywhere on land: L13 pages (about 1.1 km, 4.4-5 m texels)
are baked from the canopy map round the camera and fed to the existing clutter-mask mechanism as one more region.

The game was not run and nothing was deployed. The config key ships **off** (`onDemandVegetation = false`).

## Source and licence

**Meta and WRI, High Resolution Canopy Height Maps v1 (2024)**: `s3://dataforgood-fb-data/forests/v1/alsgedi_global_v6_float/`,
read over HTTPS range requests. The licence is **CC BY 4.0**; I read the legal code in full. It requires:
- attribution
- a statement that we changed the data
- a link to the licence

It also forbids implying endorsement, forbids adding extra restrictions, and comes with no warranty. All of that fits
a free mod. The attribution string is `VegetationLayer.Attribution`. It shows in the on-demand window and in the start-up log
line, and follows the AWS registry's citation: "Tree masks: High Resolution Canopy Height Maps (CHM) by WRI and Meta;
Meta and World Resources Institute (WRI) - 2024; source imagery for CHM (c) 2016 Maxar. CC BY 4.0
(https://creativecommons.org/licenses/by/4.0/); modified: resampled into tree masks.
https://registry.opendata.aws/dataforgood-fb-forests/"

**File layout (measured):**

| | CHM `chm/<quadkey9>.tif` | Cloud mask `msk/<quadkey9>.tif.msk` |
|---|---|---|
| Tiling | one file per zoom-9 Web Mercator tile | same grid |
| TIFF type | BigTIFF | classic TIFF, no georeferencing |
| Size | 65536², 1.194 m pixels, EPSG:3857 | same grid |
| Samples | uint8 metres | uint8 |
| Strips | one row per strip, no overviews | one row per strip |
| Compression | DEFLATE + horizontal predictor 2 | DEFLATE |

- **CHM:** the existing COG reader already supports this compression, so no new decoder was needed. Only the strip
  window reader is new.
- **Cloud mask:** 255 marks cloud, which is the opposite of what the bucket readme says. I checked it on real tiles:
  about 0.1 % of pixels are 255, and the CHM is about 0 there.
- **Coverage:** only the 56,145 land tiles exist. Their index is compiled in as a bitmap
  (`tools/baker/canopy_tiles.py` → `CanopyTileIndexData.g.cs`), so the sea costs no 404s.

**Rejected:**
- the ETH 10 m global canopy map (too coarse for roads and pads)
- Meta's 1/4000° downsampled products (about 28 m)
- WorldCover's tree class (10 m, a class rather than a height)

## Files

| File | What |
|---|---|
| `src/EarthStream.Bake/Layers/CanopyHeight.cs` | Tile maths (quadkey, Mercator pixels); the strip window reader (one range request per 256-row band, inflates only up to the window's right edge); `CanopyTileIndex`. |
| `src/EarthStream.Bake/Layers/CanopyTileIndexData.g.cs` | Generated tile bitmap (47 KB of base64). |
| `src/EarthStream.Bake/Layers/VegetationLayer.cs` | `IOnDemandLayer` "ondemand_vegetation", group "vegetation", L13 only, BakeVersion 1. The page encoding is below this table. |
| `src/EarthStream.Bake/Layers/VegetationWindow.cs` | Plans the window round the nadir (one face, clamped) and composes the cached payloads into one RG8 `ClutterMask`. |
| `src/EarthStream.Core/Clutter/ClutterMath.cs` | Adds the policy's `VegetationCap` (bits 26..31 store (1 − cap)·63, bit 25 = skip), the region's `Vegetation` flag (directory strength + 2), and the fixed ramp `VegetationLo/Hi` = 0.15/0.5 in the replay. |
| `mod/Shaders/EarthStreamClutter.glsl` | The same in the shader. A vegetation region uses the vegetation cap and the fixed ramp, and is skipped when the policy's skip bit is set. |
| `src/EarthStream.Core/Clutter/ClutterSidecar.cs`, `src/EarthStream/Clutter/ClutterMasks.cs` | clutter.json "window" entries are flagged; a static-mask limit parameter. |
| `src/EarthStream/Clutter/ClutterGpu.cs` | A dynamic vegetation texture; `SetVegetation` uploads a new window and a new directory and retires the old ones. Site windows get directory priority at least 51. |
| `src/EarthStream/Clutter/ClutterRuntime.cs` | Merges the vegetation caps into the policies. Keeps at most 7 static masks when vegetation is on. H2 builds the GPU side even with no static masks. A pending window is uploaded in `Reapply`'s command buffer before the UBOs. |
| `src/EarthStream/Clutter/VegetationRuntime.cs` | New. Its own `BakeScheduler` (2 workers) on the on-demand cache; manages the window, the bakes and the update rationing. |
| `src/EarthStream/OnDemand/OnDemandRuntime.cs` | Registers the cache layer. Delete pauses and waits on both schedulers. Status line; driver `idle` includes vegetation; shutdown. |
| `src/EarthStream/Gpu/VtRuntime.cs` | `CameraHeightKm`; calls `VegetationRuntime.Pump()`. |
| `src/EarthStream/Gui/OnDemandWindow.cs`, `Gui/DebugWindow.cs` | Tree-mask status, "Delete tree mask cache", attribution; per-ecotype "cap under the canopy map" sliders. |
| `src/EarthStream/Config/EarthStreamConfig.cs`, `mod/mod.toml` | `onDemandVegetation`, `vegetationWindowPages`, `vegetationMaxAltitudeKm`, `vegetationCap`. None start with "clutter", which would make them ecotype policies. |
| `tools/EarthStream.Prefetch/*` | `--layers vegetation` (L13 whatever the level options), `delete --group vegetation`, measured estimates. |
| `tools/baker/canopy_tiles.py`, `tools/baker/vegetation_previews.py` | Index generator; preview renderer. |
| Tests | `tests/EarthStream.Bake.Tests/VegetationTests.cs` (9), fixtures in `Fixtures/vegetation/` (850 KB, made by `make_vegetation_fixtures.py`), `ClutterTests` (+2), `PrefetchTests` (+), ShaderCheck clutter self-test (+3), `tools/baker/tests/test_canopy_tiles.py` (6). |
| `scripts/scenarios.json` | `vegetation-pads`. |

**Page encoding:** each texel takes 4×4 nearest samples.
- `green = ramp(h, 1, 3)` and `tall = ramp(h, 3, 10)`.
- R (density) = 0.6·green + 0.4·tall, averaged over the valid samples. G (coverage) = valid / 16.
- An unlisted tile (sea) counts as valid bare ground.
- Cloud, a missing file, or a sample outside the file is invalid.
- A page with no coverage anywhere is stored as no-data.

## What it does at run time

1. **Prerequisites.** It needs `onDemandVegetation`, `clutterMask` and `onDemand` all on, and the clutter hooks
   installed.
2. **The window.** Each frame it plans a 14×14-page window (about 15 km) centred on the nadir. The window recentres
   when the nadir moves 2 pages or changes face.
3. **Bakes.** Pages missing from the window are wanted through `SetCameraWants`, nearest the nadir first, on the
   tier's own scheduler, so the imagery's want lists never drop them. Above `vegetationMaxAltitudeKm` (15 km) the
   wants are cleared.
4. **Updates.** A new mask is composed on the thread pool when the bakes are idle, or 8 s after the first unapplied
   page. There are at least 2 s between updates. The mask then goes to `ClutterRuntime.SetVegetationMask`.
5. **Upload.** The next GUI frame's `Reapply` uploads the window and a new directory, re-uploads every Earth ecotype
   UBO (Padding1 now holds the new directory handle), regenerates clutter, and retires the old textures.

**How the mask combines with the others.** The directory order is:
- NOAA 100
- NAIP 90
- the Starbase Landsat window 51 (lifted from 10)
- vegetation 50
- the Gulf Landsat main mask 10

So the hand-baked Starbase masks win inside their boxes, and the canopy map overrides the 350 m Gulf Landsat mask.

**Per-ecotype caps under the canopy map** (`vegetationCap`):
- Tree, SmallTree, Shrub and Other: 1, so a full forest keeps every stock tree. The stock policy caps such as
  Tree 0.3 were tuned for photo greenness.
- Grass: −1, which means skip. A canopy map cannot see grass, so grass falls through to the masks below, or stays
  stock.

The keep ramp is fixed at smoothstep(0.15, 0.5, density) rather than the ecotype's lo/hi. Low scrub only (density
0.3) keeps about 40 %; bare ground keeps nothing.

**Why it ships off.** It has never run in game. Every update regenerates all Earth clutter, which may show as a
re-scatter or flicker each time the window moves (about every 2 km flown, plus while pages arrive). It also adds
network traffic, about 23 MB of VRAM and two bake threads. This follows the precedent of `onDemandHeights` and 3DEP.
Turn it on once a windowed run looks right.

## Previews (looked at)

Both are in `D:\KSAData\previews\vegetation\`. Each shows imagery on the left and the mask on the right
(green = trees kept, red = removed, grey = stock); the yellow cross marks the pad.

- **`lc39a.png`** (aerial L14). The pad, crawlerway, roads, lagoons and beach are all red. Green follows the real
  tree belts along the roads, west of the pad and south of it. The alignment with the photo is good to a texel or two.
  The low coastal scrub east of the pad reads below 1 m in the canopy map, so it shows red: Shrub stock clutter goes
  there too (see "Known issues").
- **`slc4e.png`** (Sentinel-2 L12; there are no aerials over the base). Green only in the creek-line strips just
  south-west of the pad and the scrub patch to the south-east. The pad and the grassland are red. The dark block at
  the top left is a hole in the cached aerial imagery used as the backdrop, not the mask.

## Review targets / probable bug sites

1. **`ClutterGpu.SetVegetation` and retiring.** The old window and directory go to `RetiredResourceQueue` in the
   same call that uploads the new ones. The new UBOs are submitted and waited on in `Reapply`, but frames already in
   flight may still read the old bindless handles. This relies on the retire queue's frame delay, which is the same
   assumption the static path makes on dispose, but here it happens repeatedly. If bindless slots are reused
   immediately, a stale read could sample the wrong texture for a frame. This is the first suspect for a one-frame
   clutter glitch.
2. **Regeneration cost.** `Reapply` runs `RequestRegeneration` on every Earth ecotype. With a cold cache, updates
   arrive every 2-8 s for about a minute. Watch for hitches (frameProbe) and visible re-scatter. A fix would be to
   regenerate only the cells inside the old and new windows; the game has no such API that I found.
3. **`VegetationRuntime` thread assumptions.** `Pump` runs from `VtRuntime.Frame`. `SetVegetationMask` sets
   `_pendingApply`, which is consumed in StarMap's after-GUI callback. The compose task reads `PageCache` off-thread,
   which is thread-safe. `OnCacheDeleted` runs on the delete's pool thread and only sets a volatile flag.
4. **H2 with zero static masks.** It now proceeds when vegetation is wanted. `Ready()` returns false while there are
   no regions, so clutter stays stock until the first window. Check the log line "Clutter masks uploaded: ; 0.0 MB".
5. **Face edges.** The window is clamped inside one face. Near a cube edge the camera can sit at the window's
   border, and beyond the face the trees are stock. Neither pad is near an edge (both are well inside face 3).
6. **Sea as bare ground.** Unlisted tiles count as covered and bare. A coastal land sliver whose tile is missing
   from Meta's index would lose its trees. The risk is low; the index is the bucket's own list.
7. **`CameraHeightKm`** is the CCF radius minus the mean radius minus `GroundElevationMeters` (0 when not finite).
   If the game's ground elevation feed is off, the 15 km pause triggers at the wrong height.
8. **Policy word bits 25-31** were previously zero. The game does not use `Padding2` (H3 checks it is zero before
   writing). The default cap of 1 packs exactly as before (checked by a test and the self-test).

## Known issues / shortcuts

- **Low scrub** (palmetto and oak scrub at LC-39A, under about 1 m in the canopy map) counts as bare. The Shrub
  ecotype is thinned there. `vegetationCap { Shrub = -1 }` leaves shrubs to the other masks.
- **The canopy map's age.** Its imagery dates from about 2018-2020, so newer clearings still show trees. The Starbase
  masks win at Starbase; elsewhere nothing corrects this.
- **Shader replay is CPU only.** The shader's vegetation path is checked by compilation (ShaderCheck, every variant)
  and by the C# replay (`ClutterReplay`). There is no GPU readback test, the same as the existing clutter path.
- **No idle wait for the mask.** The driver's `idle` waits for vegetation bakes, but not for the compose and apply
  that follow (up to 2 s). The scenario's `settleFrames` is set to 300 to cover it.
- **Ramp and weights are first guesses.** The density weights (0.6/0.4, 1-3 m and 3-10 m) and the fixed ramp were
  checked against the two previews, not tuned in game. The debug window has per-ecotype "cap under the canopy map"
  sliders.
- **No mask tiling.** One 3360² RG8 texture is replaced as a whole; there is no partial update.

## Checks run

- **Build:** `dotnet build EarthStream.slnx -p:DeployToMods=false`, 0 warnings, 0 errors.
- **Bake tests:** 155/155, 9 new. On the real crops the C# bake matches the numpy twin to 0.000/255 mean difference
  at both pads.
- **Core tests:** 167/167, 2 new.
- **Driver tests:** 111/111 (`dotnet test`).
- **Predict tests:** 74/74 (`dotnet test`).
- **ShaderCheck `--selftest`:** all passed. That includes the spliced clutter shaders in every variant and 3 new
  vegetation checks.
- **pytest:** baker 101 (6 new), buildings 105, roofs 19.
- **Fixtures:** about 10 MB read from the bucket.
- **Previews:** prefetch of 35 vegetation pages fetched 28.7 MB, 0.34 MB on disk. The imagery came from the game's
  existing cache, read only.
- **Network in total:** about 40 MB, plus the 15 MB `tiles.geojson` fetched earlier.

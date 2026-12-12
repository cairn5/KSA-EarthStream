# KSA-EarthStream: merged plan (2026-12-12)

This merges the three research briefs in `docs/research/`:
- `01-engine-data-buildings-design.md`: engine hooks, VT architecture, data, buildings, milestones.
- `02-prefetch-coast-priorart-design.md`: aero-aware trajectory prefetch, coast/ocean, prior art.
- `03-night-lights-design.md`: night side, city lights, the GEE mod, shader override.

The raw per-scope findings and verifier verdicts are in the `*-scopes.json` files.

## Architecture in one paragraph

A Harmony mod compiles a spliced copy of Core `Planet.frag`, swapped in through a `PlanetRenderer..ctor` prefix. It uses `ShaderModuleUtils.FromString` with the Core include callback, re-applies the swap after `ShaderReference.DoLoad`, and falls back to stock if any anchor is missing.

The shader samples one cube-face quadtree virtual texture:
- 256² pages: 240 payload plus an 8-texel gutter.
- BC1 pool for the global layer, BC7 pool for Starbase, BC4 pool for night lights. Each pool is a bindless `texture2DArray`.
- A clip-stack indirection per viewport.

Parameters reach the shader through the unused tail of the per-viewport UVOffsets UBO (rows 112-127). Uploads are recorded in a `PlanetRenderer.OnPreRender` prefix.

Pages are selected by four sources:
1. AFC's published plan, via reflection.
2. EarthStream's own aero-aware 3-DOF predictor holding the current AoA and bank. Its aero comes from the live `ComputeDerivatives` probe plus a private `AeroSurfaceFlow` Mach row, snapshotted in an `ApplyVehicleSolvers` postfix.
3. The stock vacuum impact.
4. The camera working set.

Pages are ranked by closest-approach level and time-until-needed.

Heights at Starbase come from stock Decal modifiers. Buildings are generated offline from OSM footprints and USGS lidar max-surface heights, rendered as PartModel instances.

## Recommended defaults (Oliver to confirm or override)

| # | Decision | Recommendation | Why |
|---|---|---|---|
| D1 | GEE coexistence | **Replace for Earth.** Detect GEE, warn, and disable its Planet/Ocean patches or refuse to load | Same shader anchors; stacked patches break; feature overlap is total |
| D2 | Licence | **MIT** | Can reuse AFC, Kerbal Konstructs and Principia code; GPL sources (GEE, Trajectories, MechJeb) stay ideas-only |
| D3 | Starbase datum | **A (65 m plateau) for engine development; B (real elevation) as its own milestone before heights ship** | A needs no KSAStarship churn while the VT is built. B fixes the 3-5 km coastline offset but migrates KSAStarship ocean checks and saves |
| D4 | Imagery era | **Hybrid: NOAA 25 cm (early 2023) base, NAIP 60 cm (Oct 2024) patched over Pad B and the Gigabay** | Sharpest base, with current structures |
| D5 | Global layer | **Gulf regional proof (~4 GB) first, then decide** between hybrid global ~111 m (~70 GB) and true 60 m (~400-710 GB, needs a CDSE account or an email to OpenGeoHub) | True 60 m does not fit on D: unless sources are discarded as we go |
| D6 | Tooling | **Python venv at `D:\KSAData\venv` with rasterio, pyproj, numpy (~150 MB)** | GDAL bundled in the wheels; no system install |
| D7 | Test profile and control | **New profile `C:\Users\Oliver\KSA-TexProfile` (windowed 1920×1080), a scripted driver mod (teleport, sun, screenshot, exit), each run approved** | Never touches the Documents profile with its dev KSAStarship build |
| D8 | Buildings | **Visual only in v1; skip anything KSAStarship already models** (Tower 1, Pad A mount, tank farm) | Collision patches the physics hot path |
| D9 | AFC API additions (entry plan, `PredictedImpacts`) | **Later, as an upstream PR from a branch cut from `main`** | EarthStream needs its own predictor anyway |
| D10 | Night lights | **BC4 single channel plus tint; prototype on NASA GIBS 2016 (no login), ship on Black Marble VNP46A4 2025 (needs an Earthdata account)**; distant-Earth and offshore lights are not in v1 | |

## Phase-1 downloads (to D:\KSAData, all anonymous HTTPS, ~6.2 GB total)

| Item | Size | Licence |
|---|---|---|
| Python wheels: rasterio, pyproj, numpy | ~150 MB | BSD/MIT |
| NOAA NGS 2022 25 cm ortho, 2 COG tiles (pads + build site) | 1.24 GB | CC0 |
| NAIP 2024 60 cm, 2 quads (m_2509707_ne, _nw) | ~0.71 GB | Public domain |
| USGS 3DEP TX_LowerRioGrande_D22 0.25 m DEM, ~10 tiles | ~160 MB | CC0 |
| USGS max surface height rasters, core tiles | ~50 MB | CC0 |
| Copernicus GLO-30, N25_W098 + N26_W098 | ~67 MB | Copernicus DEM licence (attribution) |
| OpenGeoHub Landsat v2 July 2025, Gulf 10×10° (~100 tiles) | ~3.7 GB | CC-BY-4.0 |
| NASA GIBS VIIRS night lights 2016, Gulf tiles | ~20-50 MB | NASA open |

Already saved: OSM `/map` extract for Starbase at `D:\KSAData\raw\osm\starbase_osm_map_20261212.json` (ODbL).

## Oliver-only actions

- Later, for shipping night lights: create a free NASA Earthdata account (token for VNP46A4).
- Only if true-global 60 m is chosen: either create a free Copernicus Data Space account plus S3 keys, or email OpenGeoHub first.
- Optional: install RenderDoc.

## Incident: Overpass ban

During research, an agent's retries got this machine's IP **permanently banned by overpass-api.de**. Confirmed 2026-12-12 by its `/api/status`. This also affects overpass-turbo in Oliver's browser from this IP.

The project no longer depends on Overpass:
- Starbase uses the saved OSM `/map` extract.
- Future any-region building generation uses Geofabrik extracts or Overture GeoParquet.

Workflow prompts must forbid retry loops against shared public APIs.

## Milestones

M0 scaffold → M1 shader injection + anchored checkerboard → M2 baker v0 (NOAA → face-3 pages) → M3 runtime VT core → M4 blending → M5 global regional layer → M5b trajectory prefetch (predictor + ranking) → M6 Starbase heights → M7 buildings → M8 clutter → M9 night lights → later: true global, client-side any-region.

Effort and first tests per milestone: see 01 §5. The predictor design is in 02 §1; night lights are in 03 §3.

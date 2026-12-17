# Reproduce and extend a facility

Run from the feature checkout. See `tools/buildings/sitegen/README.md`, `docs/research/launch-site-generation.md` and `docs/research/site-photo-cleanup.md`. Older text in `docs/research/14-lc39a.md` describes superseded pad cuts.

## Register inputs

- LC-39A marker is 28.60829876577433 N, 80.60412690984597 W. Use EarthStream's spherical tangent frame, radius 6371000 m, east positive, north up. The whole plate spans east -512..512 m and north -576..448 m. Launch pixel is (512,448) at 1 m, (2048,1792) at 25 cm. This includes the southern hangar. The separate deck atlas is 143 by 176 m centred 6.5 m west, 1024 by 1168 pixels.
- Primary photo is USDA NAIP `fl_m_2808028_nw_17_030_20250730`, 30 July 2025, native 30 cm. The served crop was capped at 2048 square. The 17 Dec 2026 OSM extract has edits through 14 Dec, with older individual ways. Preserve `map.json`, `sources.json`, `facility.json` and the dated extract before refreshing. Check way 1316188252, hardstand 1059594148, pad 568771622 and eastern works 1218943724 against imagery. The 2026 county service returned blank at the pad. NOAA Milton 13 Oct 2024 at 25 cm and Sentinel-2 7 Dec 2026 at 10 m provide older detail and regional colour for the earlier deck experiments.
- USGS 3DEP bare earth is `D:/KSAData/raw/lc39a/dem/ground.tif`, EPSG:26917. Local LAZ timestamps at the marker are 6 Jan 2019. `tools/buildings/lc39a_relief.py` rebuilds tracked CapeNavd88.bin.gz. It stores 1023 square signed centimetres in NAVD88, marker column 511 row 447. Apply NavdToKsa once. Check source validity and compare the old overlapping area before replacing this binary.

## Local asset pipeline

Follow `tools/buildings/sitegen/README.md`. Every step takes a site name, read from `tools/buildings/sitegen/sites/<name>.json`, and `--root`. Bake into a staging root such as `D:/KSAData/work/sites-next`, never into `D:/KSAData`: the game reads that one even before a DLL is deployed.

The plate covers only the compound's man-made ground. Streamed photo, the game's water and streamed plants show outside it. Runtime: `src/EarthStream.Core/Sites`, `Gpu/FacilityGpu.cs`, `Gpu/VtRuntime.cs`, `Clutter/VegetationRuntime.cs`, `Params/ParamsBlock.cs` (slots 77 to 80) and `mod/Shaders/EarthStream.glsl`. The game finds every `sitegen/*/site.esmat` and draws the nearest. Check the line "Launch site ground '...' ready" in the log.

Seeds tried for LC-39A on 17 December: 46 kept old hardware, 47 invented a pond, 48 is the one in use.

## Structures and Starbase

- `tools/buildings/prepare_site.py lc39a` and `prepare_site.py starbase_merged2` produce prepared material and mesh packs keyed to original manifests. Keep completed hash directories intact. Compare `review.csv`, `review.json`, `comparison.jpg` and `compare_sites.py` outputs. The sitePhotoCleanup setting controls these prepared packs separately from the full facility shader.
- The vehicle brings its own launch tower, so LC-39A has neither of its two (`tools/buildings/lc39a.json`). Their outlines stay in the manifest as `cleared`, for taking them out of the photos.
- Pipes follow the survey: one mesh a line, up to 500 m, on posts, standing on the terrain at one point (`industrial.pipe_paths`).
- LC-39A's mound, both ramps and the flame trench are one modelled solid, `tools/buildings/esbuildings/cape_plate.py`: 26 flat faces fitted to the lidar, cut against each other exactly inside OpenStreetMap's hardstand outline. `test_cape_mound_follows_the_survey` holds it to the survey. Do not draw lidar itself there: its walls and edges come out ragged.
- Physics stands on the survey (`CapeNavd88.bin.gz`). The terrain mesh draws `CapeDrawn.bin.gz`, which lies lower under the model so that the two never show through each other. `python tools/buildings/lc39a_relief.py` writes both.
- The game lights building materials brighter than terrain. `GROUND_SHADE` makes up for it on the mound. Keep the stock pad detached only with valid survey support.
- Starbase has prepared v2 assets, including four low-poly production buildings and the open Pad B frame. See the photo cleanup review for roof offsets and inferred features. The factory uses October 2024 NAIP where available and other areas can show older NOAA imagery. Verify current footprints independently. A Texas plate needs a settings file of its own (`sitegen/sites/starbase.json`) with its photo, compound and lidar. The tools and the game take the place from it.

## Offline checks

```powershell
dotnet build EarthStream.slnx -p:DeployToMods=false
dotnet run --project tests/EarthStream.Core.Tests -p:DeployToMods=false
dotnet run --project tools/ShaderCheck -p:DeployToMods=false -- --selftest
& D:/KSAData/venv/Scripts/python.exe -m pytest tools/buildings/sitegen tools/buildings/tests -q
```

For changes to baking also run the relevant Bake tests. ShaderCheck compiles the splices offline. It cannot verify live GPU sampling or spawn safety.

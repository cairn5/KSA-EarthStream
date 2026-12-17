# Reproduce and extend a facility

Run from the feature checkout. See `tools/buildings/sitegen/README.md`, `docs/research/launch-site-generation.md` and `docs/research/site-photo-cleanup.md`. Older text in `docs/research/14-lc39a.md` describes superseded pad cuts.

## Register inputs

- LC-39A marker is 28.60829876577433 N, 80.60412690984597 W. Use EarthStream's spherical tangent frame, radius 6371000 m, east positive, north up. The whole plate spans east -512..512 m and north -576..448 m. Launch pixel is (512,448) at 1 m, (2048,1792) at 25 cm. This includes the southern hangar. The separate deck atlas is 143 by 176 m centred 6.5 m west, 1024 by 1168 pixels.
- Primary photo is USDA NAIP `fl_m_2808028_nw_17_030_20250730`, 30 July 2025, native 30 cm. The served crop was capped at 2048 square. The 17 Dec 2026 OSM extract has edits through 14 Dec, with older individual ways. Preserve `map.json`, `sources.json`, `facility.json` and the dated extract before refreshing. Check way 1316188252, hardstand 1059594148, pad 568771622 and eastern works 1218943724 against imagery. The 2026 county service returned blank at the pad. NOAA Milton 13 Oct 2024 at 25 cm and Sentinel-2 7 Dec 2026 at 10 m provide older detail and regional colour for the earlier deck experiments.
- USGS 3DEP bare earth is `D:/KSAData/raw/lc39a/dem/ground.tif`, EPSG:26917. Local LAZ timestamps at the marker are 6 Jan 2019. `tools/buildings/lc39a_relief.py` rebuilds tracked CapeNavd88.bin.gz. It stores 1023 square signed centimetres in NAVD88, marker column 511 row 447. Apply NavdToKsa once. Check source validity and compare the old overlapping area before replacing this binary.

## Local asset pipeline

Use the existing geographic and generation venvs. Model bundles total about 27 GiB. Use `fetch_models.py` only for installation or checksum verification. FLUX.2 Klein 4B uses isolated klein-lib and sequential CPU offload on an 8 GiB RTX 3070 Ti. SDXL + ControlNet + IP-Adapter is an alternative for deck trials. The facility generator currently targets the Cape only.

The following reproduces seed 45. It overwrites named products. For experiments stage a separate data root or use a new seed and preserve the previous inputs and outputs. The final pack path is live even before a DLL deployment. Stage it away from the active data root until approved.

```powershell
$geo = 'D:/KSAData/venv/Scripts/python.exe'
$gen = 'D:/KSAData/sitegen/venv/Scripts/python.exe'
$tool = 'tools/buildings/sitegen'
# With existing validated guides, start at generate.py. To rebuild guides:
& $geo "$tool/guides.py" --osm D:/KSAData/sitegen/lc39a/map.json
& $geo "$tool/facility.py"
& $gen "$tool/generate.py" facility --seed 45
& $gen "$tool/generate.py" relief --seed 45
& $geo "$tool/materials.py" --seed 45
# Pack away from the live data root.
$stagingRoot = Join-Path 'D:/KSAData/sitegen' ('review-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$stageSite = Join-Path $stagingRoot 'sitegen/lc39a'
New-Item -ItemType Directory -Path $stageSite | Out-Null
Copy-Item -LiteralPath 'D:/KSAData/sitegen/lc39a/pbr-45' -Destination $stageSite -Recurse
& $geo "$tool/pack.py" --root $stagingRoot --seed 45
```

Stop on failed commands. Review `facility-naip.png`, `facility-plan.png`, `facility-45.png`, `relief-45.png`, `pbr-45/lit.png` and `approach.png`. The first four whole-site passes invented ponds, roofs and runway markings. Seed 45 retains some shadows and too much bare sand in the east. Remove invented data from the guide or constrain materials, then regenerate. A 4096 bake adds synthetic fine detail to a 1024 inference.

Materials include sRGB colour, linear roughness, tangent normals (+Y north) and unsigned 16-bit cosmetic height. Maximum amplitudes are 44 mm vegetation, 22 mm gravel, 7 mm asphalt, 4 mm concrete, zero water. `facility.esmat` is 178957016 bytes, two RGBA8 layers with 13 mips and SHA-256. Runtime uses `Gpu/FacilityGpu.cs`, `Gpu/VtRuntime.cs`, `Params/ParamsBlock.cs` under src/EarthStream and `mod/Shaders/EarthStream.glsl`. Loads within 40 km, releases beyond 60 km. Check the ready log and edge blend independently of the terrain.

## Structures and Starbase

- `tools/buildings/prepare_site.py lc39a` and `prepare_site.py starbase_merged2` produce prepared material and mesh packs keyed to original manifests. Keep completed hash directories intact. Compare `review.csv`, `review.json`, `comparison.jpg` and `compare_sites.py` outputs. The sitePhotoCleanup setting controls these prepared packs separately from the full facility shader.
- LC-39A v3 has the custom apron and trench in `tools/buildings/esbuildings/cape_plate.py`. Review slopes, apron edges, bridge clearance, floor, railings and skirt against the current terrain. Keep the stock pad detached only with valid survey support.
- Starbase has prepared v2 assets, including four low-poly production buildings and the open Pad B frame. See the photo cleanup review for roof offsets and inferred features. The factory uses October 2024 NAIP where available and other areas can show older NOAA imagery. Verify current footprints independently. Port the coordinate frame, surface classes, source metadata, runtime binding and tests together before generating a Texas plate. The LC-39A pack and shader constants cannot be reused there unchanged.

## Offline checks

```powershell
dotnet build EarthStream.slnx -p:DeployToMods=false
dotnet run --project tests/EarthStream.Core.Tests -p:DeployToMods=false
dotnet run --project tools/ShaderCheck -p:DeployToMods=false -- --selftest
& D:/KSAData/venv/Scripts/python.exe -m pytest tools/buildings/sitegen tools/buildings/tests -q
```

For changes to baking also run the relevant Bake tests. ShaderCheck compiles the splices offline. It cannot verify live GPU sampling or spawn safety.

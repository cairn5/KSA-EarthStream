# A launch site's ground: plate, materials, water and plants

[Set up both environments and bake the release sites](../../../docs/LAUNCH-SITES-SETUP.md)

One settings file per site, `sites/<name>.json`, drives everything here. LC-39A (grass and a mound) and Starbase (a paved site) are the first two. The whole way from nothing to a flight is in `docs/skills/earthstream-launch-sites/references/new-site.md`. Run from the repository root. These are offline authoring tools: models and generated pictures stay outside Git. Only `level.py` changes heights, in a copy under the staging root.

## What it makes

| File in `<root>/sitegen/<site>` | What the game does with it |
|---|---|
| `site.esmat` | The plate: colour, roughness, normals, cosmetic height and **coverage**. Drawn within 40 km of the nearest site, gone beyond 60 km, about 171 MiB on the GPU |
| `pads.json` | The pads, and floodlights round each. Where a pad is a circle the game's own pad is left out, so craft stand on the ground. The mod stands a mast at each and turns on a real spotlight from sunset to sunrise |
| `plants.esmk` | Plant heights from lidar, laid over the streamed plant map: woods where they stand, nothing inside the fence |

The plate paints only what is man-made. Outside the compound its coverage is 0, so the streamed photo, the game's water and the streamed plants show as they do everywhere else. Its colours are taken from the streamed photo, class by class, so that the two meet without a line.

## A new site

Write `sites/<name>.json` (copy `lc39a.json`):

- `marker`, `boundsENMetres`: the launch point and the plate's square in metres from it.
- `compoundWays`: the OSM outline the plate covers. `compoundEN`: outlines in metres from the marker, where the map has none. `featherM`: how softly it ends (14).
- `photo`, `reference`: the NAIP photo of the site, and a finished site to take laid ground from where this one is unfinished.
- `pads`: launch pads by `lat`/`lon` or `eastNorth`, with `circleM` for a plain concrete circle. Without it the marker is the only pad.
- `roads`: roads of our own, `widthM` and `line`, with bends rounded.
- `roadSurface`: what the map's roads of one kind are made of (`asphalt` unless said).
- `surfaces`: parts of the finished ground by `way` or `outlineEN`. `colours`: sRGB of `gravel`, `concrete`, `asphalt` where the photo has no finished ground to measure.
- `levels`: what `level.py` levels in a height layer, because the survey is older than the site.
- `finishedWays`: works that are drawn finished, and why. `all` for the whole compound, `ground` for what lies between (`grass` unless said). `removedWays`: structures left out, and why.
- `basins`: ponds to cut below sea level, so the game's water fills them. Only LC-39A has a survey to cut them into (`tools/buildings/lc39a_relief.py`).
- `plants`: `streamed` leaves everything outside the compound to the streamed plant map, where nothing tall grows.
- `lidar`: point cloud for the plants and the bare earth under it.

## Run

```powershell
$data = $env:EARTHSTREAM_DATA  # set during setup
$geo = "$data/venv/Scripts/python.exe"
$gen = "$data/sitegen/venv/Scripts/python.exe"
$env:TMP = $env:TEMP = "$data/sitegen/tmp"
$tool = 'tools/buildings/sitegen'
$site = 'lc39a'
$root = "$data/work/sites-next"   # keep outputs separate from live data
& $geo "$tool/level.py" $site --root $root        # only with `levels` in the settings
& $geo "$tool/facility.py" $site --root $root
& $geo "$tool/lights.py" $site --root $root
& $gen "$tool/generate.py" facility $site --root $root
& $gen "$tool/generate.py" relief $site --root $root
& $geo "$tool/materials.py" $site --root $root
& $geo "$tool/plants.py" $site --root $root
& $geo "$tool/pack.py" $site --root $root
```

`facility.py` makes the guide (the photo with works filled in and shadows taken out, and the map's surfaces), the coverage and the streamed photo to match. Generation takes about 40 s a picture on an RTX 3070 Ti. For sharper ground add `--tiles 3` to `generate.py facility` and then to `generate.py relief` (each needs the same call without `--tiles` first, whose result is kept as `*-<seed>-1m.png` and sets each tile's broad tone): the plate is drawn in 3 x 3 overlapping tiles of 448 m at 2 pixels a metre, feathered together, 2048 px. About 4 minutes a picture. `materials.py` takes either size (1 or 2 px/m) and always bakes 8 px/m; the masks stay at 1 m. Outside the coverage the 1 m drawing is kept. `--reuse` takes tiles already in `tiles-<seed>/`. Look at `pbr-<seed>/blend.png`, the plate on the streamed photo, before going on, and try another `--seed` when the model has invented something. For LC-39A then run `tools/buildings/merge_buildings.py --site lc39a --out <root>/buildings/lc39a` and `prepare_site.py lc39a --root <root>`: the mound takes its colours from this plate's albedo.

## Rules

- Surfaces come from the map (`classes.png`), never from the generated picture. Only filtered variation of the AI relief goes into the cosmetic height: 44 mm for vegetation, 22 mm gravel, 7 mm asphalt, 4 mm concrete, zero for water. Never add it to terrain or collision.
- The generated picture has one metre a pixel (two with `--tiles`). Surfaces are drawn over it from the map at the plate's own resolution, so their edges are sharp, and finer grain is added.
- In finished works every pad and every dead end gets a short road to the nearest one. The map has no such roads: they are ours.
- Water is only where the map has it. Anything else dark and blue in the generated picture is greyed.
- Colour is sRGB, everything else linear. OpenGL normals (+Y north), perceptual roughness, no metalness.

## The plate file

Little-endian: `ESMT`, version 3, side (8192: 12.5 cm a texel over 1024 m), layers (u32), latitude and longitude of the marker (f64), west, south, east and north in metres (f32), zeros to 64 bytes, then two BC7 layers (`bc7.py`) with mips down to 1x1, then the SHA-256 of the layers. Layer 0 is colour and roughness. Layer 1 is normal x and y, height centred on 128, and coverage. `src/EarthStream.Core/Sites/SitePlate.cs` reads it. Builds up to 19d232a read `facility.esmat` instead, which this no longer writes.

## Setup

Python 3.13, 8 GiB of GPU memory and about 27 GiB for the models; the loader moves them between RAM and GPU. `fetch_models.py` checks the pinned SHA-256 of every file. Read the licences and model cards before distributing anything.

For a fresh environment install `tools/buildings/requirements.txt` in the geographic one, and in the generation one PyTorch 2.9.1 with CUDA 12.8, Diffusers 0.36.0, Accelerate 1.12.0, Transformers 4.57.6, Pillow, NumPy, Safetensors and Requests. Install Diffusers 0.37.1 with `--target $data/sitegen/klein-lib --no-deps` for FLUX.

## LC-39A's separate deck candidates

`guides.py` and `generate.py sdxl` or `klein` make close-up apron textures for the raised deck. They were trials. The deck's texture is made by `esbuildings/cape_plate.py`.

### Raised pad coordinates and provenance

The control image is north-up, centred 6.5 m west of the launch marker. It covers the full 143 by 176 m plate including both trench openings. The final crop maps directly to the existing 1024 by 1168 atlas slot. Use `--osm <saved-map.json>` on the guide step to reproduce a specific snapshot. The default requests the latest OpenStreetMap extract. Review the object IDs and layout after any map update.

- [OpenStreetMap contributors](https://www.openstreetmap.org/copyright), ODbL. The 17 December 2026 pull contains edits up to 14 December 2026. The [pad way](https://www.openstreetmap.org/way/568771622) was last edited 26 March 2024. Use the retaining wall, rail lines and pad footprint as evidence. Exclude separate building meshes from the albedo guide. The model perimeter, slab joints, ring and safety lines are design choices.
- Contains modified Copernicus Sentinel data (2026). [Sentinel-2 L2A](https://registry.opendata.aws/sentinel-2-l2a-cogs/) scene S2A_17RNM_20261207_0_L2A supplies regional colour at 10 m per pixel. The centre of the 20 m scene classification layer was clear. Later passes had cloud or shadow near the site.
- NOAA NGS Hurricane Milton response, 13 October 2024. A sample from the concrete approach supplies local material detail. The camera date is separate from the target layout date.

### Two independent candidates

[SDXL](https://huggingface.co/stabilityai/stable-diffusion-xl-base-1.0) starts from noise. [ControlNet](https://huggingface.co/xinsir/controlnet-canny-sdxl-1.0) receives only edges. [IP-Adapter Plus](https://huggingface.co/h94/IP-Adapter) encodes the concrete and satellite references separately, weighted 85% and 15%. The [FP16 VAE](https://huggingface.co/madebyollin/sdxl-vae-fp16-fix) decodes the result. Adjust `--control`, `--style` or `--steps` for SDXL. [FLUX.2 klein 4B](https://huggingface.co/black-forest-labs/FLUX.2-klein-4B) instead uses three image references with text instructions. Both support `--seed`.

Review the placement of marks at the bridge, wall ends, rail curves and building bases. Reject invented objects or baked-in shadows. A generated marking is not evidence of a real feature. Output goes to `$data/sitegen/lc39a/<model>-<seed>.png`. Neither pipeline deploys anything or modifies the previous texture.

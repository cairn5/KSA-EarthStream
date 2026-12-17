# LC-39A facility plate and separate raised pad

Run from the repository root. This is an offline authoring tool. A run synthesizes every pixel of a candidate albedo. The launch point, mesh, collision, and existing site pack stay unchanged. Keep the models and generated imagery outside Git.

## Local setup

The machine used for the first run has Python 3.13.15, an RTX 3070 Ti with 8 GiB and the two existing Python environments below. The model loader uses sequential CPU offload, so keep ample system RAM available. The two bundles total about 27 GiB on disk. The downloader checks the pinned SHA-256 of every Safetensors file and Git blob IDs of auxiliary files. Review the licence files and model cards before distribution.

```powershell
$root = 'D:\KSAData\sitegen'
$geo = 'D:\KSAData\venv\Scripts\python.exe'
$gen = "$root\venv\Scripts\python.exe"
$env:TMP = "$root\tmp"
$env:TEMP = "$root\tmp"
$env:PIP_CACHE_DIR = "$root\tmp\pip"
& $gen tools/buildings/sitegen/fetch_models.py
& $geo tools/buildings/sitegen/guides.py
& $geo tools/buildings/sitegen/facility.py
& $gen tools/buildings/sitegen/generate.py facility --seed 45
# Optional close-up apron candidates for the separate raised pad
& $gen tools/buildings/sitegen/generate.py sdxl
& $gen tools/buildings/sitegen/generate.py klein
```

For a fresh environment install the geospatial packages from `tools/buildings/requirements.txt` in the geographic environment. In a separate generation environment install PyTorch 2.9.1 with CUDA 12.8, Diffusers 0.36.0, Accelerate 1.12.0, Transformers 4.57.6, Pillow, NumPy, Safetensors and Requests. Install Diffusers 0.37.1 with `--target D:/KSAData/sitegen/klein-lib --no-deps` for the isolated FLUX pipeline. Model loading and inference run offline after setup. Inputs to the guide step include the NOAA tile downloaded by `tools/buildings/lc39a_surface.py`.

## Facility plate

The facility command generates the whole 1024 m square at 1 m per pixel in one FLUX pass. Use the same saved extract as the pad guide. The launch marker lies at (512, 448) from top left. The rectangle covers the [compound](https://www.openstreetmap.org/way/1316188252) and extends south through the integration hangar. See `facility.json` for local bounds and source dates. The primary reference is [USDA NAIP, 30 July 2025](https://planetarycomputer.microsoft.com/api/stac/v1/collections/naip/items/fl_m_2808028_nw_17_030_20250730), originally 30 cm per pixel. The service supplies a 2048 pixel crop, reprojected to the 1024 pixel generation grid. The second input overlays mapped surface classes on this grid. The separate pad workflow uses Sentinel and NOAA. Roof footprints are treated as foundation pads. Inspect for invented structures and position errors before use. This is an offline preview with no terrain blending or runtime installation.

## Raised pad coordinates and provenance

The control image is north-up, centred 6.5 m west of the launch marker. It covers the full 143 by 176 m plate including both trench openings. The final crop maps directly to the existing 1024 by 1168 atlas slot. Use `--osm <saved-map.json>` on the guide step to reproduce a specific snapshot. The default requests the latest OpenStreetMap extract. Review the object IDs and layout after any map update.

- [OpenStreetMap contributors](https://www.openstreetmap.org/copyright), ODbL. The 17 December 2026 pull contains edits up to 14 December 2026. The [pad way](https://www.openstreetmap.org/way/568771622) was last edited 26 March 2024. Use the retaining wall, rail lines and pad footprint as evidence. Exclude separate building meshes from the albedo guide. The model perimeter, slab joints, ring and safety lines are design choices.
- Contains modified Copernicus Sentinel data (2026). [Sentinel-2 L2A](https://registry.opendata.aws/sentinel-2-l2a-cogs/) scene S2A_17RNM_20261207_0_L2A supplies regional colour at 10 m per pixel. The centre of the 20 m scene classification layer was clear. Later passes had cloud or shadow near the site.
- NOAA NGS Hurricane Milton response, 13 October 2024. A sample from the concrete approach supplies local material detail. The camera date is separate from the target layout date.

## Two independent candidates

[SDXL](https://huggingface.co/stabilityai/stable-diffusion-xl-base-1.0) starts from noise. [ControlNet](https://huggingface.co/xinsir/controlnet-canny-sdxl-1.0) receives only edges. [IP-Adapter Plus](https://huggingface.co/h94/IP-Adapter) encodes the concrete and satellite references separately, weighted 85% and 15%. The [FP16 VAE](https://huggingface.co/madebyollin/sdxl-vae-fp16-fix) decodes the result. Adjust `--control`, `--style` or `--steps` for SDXL. [FLUX.2 klein 4B](https://huggingface.co/black-forest-labs/FLUX.2-klein-4B) instead uses three image references with text instructions. Both support `--seed`.

Review the placement of marks at the bridge, wall ends, rail curves and building bases. Reject invented objects or baked-in shadows. A generated marking is not evidence of a real feature. Output goes to `D:/KSAData/sitegen/lc39a/<model>-<seed>.png`. Neither pipeline deploys anything or modifies the previous texture.

## Facility materials

After generating facility seed 45, keep the same site inputs and run these commands from the repository root.

```powershell
& $gen tools/buildings/sitegen/generate.py relief --seed 45
& $geo tools/buildings/sitegen/materials.py --seed 45
```

The output directory is `lc39a/pbr-45` under the data root. The 4096 square maps share the north-up facility bounds. FLUX generates the colour and relief references at 1 m per pixel. The bake rasterizes the mapped classes at 25 cm per pixel and adds seeded detail. Only filtered local variation in the AI relief contributes to displacement. The peak cosmetic offsets are 44 mm for vegetation, 22 mm for gravel, 7 mm for asphalt, 4 mm for hardstands and zero for water. These are artistic choices. All outputs are offline assets. Never add this height channel to terrain or collision.

Load albedo as sRGB. Load other maps as linear data. Use OpenGL tangent normals (+Y north), perceptual roughness and zero metalness. Decode unsigned 16-bit displacement using the formula in material.json after conversion to float. The preview uses an overhead camera and angled light with GGX highlights. Review for residual shadows and invented objects before runtime use.

## Runtime material

Run `& $geo tools/buildings/sitegen/pack.py` after the bake. The game reads
`<dataRoot>/sitegen/lc39a/facility.esmat` near LC-39A. This local asset stays outside Git.
It contains a 16-byte LC39/version/size/layer header, two 4096-square RGBA8 mip chains
through 1x1, and a SHA-256 digest over the payload. Layer 0 stores sRGB colour and linear
roughness. Layer 1 stores normal XY, signed cosmetic displacement centred on 128, and a spare byte.
The GPU allocation is about 171 MiB within 40 km and releases beyond 60 km. The shader uses
the height for a bounded parallax offset. Remove the pack before starting to use streamed imagery alone.

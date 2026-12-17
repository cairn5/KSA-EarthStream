# Launch complex generation for the 2025–26 site layouts

Start with LC-39A. Reuse the same layer contracts at Starbase, keeping a separate observation history for each facility. All generation runs offline. The game consumes the existing height, ground-page and mesh formats.

## Pick a dated state

1. Choose a single target day within 2025–26 per site based on the best available dated aerial coverage. Record the source acquisition date, licence, resolution, footprint, estimated registration error and checksum for every input. Check each change against a dated overhead or oblique view. An OSM extract date alone cannot establish completion.
2. Reproject bare earth, image tiles and footprints to one east/north grid centred on the game marker. Register using stable pavement corners and road junctions. Keep roof lean corrections separate from ground alignment. Reject or flag registrations over one source pixel.
3. Classify each object as observed, inferred, removed or unresolved on the target date. Keep 2024 Milton and NAIP imagery as older evidence. Use earlier lidar for stable slopes only. If no 2025–26 images cover an area, label its reconstruction as inferred and retain the input dates in the review report. Never present generated detail as evidence of construction.

## Build the plate

- **Geometry.** Maintain one set of breaklines for the level deck, trench lips, ramp, retaining walls and terrain cut. Fit slopes to accepted survey samples. Share the perimeter and elevation between the terrain seam and the custom mesh. Validate spawn, collision and rendered deck heights independently. Keep launch clearance, roads, shorelines and structural edges under explicit geometric control.
- **Masks.** Rasterise surveyed surfaces, current and obsolete footprints, projected roofs and their shadows. Subtract protected features. Log the reason behind each edit region, including occlusions under new 3D assets. Keep untouched terrain pixels immutable.
- **Ground.** Use nearby same-material samples for a deterministic baseline. For difficult gaps try masked diffusion in 512 px tiles with 96 px overlap. At 25 cm per pixel these cover 128 m each. Anchor tile origins to the site grid, derive fixed seeds from tile coordinates and record model revision and settings. Match colour to the surrounding material, blend only within masks and copy all protected pixels back exactly. Generate concrete joints, painted stripes and fine material detail separately in metres. Avoid baking a second set of shadows into albedo.
- **Output.** Assemble the full mosaic before producing mip levels and gutters with the existing site preparer. Write a new staged version, preserve the previous bake and review original, baseline and generated results side by side. Distribute approved derived assets only after checking source rights.

## Acceptance checks

Hide known pavement patches in dated imagery and compare the fill against the held-out originals. Reject new objects, false lines, duplicate shadows and seams. Require zero changed pixels outside the allowed mask before compression. Use the simpler fill wherever diffusion offers no visible benefit. Inspect both trench mouths, the flat deck, the low approach and the same view after crossing a terrain LOD boundary. Check building bases again when streamed terrain replaces the initial ground.

## Local tools and alternatives

[Qwen Image Edit 2511](https://huggingface.co/Qwen/Qwen-Image-Edit-2511) reports improved visual consistency and geometric reasoning. Its published [transformer](https://huggingface.co/Qwen/Qwen-Image-Edit-2511/tree/main/transformer) and [text encoder](https://huggingface.co/Qwen/Qwen-Image-Edit-2511/tree/main/text_encoder) together take about 57.5 GB. The full weights exceed the free space on this workstation. Quantisation and offloading are separate experiments. Use a controlled comparison on the same masks before considering any change.

The first local candidate is [Stable Diffusion 1.5 Inpainting](https://huggingface.co/stable-diffusion-v1-5/stable-diffusion-inpainting/tree/8a4288a76071f7280aedbdb3253bdb9e9d5d84bb), FP16 Safetensors with the safety checker. It has an explicit edit mask and a smaller footprint. Follow the [Diffusers inpainting guidance](https://huggingface.co/docs/diffusers/en/using-diffusers/inpaint) and enforce the output mask again in the compositor. The model has no survey accuracy guarantee.

The isolated working directory is `D:\KSAData\sitegen`. Recheck CUDA and mask isolation using `.\venv\Scripts\python.exe .\smoke.py` there. This synthetic test establishes execution and mask handling only. It does not approve a site texture.

The local RTX 3070 Ti passed the synthetic smoke test on 17 December 2026 using PyTorch 2.9.1 with CUDA 12.8. The 20-step inference took 2.15 seconds with 3.18 GiB peak PyTorch allocation. The composite changed pixels in the selected patch while preserving all exterior pixels. The model, virtual environment and smoke script live on the data drive outside git.

# Launch complex generation for the 2025–26 site layouts

Start with LC-39A. Reuse the same layer contracts at Starbase, keeping a separate observation history for each facility. All generation runs offline. The game consumes the existing height, ground-page and mesh formats.

## Pick a dated state

1. Choose a single target day within 2025–26 per site based on the best available dated aerial coverage. Record the source acquisition date, licence, resolution, footprint, estimated registration error and checksum for every input. Check each change against a dated overhead or oblique view. An OSM extract date alone cannot establish completion.
2. Reproject bare earth, image tiles and footprints to one east/north grid centred on the game marker. Register using stable pavement corners and road junctions. Keep roof lean corrections separate from ground alignment. Reject or flag registrations over one source pixel.
3. Classify each object as observed, inferred, removed or unresolved on the target date. Keep 2024 Milton and NAIP imagery as older evidence. Use earlier lidar for stable slopes only. If no 2025–26 images cover an area, label its reconstruction as inferred and retain the input dates in the review report. Never present generated detail as evidence of construction.

## Build the plate

- **Geometry.** Use measured bare-earth elevations for the mound, trench and ramp. Fit the model to those elevations. Keep bridge support separate from terrain. Validate spawn, collision and rendered deck heights independently. Keep launch clearance, roads, shorelines and structural edges under explicit geometric control.
- **Layout**. Use the current OpenStreetMap pad boundary, nearby structures, rails and retaining wall alongside the surveyed geometry. Separate mapped edges from inferred lane and pavement detail. Keep both grids north-up. The 1,024 m square facility plate is centred 64 m south of the LC-39A marker to cover the integration hangar. The separate raised pad texture is centred 6.5 m west of the marker.
- **Ground**. Generate a new albedo across the entire compound including its perimeter road, tank farms, drainage, eastern works and integration area. Use the July 2025 NAIP aerial for facility materials and the December 2026 map extract for layout. The separate close-up deck workflow uses Sentinel and NOAA. Omit buildings, vehicles and lighting baked into the source photographs. Keep surveyed heights independent of the generated image.
- **Output**. Follow the [local generation instructions](../../tools/buildings/sitegen/README.md) for the full facility preview at 1 m per pixel. Reserve the 1024 by 1168 atlas slot for the raised pad alone. Preserve the current procedural bake during evaluation. Distribute derived assets only after checking source rights.

## Acceptance checks

Overlay the guide on the result, measure the position of the launch point, and check the bridge edges at both mouths. Reject invented hardware, false markings, directional shadows, smeared material boundaries and implausible wear. Inspect both trench entrances, the flat deck, the low approach and the same view after crossing a terrain LOD boundary. Check building bases again when streamed terrain replaces the initial ground.

## Local models

The workstation has two independent full-image options. SDXL with ControlNet and IP-Adapter Plus separates layout strength from reference strength. FLUX.2 klein 4B receives the NAIP photo and surface plan together for the facility. Both use CPU offloading on the 8 GiB GPU. Pinned model revisions and checksums live in `tools/buildings/sitegen`. The weights stay on the data drive.

The prior SD 1.5 masked smoke test is independent of the whole-plate workflow. [Qwen Image Edit 2511](https://huggingface.co/Qwen/Qwen-Image-Edit-2511) remains a candidate for a future comparison. Its full weights would require substantially more memory traffic on this workstation.

## LC-39A elevation evidence

The [USGS point cloud](https://www.sciencebase.gov/catalog/item/63402403d34e342aee073860) carries the 2018 Florida project name. GPS times on 106,797 cached returns within 60 Web Mercator units of the marker span 2019-01-06 20:12:38 to 20:12:58 UTC. Use stable slopes as a baseline. Verify later construction separately. Keep generated displacement cosmetic.


## Survey rendering at LC-39A

`tools/buildings/lc39a_relief.py` projects the local USGS 3DEP bare-earth DEM onto a north-up 1023 by 1023 metre-sampled grid centred 64 m south of the marker. Row 447, column 511 is the launch point. The grid stores NAVD88 centimetres. Apply the same datum offset in the physics sampler and the GPU upload.

When the full survey is published, the GPU reads a stationary copy below the header row of tile 11. Terrain uses the measured elevations through 480 m from the grid centre on each axis and blends into normal height streaming by 511 m. Old saves can withhold pages through the usual ground guard. The 16 by 32 m bridge has a separate level vehicle support at 14.1 game metres while the Cape prefab is detached. Plate visibility has no effect on elevation.

The bare-earth model predates recent construction. Compare new mesh geometry to the survey at the edges and approach. Correct mismatched structures in the model, without excavating the terrain.

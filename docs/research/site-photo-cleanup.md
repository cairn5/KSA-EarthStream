# Site photo cleanup

LC-39A and Starbase now have optional prepared site packs. Each contains a second set of textured meshes and a sparse ground layer. `sitePhotoCleanup = true` selects them at startup when building materials are enabled. Set it to false before starting to use the original sets. The photo switch is independent of the terrain settings.

## Reproduce

Start with the merged Starbase and LC-39A v2 packs, including the original `trim` files. The existing data environment has the Python dependencies. The commands read local data only.

```powershell
$python = 'D:\KSAData\venv\Scripts\python.exe'
& $python tools/buildings/prepare_site.py lc39a
& $python tools/buildings/prepare_site.py starbase_merged2
& $python -m pytest tools/buildings/tests -q
dotnet run --project tests/EarthStream.Core.Tests -p:DeployToMods=false -- Site
```

Use `--root` on the preparation commands for a different data root. Starbase writes `prepared/v2/<first 16 hex digits of the uppercase SHA256 of original manifest.json>`. LC-39A writes v3 with the custom plate and its own atlas region. The loader checks v3, v2, then v1 by original manifest hash, reading the 16-digit name first and a full 64-digit name (folders prepared before December 2026) second. The full hash put Starbase's texture paths over Windows' 260-character limit on Borea installs, and the game could not open them. The tool renders comparisons before renaming the staging directory. It refuses to overwrite a completed preparation. For another pass on identical inputs, first archive that version outside the lookup path. Rebuilding the original manifest changes its hash and automatically restores the original scenery until a matching preparation exists.

- `comparison.jpg` shows matched camera views of the old and new meshes on the source photo. The right column reads the actual level 16 corrections. To repeat just those renders under the default data root run `python tools/buildings/compare_sites.py`.
- The named region JPEGs show the ground before and after preparation, without geometry.
- `review.csv` and `review.json` record each building's model height, available older lidar height, chosen roof flight and displacement, and whether its ground was treated. The 90th percentile is calculated inside the footprint at one metre spacing with a half-metre inset. The survey may predate construction.
- `ground/f3/L13.pack` through `L18.pack` are standard ESPK files. An IO worker applies corrections to the final page supplied by local or on-demand layers. The correction alpha controls RGB blending in linear light and leaves the underlying coverage alpha alone. There is no cache invalidation, additional GPU pool or shader change.

## Decisions on 16 December 2026

The Starbase factory represents the mapped layout from the December 2026 OSM extract. This is a composite. A map download date does not establish when construction finished. The campus uses NAIP 2024 for ground and roof imagery wherever the flight covers it. Its edges feather into the existing mosaic. The other regions can still show older NOAA imagery. At LC-39A the lidar predates the October 2024 Milton flight and the map. A newer map does not establish that a roof exists in an older image.

| Structure | Evidence and decision |
| --- | --- |
| Mega Bay | 2023 lidar P90 of 99.42 m agrees with the model. The NAIP roof lies 35 m west of the footprint. |
| Mega Bay 2 | The lidar measured 1.87 m. The later flight clearly shows a roof 37.5 m west and 1 m north of the footprint. Keep the mapped hall. |
| Starfactory | Most lidar returns from the roof are near 16 m. Carry the observed higher sections into a continuous shell following the mapped perimeter. |
| Gigabay | Neither flight shows the completed hall. Use the map dimensions and procedural cladding, doors and roof. |
| Cape integration hangar | Sample the Milton flight 10 m east and 3.5 m north of the footprint. |

The four production models are approximations. Door layouts, ribs, glazing, vents and loading docks are inferred. The near meshes use 1,030 to 2,266 triangles each. The distant meshes use 94 to 142. Within the factory region a mapped building at least 6 m tall with a lidar P90 below 3 m gets a plain roof unless explicitly reviewed. Open towers and crowns are excluded from roof alignment. Pad B retains the open frame, crown, anchor and IDs.

The six regions cover the Cape integration hangar, east and west industrial areas, Starbase factory, assembly area and Pad B. The review includes all 662 structures. Ground masks target 29 Cape and 24 Texas structures. They sweep between selected footprints and photographed roof positions, with separate treatment for newer bases and dark pixels in known shadow corridors. The ground under obscured objects is an estimate from nearby material. Narrow structures, pipes, uncertain matches and areas outside the masks can retain photographic detail or old shadows. The Cape launch surface and its fixed service structure remain outside the aerial correction masks. A [survey-derived model](14-lc39a.md#pad-elevation-before-streaming) covers the apron in v3.

The offline renders use flat terrain, no live shadows and a simplified source selection at imagery seams. They do not measure in-game lighting or frame time. Check low passes, shoreline colours, shadows, LOD transitions and page loading in a future approved flight.

## Sources

OpenStreetMap contributors (ODbL), USGS 3DEP, NOAA National Geodetic Survey Hurricane Milton emergency response imagery (13 October 2024), NOAA 2022?23 Starbase orthoimagery and USDA NAIP 2024. Original photos and generated site data remain under the data root, outside git.

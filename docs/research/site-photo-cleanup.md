# Site photo cleanup

LC-39A and Starbase now have optional prepared site packs. Each contains a second set of textured meshes and a sparse ground layer. `sitePhotoCleanup = true` selects them at startup when building materials are enabled. Set it to false before starting to use the original sets. Terrain height, physics and the launch pad clearance rules are unchanged.

## Reproduce

Start with the merged Starbase and LC-39A v2 packs, including the original `trim` files. The existing data environment has the Python dependencies. The commands read local data only.

```powershell
$python = 'D:\KSAData\venv\Scripts\python.exe'
& $python tools/buildings/prepare_site.py lc39a
& $python tools/buildings/prepare_site.py starbase_merged2
& $python -m pytest tools/buildings/tests -q
dotnet run --project tests/EarthStream.Core.Tests -p:DeployToMods=false -- Site
```

Use `--root` on the preparation commands for a different data root. Under each source pack the output is `prepared/v1/<uppercase SHA256 of original manifest.json>`. The tool renders comparisons before renaming the staging directory. It refuses to overwrite a completed preparation. For another pass on identical inputs, first archive that version outside the lookup path. Rebuilding the original manifest changes its hash and automatically restores the original scenery until a matching preparation exists.

- `comparison.jpg` shows matched camera views of the old and new meshes on the source photo. The right column reads the actual level 16 corrections. To repeat just those renders under the default data root run `python tools/buildings/compare_sites.py`.
- The named region JPEGs show the ground before and after preparation, without geometry.
- `review.csv` and `review.json` record each building's model height, available older lidar height, chosen roof flight and displacement, and whether its ground was treated. The 90th percentile is calculated inside the footprint at one metre spacing with a half-metre inset. The survey may predate construction.
- `ground/f3/L13.pack` through `L18.pack` are standard ESPK files. An IO worker applies corrections to the final page supplied by local or on-demand layers. The correction alpha controls RGB blending in linear light and leaves the underlying coverage alpha alone. There is no cache invalidation, additional GPU pool or shader change.

## Decisions on 16 December 2026

Open towers and their crowns cannot establish the rooftop displacement of neighbouring buildings. The Cape hangar crop moves 10 m east and 3.5 m north on the Milton image. Starbase Mega Bay uses NOAA with a 2.5 m east and 27 m south shift. Mega Bay 2 uses NAIP 2024 with a 37.5 m west and 1 m north shift. The 2023 lidar alone had incorrectly ruled it out. Starfactory uses the newer flight. Gigabay retains a plain roof because neither flight shows its finished roof. The Pad B tower body uses the same open frame generator as the Cape, retaining its anchor, height, crown and template IDs.

The six regions cover the Cape integration hangar, east and west industrial areas, Starbase factory, assembly area and Pad B. The review includes all 662 structures. Ground masks target 29 Cape and 23 Texas structures. They sweep between selected footprints and photographed roof positions, with separate treatment for newer bases and dark pixels in known shadow corridors. The ground under obscured objects is an estimate from nearby material. Narrow structures, pipes, uncertain matches and areas outside the masks can retain photographic detail or old shadows. The protected Cape launch surface and its fixed service structure remain outside the corrections.

The offline renders use flat terrain, no live shadows and a simplified source selection at imagery seams. They do not measure in-game lighting or frame time. Check low passes, shoreline colours, shadows, LOD transitions and page loading in a future approved flight.

## Sources

OpenStreetMap contributors (ODbL), USGS 3DEP, NOAA National Geodetic Survey Hurricane Milton emergency response imagery (13 October 2024), NOAA 2022?23 Starbase orthoimagery and USDA NAIP 2024. Original photos and generated site data remain under the data root, outside git.

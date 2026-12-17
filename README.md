# EarthStream

Real Earth for Kitten Space Agency: aerial photos, real terrain, buildings and night lights, streamed in as you fly.

<table>
<tr>
<td><img src="docs/images/lc39a.jpg" alt="LC-39A from the air"></td>
<td><img src="docs/images/city.jpg" alt="A city and its coast"></td>
</tr>
<tr>
<td><img src="docs/images/launch.jpg" alt="A Starship launching over a coast"></td>
<td><img src="docs/images/night.jpg" alt="The night side of Earth from orbit"></td>
</tr>
</table>

## Features

- Streamed imagery of the whole Earth: Sentinel-2 everywhere, aerial photos where published (US, France, Spain, Switzerland, Austria, Netherlands).
- Real terrain heights: 30 m everywhere, 1 m lidar in the contiguous US, with fixes for coasts, lakes and launch pads.
- Roads and railways from OpenStreetMap painted into the ground.
- Buildings anywhere from OpenStreetMap and Overture, with photo roofs, plus pylons, wind turbines, masts and water towers, and parked cars.
- Trees and plants by place, from a canopy height map.
- Night lights from NASA's map, with street lamps and lit windows close up.
- Finished launch sites at LC-39A and Starbase, with working floodlights.
- Predicts where your vehicle is heading and fetches that ground first.
- On-disk cache with a size limit.

## Requirements

- Kitten Space Agency v2026.12.7.6067 (the version it is tested on; other versions log a warning and fall back to stock where a hook does not fit).
- [StarMap](https://github.com/StarMapLoader/StarMap) mod loader. Harmony is built in (Lib.Harmony 2.4.2), so there is nothing else to install.
- A graphics card with about 1 GB of spare video memory, and a network connection for the first visit to any place.
- About 20 GB of disk for the cache by default.

## Install

Put the `EarthStream` folder (the contents of `mod/`) in the game's `mods` folder, next to your other StarMap mods, and start the game. The window opens with Ctrl+Shift+E.

## Settings

Everything is in `mod/mod.toml`, one commented line per key. The two you are most likely to want:

- `cacheMaxGB` (default 20): disk the baked pages may take. Least recently used pages go first.
- `cacheRoot`: where the cache lives (default `<dataRoot>\cache`). `fetchOffline = true` uses only what is already cached.

If a game update breaks something, `safeMode = true` loads only the shader swap and no streaming.

## Data and credits

- Imagery: Contains modified Copernicus Sentinel data (Sentinel Hub 120 m mosaic; ESA WorldCover 2021, CC-BY 4.0). Optionally Earth Index Imagery V7 by Earth Genome (CC-BY 4.0). Aerials from NOAA, USGS NAIP and national map services.
- Heights: Copernicus DEM GLO-30 (DLR, Airbus, ESA), GEDTM30 by OpenGeoHub (CC BY 4.0), USGS 3DEP 1 m (public domain).
- Maps and buildings: (c) OpenStreetMap contributors, Overture Maps Foundation (ODbL); Microsoft and Google footprints through Overture.
- Trees: Meta and WRI High Resolution Canopy Height Maps (CC BY 4.0).
- Night lights: NASA Black Marble 2016 (Suomi NPP VIIRS), via NASA GIBS.

The full credits are shown in the "EarthStream on-demand" window in game.

## Licence

No licence file is in the repository yet.

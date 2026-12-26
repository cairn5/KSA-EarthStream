# EarthStream

Real Earth for Kitten Space Agency: aerial photos, real terrain, buildings and night lights, streamed in as you fly.

**Note: this mod can cause high data usage, not recommended on a metered plan**

<table>
<tr>
<td><img src="docs/images/lc39a.jpg" alt="LC-39A from the air"></td>
<td><img src="docs/images/cities.jpg" alt="Miami, New York, Paris, Houston and the Grand Canyon"></td>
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
- LC-39A and Starbase ship with local ground, buildings, plant masks and floodlights, plus the LC-39A water tower and Starbase parking and fences. The site surfaces and props appear at full opacity as they load. Imagery outside the authored areas streams separately.
- Predicts where your vehicle is heading and fetches that ground first.
- On-disk cache with a size limit that never throws away the whole Earth's coarse imagery.

## Requirements

- Kitten Space Agency v2026.12.16.6121 (the version it is tested on; other versions log a warning and fall back to stock where a hook does not fit).
- StarMap mod loader. Harmony is built in (Lib.Harmony 2.4.2), so there is nothing else to install.
- A network connection for the first visit to any place.
- Up to 30 GB of disk for the cache by default.

## Install

Download `EarthStream-<version>.zip` from [Releases](https://github.com/cairn5/KSA-EarthStream/releases) (not the source code: the zip has the built mod and the launch sites) and extract it into the game's `mods` folder, so that you have `mods\EarthStream`, next to your other StarMap mods. Or install it with Borea. Then start the game. The windows start hidden. Press Ctrl+Shift+E to open them or set `showWindow = true` in `mod.local.toml`.

The first time you fly somewhere you will see the game's own ground at first: the imagery is downloaded and baked as you fly, and appears over the next seconds to minutes. Once it is in the cache it is there at once, also offline.

To update, extract the new zip over the old `EarthStream` folder. Removing the mod leaves the shared cache in place.

## Where things live

Each profile keeps its settings and launch sites in `mods\EarthStream`. All profiles under the same Windows account share `%LOCALAPPDATA%\EarthStream\cache`, including the cache size sliders. The default 30 GB page limit covers all profiles together. The cache keeps coarse global imagery and removes the least recently used finer pages first.

Older caches stay where they are. To reuse one, set `cacheRoot` in `mod.local.toml` to its full path, or use `cacheRoot = "cache"` for the old folder beside the mod. Changing `dataRoot` alone no longer changes the cache location.

## Settings

Everything is in `mod.toml`, one commented line per key. Put your own changes in a `mod.local.toml` beside it (an `[EarthStream]` table with the keys you change): it wins over `mod.toml`, and an update does not overwrite it. The ones you are most likely to want:

- `cacheMaxGB` (default 30): disk the baked pages may take.
- `cacheRoot` defaults to the shared folder. Only one running game or prefetch process can use a cache at a time. Choose a separate folder for simultaneous sessions. Relative paths start at the mod folder. `fetchOffline = true` uses only cached data.

If a game update breaks something, `safeMode = true` loads only the shader swap and no streaming.

## Data and credits

- Imagery: Contains modified Copernicus Sentinel data (Sentinel Hub 120 m mosaic; ESA WorldCover 2021, CC-BY 4.0). Optionally Earth Index Imagery V7 by Earth Genome (CC-BY 4.0). Aerials from NOAA, USGS NAIP and national map services.
- Heights: Copernicus DEM GLO-30 (DLR, Airbus, ESA), GEDTM30 by OpenGeoHub (CC BY 4.0), USGS 3DEP 1 m (public domain).
- Maps and buildings: (c) OpenStreetMap contributors, Overture Maps Foundation (ODbL); Microsoft and Google footprints through Overture.
- Biomes: RESOLVE Ecoregions 2017 (CC BY 4.0).
- Launch sites: USGS NAIP aerials and 3DEP lidar (public domain); buildings from OpenStreetMap and Overture (ODbL).
- Trees: Meta and WRI High Resolution Canopy Height Maps (CC BY 4.0).
- Night lights: NASA Black Marble 2016 (Suomi NPP VIIRS), via NASA GIBS.

The full credits are shown in the "EarthStream on-demand" window in game.

## Builds and releases

The same route as KSAero and AdvancedFlightComputer:

1. **CI** (`ci.yml`) runs on every pull request and every push to `main`: the C# offline tests, the launch-site and building Python tests, and the mod built against the game's reference assemblies, then packed with the launch sites into the release zip (kept as a run artifact for 7 days). `tests/sitedata` (about 14 MB) stands in for the data root in the tests; tests that need more of it skip themselves on CI.
2. **Nightly** (`nightly.yml`) publishes that zip as a pre-release once a day if `main` has changed, or when started by hand.
3. **Promote nightly** (`promote.yml`, by hand) turns a nightly into a draft release with the same zip. Publishing the draft is the release.
4. **Publish to SpaceDock** (`spacedock-publish.yml`) uploads a published release. It is skipped until the repository variable `SPACEDOCK_MOD_ID` is set.

Repository secrets: `KSAREFS_ID` and `KSAREFS_KEY` (read-only key for the reference assemblies; without them the mod build and the zip are skipped), later `SPACEDOCK_USERNAME` and `SPACEDOCK_PASSWORD`.

**Launch-site data.** The sites' ground plates and building sets are baked on a PC with the data root and are too big for git (a ground plate is 179 MB). They live in one zip on a pre-release tagged `sitedata-<date>`, which `tools/release/sitedata.json` pins by SHA-256; CI downloads it with `build/ci/fetch-sitedata.ps1`. After rebaking a site, run `tools/release/publish_sitedata.ps1` and commit the new `sitedata.json` in a PR. Those tags don't start with `v`, so Borea (`tag_prefix = "v"`) never takes them for the mod.

`tools/release/pack_release.ps1 -Build` makes the same zip locally from the data root.

## Licence

The code is MIT. See [LICENSE](LICENSE).

The data keeps its own licences. The bundled building sets are derived from OpenStreetMap and Overture data and are available under the [Open Database Licence](https://opendatacommons.org/licenses/odbl/). The release zip carries `LICENSE` and `CREDITS.md` with the details.

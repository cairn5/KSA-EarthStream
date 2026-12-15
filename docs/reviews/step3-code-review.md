# Step 3 code review notes

One section per build step.

## 1. Hitches (15 Dec)

### Causes, in the order found

| Cause | Cost | Fix |
|---|---|---|
| Tile decoding ran on the shared .NET pool at normal priority and kept all 16 logical cores busy. The game's main thread waits every frame for its own job threads, one of which runs below normal. | 100-590 ms, up to 32 hitches per sweep | `BakeThreads`: 1 to 4 threads at the lowest priority. `ConfigureAwait(false)` removed from EarthStream.Bake except `RangeFetcher`, so decoding stays there. |
| Page selection, bake planning and ready events on the main thread | own p99 4-7 ms | `SelectionWorker`, a planner thread (`Post*`), at most 16 ready events a frame |
| A tree-mask update made new textures, waited for the GPU, rewrote every ecotype's buffer and regenerated all clutter | 23 ms per update | `VegetationWindowGpu`: two fixed images, copied a band a frame over 24 frames, then the directory changes in place. Only ecotypes whose range the change reaches regenerate, 6 frames apart. |
| The on-demand window (open by default) took the fetcher lock every frame. That lock is held while a new fetcher lists its block cache on disk. | 12-37 ms, 114-143 ms at boot | The window's numbers are read on a pool thread 4 times a second. Other main-thread users of the bake locks try the lock and ask again later. |

### Behaviour that changed

- Selection results are used a frame or more after the view they were made for; the coarser parent shows meanwhile.
- `ClipStack` marks a slot table invalid when it is finer than anything wanted on its face. The shader steps down to the next valid level; `ClipStack.LookupDrawn` does the same for tests and the nadir readout.
- The vegetation window holds two images: about 46 MB of video memory, plus a 23 MB reused buffer in main memory.
- `Reapply` (the window's switches and the fail-soft) still waits for the GPU, about 20 ms. Only a click or an error reaches it.

### Checks

- Build; Bake 171, Core 167, Driver 119, Predict 74; ShaderCheck self-test. pytest 232 (run before the window and lock change, which touched no Python).
- Final build in game: `hitch-vegetation` twice, 5 window updates in each, and `hitch-sweep` once, all inside the budget.
- Not checked: a cold cache after the tree-mask and lock changes (the cold runs were earlier), other hardware, and a landed craft's collision clutter while the window moves.
- No unit test covers `VegetationWindowGpu`, `TryState` or `TryContains`.

### Not explained

See "Open" in the hitch section of `docs/HANDOFF-step3.md`.

## 2. Sun glint on water in the aerials (15 Dec, db3f72b)

- **Cause of the pale lagoon (Indian River):** the NAIP frames there photographed the sun's reflection. Not a bake fault; the Sentinel-2 page under it is right.
- **Fix:** where the land-cover map says water and the photo is much brighter than the layer below, the photo fades out (`LadderGrid.Glint`), and those texels are left out of the colour match. Land and causeways are untouched.
- Aerial `BakeVersion` 6 (8 with the stock map): cached aerials bake again once.
- Left: a purple-brown tint on part of the southern river.

## 3. Mesh arena (15 Dec, 79564fc)

- `MeshArena` adds its space to the game's shared vertex and index buffers before `ModLibrary.Bind`, then fills and frees blocks while the game runs: at most 1 MB copied a frame, space reused only after every frame in flight is done.
- Flown with a made-up city of 40,000 buildings (59 MB): +0.8 ms a frame, main thread p50 0.04 ms, max 0.23 ms, no hitches.
- Not tested: ray tracing switched on and off, other hardware. No unit test for `MeshArena` (it needs the game); `RangeAllocator` has them.

## 4. Roads (15 Dec)

### What was built

- `Maps/PmTiles`, `Maps/VectorTile`: readers for PMTiles v3 and vector tiles, no packages. Checked against Python's `pmtiles` and `mapbox-vector-tile` on two real tiles, and fed 400 damaged tiles.
- `Maps/MapTiles`: Overture's newest release is looked up once a session; `mapRoot` points at a copy of our own instead.
- `RoadLayer` (`ondemand_roads`, L13..L17, priority 60, cache group `maps`): transparent pages with roads, tracks, paths and railways. Config `onDemandRoads`, on.

### Decisions

- **L13, not L12, is the coarsest level.** Every road page is then finer than Sentinel-2, so the shader lays it over the ground by the same path as the aerials.
- **No page under an opaque photo**, and the map is not read there.
- **"No data" only where no road of any class crosses the page.** The camera walk stops under a no-data page, so a page with only a footpath has to exist (transparent) at L13.
- A road with any tunnel in it is left out whole; the part-ranges in the data are not read. Bridges are painted on the ground or water below.
- Widths come from the class. The data almost never states one.

### Fixed on the way

- **The prefetch tool's imagery was thrown away by the game.** It never loaded the game's height map, so its Sentinel-2 and aerial pages carried another version (3 and 6; the game wants 5 and 8). It now loads the map, has `--game-dir`, and refuses to bake without it. It also no longer counts pages of an old version as cached.
- Two workers could bake the same page at once, one as a job and one as another layer's dependency. The second now waits.
- Pages under a no-data page are no longer queued level by level.

### Checks

- Offline: build without warnings; Bake 181, Core 169, Driver 119, Predict 74, pytest 232, ShaderCheck self-test. (Driver and Predict run with `dotnet test`; `dotnet run` exits 0 without running anything.)
- In game, test profile, cache filled first: Baikonur and Paris (66 s), `hitch-sweep`, `hitch-vegetation`. Own main-thread time p50 at most 0.40, p99 at most 0.90, max 6.4 ms, all inside the budget. One frame of 30 ms in `hitch-sweep` `run-1km` with 0.8 ms of ours at most: the kind already listed as open.
- Mahia and the Cape were flown on an earlier build of the same day; pages were still loading there. The Cape photos are not painted over.
- Not checked: a place whose map fetch fails in game, other hardware, `mapRoot` with a copy of our own.

### Known

- On a cold cache a city shows the game's own trees until its tree-mask pages arrive (Paris, up to a minute).
- Wide boulevards drawn one lane group wide can sit beside their blurred Sentinel-2 image.

## 5. Buildings (15 Dec)

### What was built

- `Maps/CityTiles`: the buildings of one zoom 14 map tile, each in exactly one tile, with a height and a wall style for every one.
- `Buildings/Polygons`, `CityMesh`, `CityGrid` (Core, no game code): outline clean-up, triangles with holes, walls with storeys, flat and gabled roofs, foundations down the slope, and which block holds what.
- `CityRuntime`: plans blocks a few times a second on the main thread, builds them on the bake threads, two at a time, into the mesh arena. Config `onDemandBuildings` (on) and `meshArenaMB` (now 96).
- `tools/buildings/make_city_atlas.py` draws `mod/Textures/city_*.png` from scratch: seven wall styles and 32 roof colours.
- The prefetch tool takes `--layers buildings`.

### Decisions

- **Three kinds of block that add up**, so nothing is swapped as the camera nears: landmarks (the 40 biggest a km2) to 8 km, other large buildings to 4 km, small ones by quarter tile to 2 km.
- **Height:** mapped height, else storeys x 3.2 m, else by class, else the middle height of mapped buildings of that size in the tile, else by footprint.
- **Roof colour** is the nearest of 32 to the photo under the building, from pages already cached. Nothing is fetched for it.
- The Starbase set wins inside its own area; launch pads stay clear by their footprint plus 5 m.
- When the terrain under a block changes, the old block stays until the new one is ready.

### Measured offline (flat ground)

| Place | Blocks | Buildings | Mesh memory |
|---|---|---|---|
| London, South Bank | 175 | 34,127 | 62 MB |
| Houston, downtown | 104 | 24,752 | 36 MB |
| Houston, Johnson Space Center | 93 | 11,806 | 19 MB |
| Kennedy Space Center | 45 | 946 | 1.3 MB |

The slowest block took 24 ms to build, on a bake thread. Before the three kinds and simpler outlines London needed 155 MB.

### Fixed on the way

- After "Delete road cache" the map reader kept a closed source and roads failed for the rest of the session. Each read now opens its own; there is a test.
- A hole could be joined to its outline through its own corner, which lost half the roof. Found by a test.

### Not checked yet

- **Nothing here has been flown.** Planned for the night of 15 Dec: the look of the texture in the game's light, shadows, frame time over London, and the swap of blocks.
- `building_part` (towers on a podium) is not read: such a building is one block at its full height.

## 6. Dense plants (15 Dec)

### Why forest looked thin

The game plants a tree every 18.3 m at best, then thins that by a random pattern, by altitude (none below 7 m above sea level, so none in most of Florida) and by biome. Our mask could only take more away.

### What was built

- `ForestEcotypes`: two plant kinds of our own, made of the game's models. Trees on a 10 m grid to 3.5 km (three small kinds and one tall), shrubs on a 4 m grid to 600 m. No pattern, altitude or biome rule: only the canopy map decides.
- A "fill" mode in `EarthStreamClutter.glsl` and its C# replay: the share of the grid that grows follows the canopy density. Below 0.6 the map shows shrub, above it trees, so no page had to be baked again.
- Config `forestFill` (on), `forestSpacingM`, `forestRangeM`. Read when the game loads.

### Decisions

- **The game's own plants are not packed closer.** That would cost memory over their whole 5.5 km and renumber them.
- **Only the canopy map fills.** The hand-baked Starbase masks come from photo greenness and were tuned for few trees; where they apply, nothing is added.
- **Fail-safe:** the new kinds carry a black distribution texture, which plants nothing. It is swapped for a white one only when our shader is in place.
- Saves: the game writes a list of felled plants per kind and, in this build, does not read it back, so a save without the mod is unharmed.

### Expected, from the model sizes

Trees have crowns of 8 to 18 m, so a full grid covers about 70 to 75 % of the ground, plus the game's own trees. About 100 MB of video memory. Trees beyond a few hundred metres are 16 triangles each.

### Not checked yet

- **Not flown.** Planned for the night of 15 Dec: look, frame time, and the cost of regrowing the plants when the mask window moves.
- Scrub under 1 m (LC-39A) cannot come from this map: its heights are whole metres. The photo's greenness would have to give it.
- Beyond 3.5 km only the game's sparse trees stand on the forest photo.

## 7. Night lights (15 Dec)

### What was built

| Height | Light |
|---|---|
| orbit down | NASA's night map (Black Marble 2016, about 500 m, from GIBS, no login), in six nested 2048 px windows round the camera |
| below 18 km | the same light standing under street lamps, placed along the roads of the Overture map by class |
| buildings | lit windows through the part shader's own glow map, switched on block by block between sunset and 5 degrees below |

- `NightWindow` (window maths), `NightTiles` + `GreyPng` (fetch and decode), `StreetLightLayer` (lamp pages at L13), `NightRuntime` + `NightMapGpu` (game side).
- `EsNightLights` in `EarthStream.glsl`, spliced after the game's sum of all light. Air, cloud and bloom are the game's.
- Parameter block layout 5: night in slots 64..72.
- Config `nightLights`, `nightGain`; a switch and a brightness slider in the on-demand window.

### Decisions

- **The lamps do not change how much light there is.** A lamp page holds the lamp light and its mean within about 250 m; NASA's value is multiplied by light / mean. In the offline pictures the close view keeps 91 % of the map's light in London and 89 % in Houston. A country road that NASA sees as dark stays dark.
- **Dimmer near the ground** (a tenth of the orbit brightness below 3 km): the game's exposure is fixed, so a brightness that reads from orbit would glare in the street. These numbers are guesses until flown.
- **Lit windows are white, not warm.** (Changed in section 10.) The glow colour the shader offers is all or nothing per texel, so at a distance whole walls would light up.
- GIBS answers "bad request" to byte ranges, so its tiles are fetched whole and kept under `<cache>\night`. "Delete all caches" deletes them.

### No fairy lights (15 Dec, after Oliver's note)

The first version put one round pool every 40 m along each road centre line, and all of the light on the roads. In pictures that was strings of beads, with solid blobs at motorway junctions. What was read: [aerial survey of Berlin](https://agris.fao.org/search/fr/records/65df2c0b63b8185d9cab3dc9) (streets are about 32 % of the light going up), [FHWA lighting handbook](https://highways.dot.gov/safety/other/visibility/fhwa-lighting-handbook-august-2012/7-lighting-application) (one-sided, staggered or opposite by road width; spacing is chosen for even light), and flight simulator forums (complaints: too uniform, lit country roads, cities turning to a blurred glow).

- Pools are long along the road and run into each other. Lamps stand on one side, in turn or on both, by road width.
- Spacing, brightness and colour vary, by lamp and by district. One lamp in twenty is out.
- Roads close together share lamps, main roads first, so junctions do not clot.
- 42 % of the light is on the street, the rest within some 40 m beside it. Parks and rivers stay dark.
- The ground's own colour shows in the light.
- **Blending NASA's map with the lamps:** over 400 texels (1.8 km) at the window's edge, over doublings of height, and over 96 texels towards any page that is missing. A page with no lamps counts as a dark place, not as a missing one.
- The close view keeps 93 % of the map's light in both cities.

### Checks

- Window addressing against the tile each place comes from, 4000 random places, date line included.
- PNG filters, cached and offline tiles, mean of light / mean (1 within 5 % on a street grid).
- Offline pictures of London, Houston and LC-39A from the real data: streets, dark parks and the Thames are right.

### Not checked yet

- **Not flown.** Brightness, bloom, frame time of the glow term, and the lit windows.
- The map is from 2016, so Starbase is dark in it. The 2025 map needs our own hosted copy.
- No lights on water, and none on Earth seen from the Moon.

## 8. Photo roofs (15 Dec)

- Each map tile with aerial photo gets one BC1 texture: 2048 px within 2 km (about 0.8 m a pixel in London's latitude), 512 px out to 8 km. At most 12 and 160 of them, about 60 MB.
- `RoofPainter` makes it on a bake thread from photo pages the ground has already fetched. Nothing is fetched for a roof. Gaps get the building's palette colour.
- The roofs are a second part of each block's mesh, with a slot and a texture handle of their own (`MeshArena`, `RoofTextures`). Walls stay as they were.
- A block is first drawn with palette roofs and made again once its tile has a photo. Tiles with no photo at all (London today) keep palette roofs and use no video memory.
- Rejected: reading the ground's own page pool in the part shader. That shader draws every rocket part and cannot see our parameter block.
- A photo is taken at a slight angle, so on tall buildings it can be a few metres off the roof.

## 9. After the first flights (15 Dec, evening)

### Night lights by height

| Window | Texel | Size | Road map zoom | Takes over |
|---|---|---|---|---|
| NASA's map | about 1 km | the globe | - | above it all |
| region (`TownLightLayer`, L8) | 150 m | 550 km | 9 | from orbit |
| towns (`TownLightLayer`, L10) | 37 m | 110 km | 11 | about 150 km |
| streets (`StreetLightLayer`, L13) | 4.6 m | 11 km | 14 | about 20 km |

- All three road windows only share out NASA's light. They are centred under the camera. The two wide ones show only when complete: half a window looked like patches.
- NASA's finest zoom stores each value as a block of 2 px, so smoothing it left blocks. It is no longer used; the next one is read with a cubic filter.
- Brightness and contrast follow height: blacks get blacker on the way down.
- Parameter block layout 6: slots 64..76.

### What is kept, and when it is thrown away

- Worked-out buildings are saved per z14 tile in `<cache>\cities` (London's centre: 174 blocks, 25 MB).
- `Recipe`: the build takes a fingerprint of every source file of Bake and Core (comments and spacing left out). A bake's version is made from the files that decide its result, so changed code rebuilds its own pages and no others. A file that is renamed without its list fails loudly.
- At start, pages made by other code are moved aside and deleted on a low priority thread.

### Coming into view

- Buildings: nearest and in view first; rebuilds for photo roofs last; their work goes ahead of queued photo pages (`BakeThreads.Front`). A new block rises out of the ground in 1.2 s. It is not a fade: the game's part shader has nothing to fade with. (Section 10 does patch it, for light only.)
- Plants: nothing grows where the canopy map is still on its way, so the game's trees no longer stand there first and then move. They still appear at once. The game's own fade could be used, but needs a patch of `CullInstances.comp` that lets only newly arrived pages fade.

### Stutter over cities (`tonight-sweep`, 400 m over London and Houston, four passes)

| Build | Hitches per pass |
|---|---|
| before | 58 / 73 / 41 / 29 |
| buildings saved | 0 / 0 / 0 / 0 |
| buildings not saved yet (first visit) | 17 / 0 / 1 / 0 |

The cause was garbage collection: decoding map tiles made 500 to 750 MB/s. **Still open:** the first visit to a dense city.

## 10. Building lights (15 Dec, evening)

| What | How |
|---|---|
| street light on walls | the lowest two storeys of outer walls glow in the wall's own colour, as strongly as NASA's map says the district (about 1 km) is lit |
| real lamps (`NearLamps`) | up to 160 of the game's own point lights within 320 m, below 500 m height, at the places where the ground shows a lamp |
| red roof lights | on every corner of a roof from 60 m up, at most 8; four round a round tower |
| windows | warm and cool ones, no longer all white |

- Config `buildingLights`, on by default; needs `nightLights`.
- **The game's part shaders are patched** (`PartGlowPatch`, `PartGlowHook`), in two files: `MeshNormalIndirect.frag`, the pre-pass that writes the glow of the main view, and `MeshIndirect.frag` for the other views. The new lines run only for instances with state bit 28, which only our buildings set; a rocket part pays for one test of a flag. If the line they follow is gone, or another mod supplies the shader, the game's own shader is used. The first try patched only `MeshIndirect.frag` and changed nothing on screen.
- The game lights buildings and vessels from up to 1024 point lights, but ground and plants only from the 8 strongest. The lamps go to the first list alone, and leave 512 places free, so they do not push engine light off the ground.
- The building record moved to `CityBuilding.cs`, so a change of the mesh no longer throws saved buildings away. This change itself does so once, and rebuilds the street light pages once.

### Checks

- ShaderCheck compiles both patched shaders in three variants each. Tests: lights on every corner, street light only at the foot of a wall, lamps stand where their light is painted.
- Flown on the test profile: London (Canary Wharf, the City, Soho) and Houston (downtown, houses), night.

### Not checked

- **Hitches and frame time.** The `tonight-sweep` run was stopped before it finished.
- Vessels: how the real lamps look on a rocket, and that parts look the same as before.
- Lamps cast no shadows, so light passes through walls. The ray-traced cockpit view is not patched.
- The wall light follows the district, not the nearest lamp.

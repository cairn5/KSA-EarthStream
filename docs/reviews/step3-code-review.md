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

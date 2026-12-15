# 11 · Buildings, roads, plants and night lights on demand: design

Status: **agreed by Oliver, 15 Dec 2026 (Q1-Q5 as recommended).** Being built; step 3 of design 08.

Marks: [V] measured or read in source on 15 Dec; [D] from the provider's documentation; [I] inferred, to check during the build.

## The idea in one paragraph

Map data (building outlines and roads) is fetched for the area round the camera, the way imagery is, and kept on disk. Roads are painted into the ground where no aerial photo shows them. Buildings become simple 3D blocks, coloured from the photo under them, written into a fixed block of the game's mesh memory. Plants follow the photo, with Meta's canopy map giving their height. Night lights use NASA's map from orbit and roads and windows close up. A small model of our own can later add what the maps miss. Everything runs inside the frame budget of the hitch work.

## Decisions wanted from Oliver

| # | Question | Recommendation |
|---|---|---|
| Q1 | Where do players fetch map data from? | Our own copy of Overture's map tiles on source.coop. Build against Overture's copy meanwhile. (§1) |
| Q2 | Which AI model? | Train a small one ourselves, on public-domain US photos and lidar. Build it last; ship it only if it beats the maps. (§6) |
| Q3 | Mesh memory for buildings? | 96 MB to start, settled by the spike. (§3) |
| Q4 | Roads under aerial photos? | Not drawn; the photo already shows them. (§2) |
| Q5 | Night lights year? | 2025, refreshed yearly. (§5) |

## 1. Map data

**Source: Overture Maps**, buildings and transportation themes, monthly. Both are ODbL [D]. The buildings theme has heights or floor counts for 13 % of buildings at Starbase, 59 % at Titusville, 94 % in Houston, 71 % in Paris [V].

Overture publishes the same data in two forms. Measured on release 2026-11-18.0 [V]:

| | GeoParquet | PMTiles (vector tiles, zoom 14) |
|---|---|---|
| Size | buildings 278 GB in 512 files, roads 73 GB in 128 | 181 GB and 135 GB, one file each |
| Fetch for one spot, buildings | 1.7-4.3 MB, plus about 0.9 MB of file footer | 3-431 KB, plus about 25 KB of index |
| Fetch for one spot, roads | 4-7 MB, plus about 2 MB of footer per file | 4-1,162 KB |
| Finding the file | needs the STAC index first | one fixed file |
| Reader to write | Parquet: Thrift, several encodings, nested columns, zstd | PMTiles directory, gzip, protobuf: small |
| Overture's support | the official product | **"Don't use these tiles in production"** [D] |

Only two releases are online at a time [V], so a path to one release stops working within a couple of months. The current one is named in `https://stac.overturemaps.org/catalog.json` (`latest`) [V].

**Recommendation:**
1. Write the PMTiles reader and develop against Overture's file, finding the release through STAC.
2. For release, host our own copy on source.coop with only the fields we use. Same format, so only the address changes. It stays up as long as we want and cannot change under us. Its size is not measured; it is at most the 316 GB above.
3. If source.coop will not take it, fall back to the GeoParquet reader.

The data we host must be offered under ODbL. The mod's code stays MIT.

**Credits** (game window and README): OpenStreetMap contributors, Overture Maps Foundation, Microsoft, Google Open Buildings, Esri Community Maps, and the smaller sources on Overture's attribution page. That page was partly read through a summary, so copy the exact lines from it before release.

**Cache:** group `maps`, raw tiles plus the baked results, with a delete button and the prefetch tool, as for imagery.

## 2. Roads

**A new imagery layer, no new drawing code.** Roads are baked as ordinary ground pages that are transparent except on the road. The existing compositor (`CoverageFillSource`) already fills the transparent parts of a page from a coarser layer below [V].

- **Priority 60:** above Sentinel-2 (50), below the aerials (100). Where an aerial page exists it covers the road layer, so the photo wins (F3) without a special rule.
- **Levels L13 to L17** (texels of 6.5 m to 0.4 m at a face centre). Sentinel-2 stops at L12, so close up this gives sharp roads over blurred ground, and every road page is a detail page that the shader puts over it.
- **Which roads:** from L13 motorways to tertiary roads; from L14 residential streets; from L15 service roads and tracks; from L16 footpaths. Tunnels are skipped.
- **Width by class,** because widths are almost never filled in (one road of 29 at Starbase, none of 723 at Titusville) [V]: motorway carriageway 11 m, main 8 m, residential 6 m, service 4 m, track 3 m.
- **Look:** asphalt or dirt by `road_surface`, else by class; soft edges; colour fitted to the ground below. Centre lines only on main roads from L16.
- **No pages where there is no road,** so empty ground costs nothing.

**Risk:** a road drawn a few metres beside a faint one in the Sentinel-2 image. At 10 m texels this should not show [I]; check at Mahia and Baikonur.

Roads come first because they prove the map reader on something simple, and night lights need them.

## 3. Buildings

### Drawing: reserved mesh memory

The game puts every mesh in one shared buffer that cannot grow after loading. Read in the source [V]:

- `PartModel.WriteInstancesToGpu` reads each mesh's `VerticesOffset`, `IndicesOffset` and `IndexCount` **every frame**, and all three are ordinary writable fields.
- Both shared buffers can be copied into at any time (`TransferDstBit`).

So: before `ModLibrary.Bind`, add our space to the game's running buffer totals, and make a fixed set of mesh slots. At run time, copy a finished block of buildings into a free part of the space inside the frame's own command buffer, a slice per frame, then point a slot at it. Old space is reused only after every frame in flight has finished with it. This is the pattern that took the tree mask from 23 ms to 0.3 ms.

**Built and flown 15 Dec (`MeshArena`, 96 MB, 256 slots).** A made-up city of 40,000 buildings at Paris density (59 MB, 1 million triangles), with blocks replaced about three times a second while the camera flew over: +0.8 ms a frame in all, 0.04 ms p50 and 0.23 ms at most on the main thread, no hitches. Terrain heights read on a pool thread were identical to the main thread's at 200 points, so blocks can be built entirely off the main thread. (RTX 3070 Ti; not tried with ray tracing switched on and off.)

It keeps the game's own path, shadows and lighting that the Starbase buildings already use. Switching ray tracing on replaces both buffers but copies their contents, so the buffer handle must be read fresh each frame.

### Blocks and detail levels

One block holds all buildings of one L13 page (1.6 km at a face centre, less elsewhere).

| Distance | What is drawn |
|---|---|
| over about 8 km, or under 2 pixels | nothing |
| 2-8 km | larger buildings only, plain blocks, one roof colour |
| under 2 km | all buildings, generic walls by class, simple gables on small houses |
| under 500 m, where an aerial exists | the same shape with the aerial photo on the roof (later phase) |

**Cost of the plain blocks, from real tiles [V]:**

| Place | Buildings per km² | Triangles per km² | Memory per km² |
|---|---|---|---|
| Starbase | 23 | 300 | 0.02 MB |
| Titusville | 193 | 2,400 | 0.18 MB |
| Houston | 593 | 10,100 | 0.72 MB |
| Tokyo | 2,554 | 36,300 | 2.65 MB |
| Paris | 1,611 | 40,100 | 2.79 MB |

A full 2 km circle in central Paris is about 35 MB and 500,000 triangles. The 2-8 km ring with a tenth of its buildings would add about 50 MB if the whole ring were as dense. Hence **96 MB**. When it is full, the farthest blocks are not drawn. At launch sites it is nearly empty.

### Shape and height

1. `height` if given, else `num_floors` x 3.2 m.
2. Else by class where there is one (hangar, house, church).
3. Else by footprint area: under 60 m² 3 m, houses 5-6 m, large sheds 9 m.

Lidar heights in the US (3DEP) can replace step 3 later.

**Base:** the terrain under the footprint, with the 8 m plinth of design 06. The height is written into the block's vertices, so a block is rebuilt when new terrain is published under it. The game's height function is called on the bake threads (tested in the spike).

### Colour

A fixed palette texture: wall colours by class, and roof colours from which each building picks the nearest to the photo under it. One material for everything, so no textures are loaded at run time.

### What wins

Our own site sets (Starbase today) win inside their area, and KSAStarship's exclusions still apply. The distance of 108 m or 77 m round each launch pad stays clear, as now. Buildings are visual only: no collisions.

## 4. Plants from the photo

**Requirement (Oliver, 15 Dec): forest must look full.** Where the map or photo says forest, the ground is covered with trees: dense, not perfectly even. Today's mask can only remove some of the game's own trees, which are sparse to begin with, so forest looks thin however good the mask is. So this step also has to raise the number of trees:

- The target comes from the canopy map: the share of ground under crowns in each cell, matched by enough trees of that height and crown width to cover it. Closed forest should read as closed from the air.
- Spacing is irregular, with small gaps and mixed sizes, and edges thin out.
- First find out how the game spaces its plants and whether we can plant more closely through its own system (cell spacing, instance limits). If not, we draw our own trees.
- Dense forest costs graphics time, so far trees need simpler shapes. It is measured like the city test.

Today a canopy map with one threshold decides where stock trees stand. Two changes to the existing mask page. The page has a spare channel [V]; the mask image on the graphics card holds only two, so it has to be widened:

1. **Height classes from Meta's map:** 0.3-1 m scrub, 1-3 m shrub, 3-8 m small tree, over 8 m tree. Each thins a different stock plant type.
2. **Position from the photo:** within a canopy cell, greenness and texture of the aerial or Sentinel-2 page decide where plants stand. NAIP's infrared band is used where the file has it.

Meta alone stays the fallback. This should also give LC-39A its low scrub back, which reads under 1 m today.

Plants must also keep off roads and buildings, which the map tiles now tell us.

## 5. Night lights

Shader design unchanged from research 03: a glow term added to our Planet.frag splice, dimmed by air and cloud by the game itself.

| Height | Source |
|---|---|
| orbit to about 20 km | NASA Black Marble VNP46A4, 500 m, one file hosted on source.coop |
| below about 20 km | street lights along roads by class, lit windows on buildings |

The close-up light in each 500 m cell is scaled to add up to NASA's value there, so the two levels agree where they blend. Lit windows use the part renderer's own glow input [V, design 06 §3.4].

Two steps need Oliver: the Earthdata account, and the source.coop publishing approval. Until then, build on NASA's public 2016 tiles.

## 6. The small AI model

**What it is for:** things the maps miss. Overture already contains Microsoft's and Google's AI-traced buildings, so a second building detector adds little in most places. It helps where the photo is newer than the map (Starbase), and for telling trees, scrub, bare ground and pavement apart, which no map does at 1 m.

**Ready-made models, and why not:**

| Model | Licence | Problem |
|---|---|---|
| `giswqs/whu-building-unetplusplus-efficientnet-b4` | Apache-2.0 | 84 MB, 20.8 M parameters. Its aerial training photos cover one city, Christchurch. The dataset page states no licence. |
| `geobase/building-footprint-segmentation` | **none stated** | Cannot be shipped. |
| `hotosm/dinov3s-buildings` | CC BY 4.0, plus Meta's DINOv3 licence for the backbone | Extra terms on an MIT mod. |

**Recommendation: train our own.** One small network, five outputs: building, pavement, tree, scrub, bare ground.

- **Photos:** NAIP and NOAA, public domain.
- **Labels:** USGS 3DEP lidar, public domain: its building class, and plant height above ground. No ODbL data goes into training, so the weights can be MIT like the code.
- **Target size:** under 10 MB.
- **Running it:** ONNX Runtime (MIT) on the processor only, one thread, on the existing lowest-priority bake threads. Not on the graphics card, where it would compete with the game.
- **Where:** aerial pages only. 10 m imagery is too coarse.

**It ships only if** it beats the non-AI result on sites it was not trained on, Starbase included, and adds no hitches. Speed per page is unknown until it is tried.

**Limits:** trained on US photos, it will be weaker elsewhere. New Zealand's photos and lidar are the obvious second set.

## 7. Frame budget

The rules of the hitch work apply to all of it: baking on `BakeThreads`, no waiting for a lock a bake thread takes, GPU copies in slices. `hitch-sweep` and `hitch-vegetation` stay green, and one new sweep is added over a dense city. Triangles and shadow passes are graphics-card cost, which the current budget does not measure, so the new sweep also compares frame time with buildings on and off.

## 8. Build order

Each step ends in something that can be flown.

| # | Step | Done when |
|---|---|---|
| 1 | **Spike:** reserved mesh memory | a test block appears, changes and disappears in flight, with no hitch; memory number settled |
| 2 | **Map reader and cache** | tiles round any spot decode correctly, checked against a reference decoder |
| 3 | **Roads** | sharp roads at Mahia or Baikonur; nothing painted over the Cape aerials |
| 4 | **Buildings,** plain blocks with colours | Titusville and a dense city, inside the budget |
| 5 | **Plants** from the photo, at real density | forest reads as full forest from the ground and the air, inside the budget; scrub back at LC-39A; trees off roads and roofs |
| 6 | **Night lights,** orbit then close up | levels agree at 20 km |
| 7 | **Photo roofs** close up | |
| 8 | **AI model** | passes the test in §6, or is dropped |

Separate and small, worth doing first: the Indian River lagoon north of the Cape is drawn as pale striped land.

## 9. Main risks

- **The mesh memory trick relies on game internals.** If an update changes them, buildings switch off and the rest keeps working, as the Starbase set does today.
- **Hosting is not approved yet.** Until it is, the mod depends on a file Overture may change without notice.
- **Dense cities** may cost too much on weaker graphics cards. The distances and the memory limit become settings.
- **Aerial edges:** roads and buildings change style where the photo stops. Visible at borders, as with imagery today.

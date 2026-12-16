# Research 12: plants by biome

Nineteen trees and shrubs for the kinds of country on Earth, and a map that says which grow where. **Nothing here is switched on:** the
files are in `mod/`, but `mod.toml` does not name them, so the game does not load them. Section 6 says how to wire them in.

Pictures: [every plant](12-biome-plants-sheet.png), [patches of ground from the air](12-biome-plants-scenes.jpg).
Tools: `tools/biomes` (README there). Line numbers are for KSA 2026.12.7.6067 (`KSAsource.cs`).

## 1. The idea

Three maps, each for what it is good at:

| Question | Map | Detail | How the mod gets it |
|---|---|---|---|
| Which plants? | RESOLVE Ecoregions 2017, grouped into 14 biomes (0 to 13) | about 5 km | shipped: `mod/Biomes/biome_map.png`, 225 KB |
| Where, and how tall? | Meta/WRI canopy height | 1.2 m, whole metres | fetched today (`VegetationLayer`) |
| May scrub grow on open ground? Mangroves? | ESA WorldCover 2021 | 10 m | same files as `WaterRule` reads today, at a finer level |

The last one is needed because the canopy map stores whole metres: scrub under 1 m reads as bare ground.

## 2. Which biome map

Facts below were read at the source on 16 Dec 2026.

| Map | Licence | Size, detail | Verdict |
|---|---|---|---|
| **RESOLVE Ecoregions 2017** | CC BY 4.0 (its site, the Earth Engine catalogue, and the LICENSE field of all 847 records) | 149 MB shapefile, 847 regions in 14 biomes | **Used.** Regions have names, so single places can be put right (south Texas, Florida) |
| Köppen-Geiger 1 km (Beck et al. 2023) | Unclear: gloh2o.org says "CC BY 4.0" but links to CC BY-NC; the figshare data record states no licence | 131 MB zip, 30 climate classes | Not shipped and nothing derived from it. It gives climate, not plants: Canaveral, Houston and Brownsville are one class (Cfa) |
| ESA WorldCover 2021 v200 | CC BY 4.0 | 10 m, 117 GB, 11 classes | Cannot tell an oak from a palm ("tree cover"). Used for open ground and for mangroves (class 95 in its manual) |
| The game's `Earth_Biome_ID.ktx2` | The game's own | 6 x 1024 x 1024, about 10 km | Seven ids: Beach, Desert, Snow, AlpineMountains, Grass, GrassMountains, DesertMountains. Too few |

Credit to show with the others: *Plant regions: RESOLVE Ecoregions 2017 (Dinerstein et al. 2017, doi:10.1093/biosci/bix014), CC
BY 4.0; changed: grouped into plant biomes.* WorldCover and the canopy map are already credited.

RESOLVE's mangrove regions are drawn far wider than the mangroves (they cover the launch pads at Kourou and LC-39A), so they take
the biome beside them, and mangroves grow where WorldCover's 10 m class says so.

## 3. The table

`tools/biomes/biomes.toml` is the source; `mod/Biomes/biomes.json` is the copy for the mod.

| Biome | Scrub (up to 3 m) | Trees 3-8 m | Trees over 8 m | Open ground* |
|---|---|---|---|---:|
| 1 Temperate broadleaf | broadleaf bush | broadleaf 90, conifer 10 | broadleaf 85, conifer 15 | 0 |
| 2 Conifer and boreal | heath 80, broadleaf bush 20 | conifer 80, birch 20 | conifer 90, broadleaf 10 | 2 % |
| 3 Temperate grassland | broadleaf bush 50, desert shrub 50 | broadleaf | broadleaf | 2 % |
| 4 Mediterranean | chaparral | evergreen oak | evergreen oak | 15 % |
| 5 Tropical wet | large-leaved bush | rainforest tree 70, bush 30 | rainforest tree | 0 |
| 6 Savanna and tropical dry | thorn bush | acacia 80, thorn bush 20 | acacia 60, evergreen oak 40 | 4 % |
| 7 Desert | desert shrub | desert tree | desert tree | 5 % |
| 8 Subtropical coast (Florida) | palmetto 60, chaparral 30, marsh shrub 10 | evergreen oak 45, **pine 40**, palm 15 | **pine 42**, evergreen oak 28, broadleaf 15, palm 15 | 20 % |
| 9 Wetland and mangrove | marsh shrub 80, mangrove 20 | mangrove | mangrove 50, rainforest tree 50 | 12 % |
| 10 Tundra and alpine | dwarf willow | birch | birch 50, conifer 50 | 10 % |
| 11 Gulf coast scrub (south Texas) | marsh shrub 50, desert shrub 25, thorn bush 25 | desert tree | desert tree 50, evergreen oak 50 | 22 % |
| 12 Southern pine woods (American South) | broadleaf bush | **pine 50**, broadleaf 35, evergreen oak 15 | **pine 50**, broadleaf 42, evergreen oak 8 | 0 |
| 13 Warm temperate | broadleaf bush | broadleaf 60, evergreen oak 40 | broadleaf 80, evergreen oak 20 | 0 |
| 0 None (ice, rock) | - | - | - | 0 |

\* Share of the 4 m shrub grid that grows where the canopy map sees nothing and WorldCover says shrub, grass, marsh, mangrove or
moss. Never on crops, buildings, sand or water.

Palms grow in one biome, the Florida peninsula, where the cabbage palm is native, and are 15 % of its trees.
Pines grow in two, Florida (8) and the American South (12). `test_biomes.py` holds both, and the order of the plants.

**Order of the plants.** The mod numbers them by their place in `biomes.json`, so new ones go at the end:
0 broadleaf_tree, 1 broadleaf_shrub, 2 conifer_tree, 3 conifer_shrub, 4 evergreen_oak, 5 chaparral, 6 rainforest_tree, 7 rainforest_shrub,
8 acacia, 9 thornbush, 10 desert_tree, 11 desert_shrub, 12 palm, 13 palmetto, 14 mangrove, 15 marsh_shrub, 16 birch, 17 dwarf_willow, 18 pine.

### The pine shares

The sources count land by forest type, or trees by species. Both stand in for "share of the trees we plant".

| Where | What the source says | Our pine |
|---|---|---|
| Florida | Longleaf-slash pine 40 % and loblolly-slash pine 11 % of the forest, oak-pine 10, oak-hickory 14, oak-gum-cypress 25 ([USDA Forest Service, 2005](https://www.fs.usda.gov/foresthealth/docs/fhh/FL_FHH_2005.pdf)) | 40 and 42 % |
| Georgia | Loblolly pine is 33 % of all trees 5 inches thick or more; slash pine is second, about 13 % going by the order of table 2 ([Forests of Georgia, 2016](https://gatrees.org/wp-content/uploads/2020/01/USDA-Forests-of-Georgia-2016.pdf)) | 50 % |
| East Texas | Pine is the most common type, 5.5 million acres; oak-hickory is second with 23 % of the timberland ([Texas A&M Forest Service, 2015](https://tfsweb.tamu.edu/wp-content/uploads/2024/05/ETXConditions2015Report.pdf)) | 50 % |
| Houston, the city | Loblolly pine is only a few percent of the trees, behind live oak and many broadleaf trees ([Houston's Urban Forest, 2015](https://www.itreetools.org/documents/321/HoustonUrbanForest2015.pdf)) | none |

Florida stays below its 51 % because that counts the north of the state, whose pine plantations are in biome 12 here, and because the
peninsula is the part with the oak hammocks and palms. The shares inside the rest (oak against broadleaf) are my estimates.

Biome 12 used to hold every warm temperate place. It is now only the two *Southeast US* regions and the *Piney Woods*; the rest moved to
the new 13 with its old plants: Houston's coastal grassland, the Mississippi bottoms, the east Texas oak belt, and the subtropical
forests of China, southern Africa, Brazil and Australia. Mainland south Japan is, as before, in biome 1. RESOLVE has no region for the
South Florida pine rocklands: it draws them, and Miami, as Everglades (9). Two rules give the ridge from Palm Beach to Long Pine Key to
biome 8. No other cell of the map changed.

## 4. Checked at real places

`check_places.py`, 2 x 2 km round each point, real canopy heights and land cover. Numbers are grid places (trees every 10 m,
shrubs every 4 m), before the game's slope rule and launch pad clearance, so the true counts are lower.

| Place | Biome | Land cover | Low scrub | Trees | Plants that would stand there |
|---|---|---|---:|---:|---|
| Boca Chica | Gulf coast scrub (south Texas) | water 34 %, marsh 32 %, grass 20 % | 28,638 | 0 | marsh shrub 14,319, desert shrub 7,159, thornbush 7,159 |
| Boca Chica, 5 km inland | Gulf coast scrub (south Texas) | water 58 %, marsh 23 %, bare 10 % | 17,244 | 0 | marsh shrub 8,622, desert shrub 4,311, thornbush 4,311 |
| Cape Canaveral, LC-39A | Subtropical coast (Florida) | water 41 %, trees 24 %, grass 19 % | 21,848 | 792 | palmetto 13,109, chaparral 6,554, marsh shrub 2,185, evergreen oak 344, pine 318, palm 119, broadleaf tree 11 |
| Merritt Island, 6 km inland | Subtropical coast (Florida) | trees 52 %, water 24 %, grass 11 % | 25,715 | 10,301 | palmetto 15,429, chaparral 7,715, pine 4,264, evergreen oak 3,417, marsh shrub 2,572, palm 1,545, broadleaf tree 1,075 |
| London (Hyde Park) | Temperate broadleaf | built 49 %, trees 35 %, grass 13 % | 20,842 | 8,438 | broadleaf shrub 20,842, broadleaf tree 7,334, conifer tree 1,104 |
| Houston (Memorial Park) | Warm temperate | trees 71 %, grass 19 %, built 5 % | 15,212 | 20,866 | broadleaf tree 15,512, broadleaf shrub 15,212, evergreen oak 5,354 |
| Vandenberg, SLC-4 | Mediterranean | grass 51 %, trees 34 %, shrub 8 % | 24,732 | 668 | chaparral 24,732, evergreen oak 668 |
| Amazon | Tropical wet | trees 100 % | 3 | 39,999 | rainforest tree 39,997, rainforest shrub 6 |
| Sahara | Desert | bare 100 % | 0 | 0 | nothing |
| Finland | Conifer and boreal | trees 87 %, grass 13 %, water 0 % | 21,600 | 27,028 | conifer tree 23,585, conifer shrub 17,280, broadleaf shrub 4,320, broadleaf tree 1,963, birch 1,479 |
| Kourou, ELA-3 | Tropical wet | trees 57 %, grass 37 %, marsh 3 % | 19,054 | 14,051 | rainforest shrub 20,904, rainforest tree 12,201 |
| Ocala National Forest | Subtropical coast (Florida) | trees 96 %, grass 3 %, bare 0 % | 7,406 | 28,094 | pine 11,717, evergreen oak 8,567, palmetto 4,444, palm 4,214, broadleaf tree 3,596, chaparral 2,222, marsh shrub 741 |
| Piney Woods (Sam Houston forest) | Southern pine woods (American South) | trees 68 %, grass 31 %, water 1 % | 10,750 | 19,616 | broadleaf shrub 10,750, pine 9,808, broadleaf tree 7,955, evergreen oak 1,853 |
| Kagoshima, south Japan | Temperate broadleaf | trees 92 %, crops 3 %, grass 3 % | 8,416 | 27,754 | broadleaf tree 23,839, broadleaf shrub 8,416, conifer tree 3,915 |

Boca Chica comes out as scrub only: the canopy map has no tree over 3 m there. Canaveral by the pad is scrub with a tree here and
there, 318 of 792 of them pines and 119 palms; inland there are real woods. The Sahara point is bare sand and stays bare.

## 5. The plants

Nineteen models, `mod/Meshes/Biomes/BiomePlants.glb`, ids `EarthStream_<plant>`. Meshes and textures are all generated by the
scripts in `tools/biomes/plants` with fixed seeds. **Nothing was downloaded, so no outside licence applies to them.**

| | Stock | Ours |
|---|---|---|
| Tree, near / middle / far / card (triangles) | 11,844 / 6,596 / 3,176 / 16 (TreeType1) | at most 1,258 / 506 / 262 / 8 |
| Shrub | 2,136 / 1,485 / 847 / 16 (TreeType10) | at most 474 / 158 / 116 / 8 |
| Levels | exactly 5, the last two the same card | same |
| Textures | leaves 2048 (5 maps), trunk 1024 x 2048 (3 maps), and a 512 or 1024 card set per tree | one 1024 leaf and bark texture and one 2048 x 1024 card texture for all 19 |
| Graphics memory, textures | | 6.3 MB for all |
| Formats | KTX2, zstd, full mips: BC7 colour and PBR, BC5 normal, BC4 opacity and thickness | same |

Format rules found, and kept:

- `OnDataLoad` wants exactly five LODs (245523 ff.). Materials are matched to meshes by rising material index in the GLB, not by order
  in the XML (`BuildMaterialIndirection`, 245795 ff.). Each of our meshes has one material.
- Colour alpha 0 means "use this colour"; alpha 1 means "tint by the ground colour" (`Solid.frag`). Ours is 0, like stock leaves.
- Leaves are cut out at opacity 0.5. Our opacity mips are scaled to keep the same leaf area, so crowns do not thin out with distance.
- The shader uses position, normal and one UV only: no wind, no vertex colour. Normals point out from the crown and are kept on back
  faces (`KeepBackfaceNormals`), as for stock leaves.
- The pine has a 256 px tile of the leaf texture to itself. The two lowest plants, heath and dwarf willow, now share one tile to make
  room, so the textures are no larger. The card texture had room left. Its bark is the reddish strip it shares with the spruce, now plated.
- Trees have one trunk capsule and a wood volume, for collisions. Shrubs have neither.

Checks: the textures were decoded and compared with their originals (error 1 to 3 of 255); their format descriptors equal the stock
files' byte for byte; `PlantCheck` loads the XML, meshes and textures with the game's own classes and passes. **Not checked: how
they look in the game.** The pictures come from a plain renderer without shadows, haze or the game's exposure.

## 6. How to wire it in

Not done here. In this order; each step can be tried alone.

1. **Load the assets.** `mod/mod.toml`, top level (beside `name`): `assets = ["BiomePlantsAssets.xml"]`. This costs the 6.3 MB of
   textures and 1.4 MB of meshes even with the feature off.
2. **Config.** `EarthStreamConfig`: `biomePlants = false` at first, needing `onDemandVegetation` and `forestFill`.
3. **The kinds.** `ForestEcotypes.PopulatePrefix`: with `biomePlants`, give `EarthStreamForest` the ten trees and `EarthStreamScrub`
   the nine shrubs, in the order of `biomes.json`, through `ModLibrary.TryGet<ClutterObjectTemplate>` (38746); if one is missing, keep
   today's stock models. Limits: 5 x objects may not pass 256 (`ClutterEcotypeRenderData`), and ten gives 50. Add the mangrove, the
   desert tree and the shrubs that the table uses in the other list to both lists. Set the scrub's collision type to None (no
   colliders, cheaper, and the game warns about collidable objects without one). Scale 0.7 to 1.4 suits both.
4. **The stock plants.** Where the canopy map is known, stock Tree, SmallTree and Shrub must go, or conifers stay among the new plants:
   `vegetationCap` 0 for these three. Grass can stay.
5. **The page.** `VegetationLayer` also reads WorldCover's `Map` file for the page (10 m; `WaterRule` has the URL root and reads its
   coarse level today). Put two flags in the low bits of G (coverage keeps six bits): 1 = scrub may grow on open ground, 2 = mangrove.
   The window stays RG8, so no more graphics memory. Raise the layer's version. **A page baked by another version is deleted when
   the cache opens**, so try it on `cache_test`.
6. **Biome and shares on the GPU.** One small RGBA32F texture beside the region directory (`ClutterGpu`): the window's biome ids (the
   window is 15 km, a map cell 5 km, so 8 x 8 is plenty) and per biome the running totals of its shares. Read `biome_map.png` once,
   on a pool thread; it is 26 MB unpacked, so keep only the cells round the window.
7. **The shader.** `EarthStreamClutter.glsl`: `EsClutterFillRamp` gets the open-ground share for shrubs. New `EsClutterObject(...)`
   looks up the biome, takes the small or tall list by density (the mask's 0.6 + 0.4 x tall: over about 0.86 is tall), and picks by
   the hash. `ClutterPatch` gets a third anchor, the line `objectId = min(uint(randomFloats.z * float(ecotypeInfo.numObjects)),
   ecotypeInfo.numObjects - 1u);`, which stands once in both `Generate.comp` and `GenerateCollision.comp`. Both must get it, or you
   would hit trees other than those you see. Jitter the biome lookup by a few hundred metres with the hash, so that borders are soft.
   Mirror it in `ClutterReplay`, and run ShaderCheck.
8. **Credit** line from section 2, where the canopy map's is shown.

Then in game, and only after asking: frame times at Merritt Island (the densest near a pad), the step from near model to card at
about 50 m, brightness next to the photo ground, and Starbase.

## 7. Uncertain

- **Brightness in game.** Leaf colours average (100, 111, 68) against the stock leaves' (109, 124, 62), so it should be close, but the
  game's lighting decides. One factor per tile in `leaves.py` changes it.
- **Pines elsewhere.** Only Florida and the American South have them. The pine regions of Cuba, the Bahamas, Mexico and the Himalaya
  still get our spruce, and the Piedmont (Atlanta) and Appalachians, biome 1, get a few spruces where pines belong. Houston's Memorial
  Park has pines in truth but lies in the pine-free grassland region.
- **Share of open-ground scrub** (20 % in Florida, 22 % at Boca Chica) is my estimate, not a measurement. The photo ground already
  shows scrub, so a low number is the safe side.
- **Straight borders.** Biomes 5 and 13 meet along 25 degrees north and south, south Texas ends at 28 N, Florida at 30 N, the Miami ridge at 80.35 W. Step 7's jitter softens
  them; they are not real edges.
- **Rainforest from the ground** would look thin under the crowns: trees stand on a 10 m grid.
- **Height** comes from a random scale, not from the canopy map, as today.

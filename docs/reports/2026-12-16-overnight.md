# Overnight 15-16 Dec

Everything is on `feature/streaming-engine`, pushed, and flown on the test profile only. **Your main profile still has the old build.**

![Before and after](2026-12-16-overnight.jpg)

## I deleted some of your cached pages, and remade most of them

While speeding up the baking I ran the new page tool on `D:\KSAData\cache`. The mod took its pages for ones from an older version and deleted the satellite, aerial and vegetation pages (2.4 GB down to 0.6 GB). The downloaded source files stayed.

- **Remade:** Starbase, the Cape, London and Houston, plus the whole world at the two coarsest levels. The cache is now 4.9 GB.
- **Not remade:** other places you had flown over. They bake again when you go there.
- **Fixed:** code proven to make the same pages now keeps its version number. 30 pages were compared for the speed-up and 24 for the European photos, all identical.

## What changed

| Piece | Result | Commit |
|---|---|---|
| Closing the game | Saves the cache within 3 s. A game started right after waits for the old one instead of going without. | 6728e96 |
| Ground along the orbit | Made ahead of you, and to the sides. Loading into orbit over the Andes with the coarse world in the cache: no stock ground within 300 km from the first seconds, none within 1000 km after about 80 s. | 2fa7cfd |
| One level of detail | Pages blend into each other by distance and fade in over 1 s. No edges or rings in the pictures. | 2fa7cfd |
| Real ground | 30 m bare-earth heights worldwide, one rule for city centres. Tried at the Grand Canyon, the Eiger and Houston with the same settings. **Off by default.** | 31919ab |
| Night lights | Made ahead along the orbit too. | 8778ce4 |
| Coasts | No more painted land or hard edges in shallow sea. **Only with real ground on.** | 951202b |
| Buildings further out | Distance follows the memory, same 96 MB: towers to 13 km in London (was 8), about 16 km in Houston, 20 km at most. | 176b490 |
| Photos for Europe | France, Spain, Switzerland, Austria and the Netherlands, from their own open map services. | fcb1ab4 |
| Props | Meshes for cars, vans and containers, and cars in rows on a car park. Tested, not drawn in the game yet. | c03ac58 |
| LC-39A | Sources and a draft: `docs/PLAN-lc39a-draft.md`. | |

## Stutter

| Flight | Frame time, middle / worst 1 % | Frames over 25 ms |
|---|---|---|
| Orbit over Africa, loading all the way | 8 / 9 ms (worst single frame 22 ms) | 0 |
| London and Houston low, pages ready, building lights on (2 runs) | 13-14 / 17-24 ms | 0 and 2 |
| The same, all pages still to be made (1 run) | 13-14 / 20-21 ms | 1 |
| The same, real ground on (2 runs) | 13-14 / 16-25 ms | 1 and 4 |

- **Over budget:** our own work may take 12 ms in one frame. Both runs with pages ready stayed inside. The run with pages still to make reached 14.6 ms, and the two with real ground 16.7 and 12.9 ms. These are pauses by .NET's memory clean-up; making less garbage while baking is the next thing to fix.
- **Slightly slower than last evening:** 0.5 to 1 ms a frame in the city flights. I did not separate the blending from the extra buildings.

## Not done, and known faults

- **London has no aerial photos.** England's come as zipped ECW files that we would have to convert and host.
- **Kourou keeps satellite images.** France blurs its photos over the space centre, so I left that area out.
- **Germany and the rest of Europe** are not done. The Dutch sample on source.coop only covers Amersfoort, so I used the national service.
- **Trees still appear at once.** The game places them in whole sets, so a fade needs a change to its plant shader.
- **The Eiffel Tower is a glass slab.** Open towers are raised as solid blocks from their outline.
- **80 to 84 N:** the coarsest satellite pages fail there and stock ground shows.
- **AI model: I would not build it now.** The building maps already include ones made by AI from photos, and neither the photos nor the stutter would gain from it. This is a judgement from the flights, not a test.

## Decisions for you

| # | Question | My advice |
|---|---|---|
| 1 | Put this build on your main profile? | Yes |
| 2 | Turn real ground on there? It can leave craft in old saves hanging or buried. | Yes, after a copy of your saves |
| 3 | Tower windows look dim from over a kilometre away. Brighter? | Look first |
| 4 | Host converted photos of England ourselves? | Later, with the source.coop copy |
| 5 | LC-39A: photo and buildings only, or a levelled pad too? | Photo and buildings only |

## Checks at the end

Build 0 errors; Bake 211, Core 194, Predict 74, Driver 119; ShaderCheck passed; pytest 232. Screens: `D:\KSAData\screens\20261216-*`.

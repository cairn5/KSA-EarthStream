# Plan for the night of 15 Dec 2026

Starts at 23:30 UTC on 15 Dec (Oliver).

Asked for by Oliver after his flight of 21:08-21:23 (main profile, build 8bafa2f): load the ground along the orbit track and out towards the horizon, ahead and behind; the same for night lights; look at water and coasts again; possibly start on steps 4 (props) and 5 (launch sites).

## What the entry showed

Read from the page cache's file dates (when a page was made, when last used) and a copy of the page selection run offline. The game log does not record levels, so what was drawn at a given moment is inferred.

**The levels in play at 100 km** (1080p, 60 degree view assumed):

| Level | Texel | Source | Wanted out to (today's budget) | Wanted out to (full sharpness) |
|---|---|---|---|---|
| none | 2.4 km | the game's own map | wherever nothing has arrived | |
| L5 | 1.7 km | Sentinel-2 mosaic, July 2020 | horizon, 1450 km | horizon |
| L6 | 830 m | same | 1310 km | horizon |
| L7 | 415 m | same | 665 km | 890 km |
| L8 | 207 m | same | 315 km | 437 km |
| L9 | 104 m | WorldCover 2021, **another source** | 124 km | 197 km |

Causes, largest first:

1. **Pages arrive three to four times too slowly.** At 7.5 km/s the view needs about 12 new pages a second; minutes 7 to 10 of the flight made 3 to 4.
2. **The scarce pages go to the wrong place.** In those minutes about half of the new pages were L9 and L10, near the track. The wide L6 to L8 swath needs fewer pages and covers the view, but waits. This is the sharp patch under the craft.
3. **There is no floor.** Nothing is pinned (L5 alone has about 6000 pages, the pool has 1024), so ground without a page shows the game's map.
4. **L8 to L9 changes source**, with one global colour gain between them. At 100 km that switch lies about 124 km out, so the seam moves with the craft.
5. **The level threshold floats.** The budget of 640 pages is full at every height from 400 km down, so the cut moves from frame to frame, and nothing holds a page at its level.
6. **In orbit the predictor is off.** It only runs when the path reaches the ground and time warp is at most 10x, and it looks 120 s ahead. The corridor of an orbit is never asked for.
7. **Night lights compete.** Town and region light pages were made, or found empty, at up to 2500 a minute during the orbit, on the same four threads. Whether they slowed the imagery is not measured.

**Limit to respect:** the graphics card has 8 GB and 7.4 GB were in use while Oliver played. The pool stays at 1024 pages (344 MB).

## 0. Cache locked after a quick restart (before anything else)

Oliver, 15 Dec 21:32: the old game needed 45 s to close (21:32:19 to 21:33:04) and kept the cache locked, so the next game started without on-demand imagery.

1. **Close fast.** Likely cause, from the code: each bake scheduler waits up to 5 s for each of its threads, one after the other; nine such waits are 45 s. Tell all of them to stop first, then wait once, 3 s for everything together. Check that a page half written at that moment cannot be read later.
2. **Retry.** A game that finds the cache locked tries again every few seconds and switches imagery on when it is free, instead of staying without it for the session.
3. From the same log: the pages at the South Pole fail ("water grid 270003 x 3916 is too large"). Polar orbits will need them.

## A. Terrain along the track (first)

1. **Measure.** A test scenario at 100 km and 7.5 km/s, from a cold and from a warm cache, plus a start in a 200 km orbit. Log once a second: share of the visible ground by level drawn, share on the game's map, pages made and wanted, level changes per page.
2. **Coarse first, wide first.** Above about 30 km, fill L5 to L7 to the horizon before spending on L9 and L10. Lower down the order stays as it is.
3. **The corridor.** From the orbit itself, not only from paths that hit the ground:
   - ahead: as far as the fetch rate can fill, coarse levels furthest;
   - to the sides: the widths in the table, so towards the horizon;
   - behind: the same width, out to the horizon, for a game loaded in orbit and for looking back. Ahead goes first;
   - under time warp too, with coarser levels as the warp rises.
   Most of it only goes to disk; only what is about to be seen takes pool space.
4. **A floor for the whole world.** Fill L5 and L6 over land into the disk cache, in the background and with the prefetch tool. Estimate: 11,000 pages, about 1.1 GB on disk, about an hour at the rate seen. L7 would add about 3.5 GB. Protect these pages from the cache's clean-up. Later: part of our own copy on source.coop.
5. **No flicking.** A page keeps its level until the error has moved clearly past the threshold. Match the colour of L9 to L8 over a wide blur, as is done between aerials and Sentinel-2.
6. **Speed.** Find what limits a page (network, decoding, threads), then raise that. No hitches: the budget of the step 3 handoff holds.

**Done when:** on the second pass no visible ground within 800 km shows the game's map, on the first pass L6 or better covers it, and no hitch is added.

## A2. One constant level of detail (straight after A)

Oliver, 15 Dec: detail should feather out over a radius from the vessel, and a new tile should fade in, so that it all looks like one constant level.

Today: a new page fades in over 8 frames (about 0.1 s at 60 fps, so it reads as a pop), a removed page goes at once, and levels meet in a hard line along page edges.

1. **Feather with distance.** Detail falls off smoothly with distance from the vessel (from the camera when there is none, or when it is far from the vessel). Each level blends into the next coarser one across a wide ring, and is fully blended out before its pages end, so no page edge is ever the border. Where the finer pages are missing, the blend follows what is loaded.
2. **Fade in by time, not frames.** About 1 s per page, the same at any frame rate, shorter when the craft crosses a page faster than that. If several levels arrive together, they run as one fade, never as steps. With nothing under it, a page fades in over the game's map.
3. **Fade out too.** A page that is leaving first blends back to its parent, then gives up its place. This needs a few places in the pool held back.
4. **Colour.** The feather only hides a seam if both sides have the same colour, so the L8 to L9 match of A5 comes first.
5. The same for night lights, road pages and aerials, where they use the same pages. Buildings already rise; trees get their fade in the list below.

**Cost to check:** the blend samples two levels where it used to sample one, over much of the screen. Compare frame time with and without at 300 m, 10 km and 100 km.

**Done when:** in a picture series from 100 km down to 1 km no straight page edge or ring can be seen, no page changes visibly between two pictures 0.1 s apart, and frame time grows by at most 0.3 ms.

## A3. Real terrain anywhere, tested at the Grand Canyon

Oliver, 15 Dec: "are we just grabbing images, or terrain / mesh? I want a test to be the Grand Canyon."

Today: images come from anywhere on Earth. Real ground shape comes only from the hand-baked Starbase heights; everywhere else the game's own 2.4 km height map is the ground. Heights on demand exist but are off: Copernicus GLO-30 (30 m, worldwide, `onDemandHeights`) flew once on the test profile at Starbase; USGS lidar (1 m, where published in the lower 48 states, `onDemandHeights3dep`) has never run in the game.

**Goal** (Oliver, same evening): stock gets the feel but is too soft. Somewhat better elevation everywhere, by one general rule; no tuning per landmark, and it need not be accurate everywhere. So: one worldwide 30 m source is the work, the canyon is only the test, and lidar is left for later. Second check with the same settings, nothing adjusted: the Alps and one flat place (Houston). Find out how much of the game's own small-scale relief is lost where our heights take over; if the ground looks smoother close up than stock, keep that relief on top, below 30 m.

**Source: GEDTM30 v1.2 instead of GLO-30** (Oliver: treetops in the ground are not ideal). Modelled ground without trees and buildings, 30 m, CC BY 4.0, one cloud-optimised GeoTIFF on `s3.opengeohub.org`. Read on 15 Dec at seven places against GLO-30 (median difference): redwoods -14 m, Amazon -11 m, Grand Canyon -2 m, Eiger 0 m, with the mean slope in the mountains unchanged.

- **It does not clear tall city centres:** downtown Houston still reaches 64 m (GLO-30: 65 m), the City of London 57 m (63 m). One rule for that: where the WorldCover land map we already read says built-up, take a low, smoothed value of the surroundings, on gentle ground only.
- Covers 65 S to 85 N. GLO-30 stays for the rest and for gaps.
- Its blocks are 2048 x 2048 floats, so larger to fetch and decode than GLO-30's: measure. The file's scale tag (0.1) is wrong, the values are metres.
- Not used: FABDEM and FathomDEM (licence). Kept in mind for coasts: DeltaDTM (CC BY 4.0, low coastal land).

1. Scenario `grand-canyon`, test profile, `onDemandHeights` on, lidar off: Mather Point on the South Rim (36.06 N, 112.11 W) from 100 km, 20 km and 3 km, at the rim, and down at the river by Phantom Ranch. First with the stock heights, for a before and after.
2. Check: rim about 2,170 m and river about 750 m, so a drop of some 1,400 m; walls without steps, spikes or holes; the photo lying on the right slopes; trees and buildings standing on the new ground; the physics ground matching the drawn one.
3. Check the arrival from afar: the shape must not jump while the craft comes closer. Heights belong in the corridor of A, coarse ones first.
4. Measure frame time and hitches with heights on.

It stays off by default, and off in the main profile, until Oliver has said yes: new ground can leave craft in saves hanging or buried.

## B. Night lights along the track

- The same corridor for the region lights (L8), ahead, behind and to the sides; town lights (L10) only as far as the rate allows.
- Imagery goes first by day, lights by night.
- Pages the craft has already passed are dropped instead of made.

## C. Water and coasts

1. Fly a fixed set by day: Starbase, Cape Canaveral, Houston and Galveston, the Thames estuary, the Great Lakes, Mahia, at 1, 10, 50 and 100 km.
2. Fix what the pictures show. Known from 15 Dec: one fill colour for all water, so straight seams where it meets photos; the game's waves and glint start at the game's coast, about 2 km off the real one; brown or pale water keeps the game's sand texture.
3. **Do this after A3, and fly the set twice, with heights on demand off and on** (Oliver: control over the mesh may help the ocean masking). With the real ground, water is carved to 0.3 m below sea level out to the real coast, so the game's own ocean, waves and glint can reach it, and real land that the game has under water stands above it. Both parts are built (`WaterCoverageRule`, `heightsOceanMask`) but only checked at Starbase. If it holds elsewhere, the photo tricks at the coast (the water fill on game land) are only needed where heights are missing. It does not help lakes above sea level: the game draws no water there.
4. Colour, for lakes and for coasts without heights: take the fill colour from the Sentinel-2 water nearby, blurred widely, instead of one constant.

## C2. Buildings drawn further out

Oliver, 15 Dec: the default draw distance could be higher, since baked buildings are cheap. Today: landmarks (the 40 biggest per km2) to 8 km, other large buildings to 4 km, small ones to 2 km.

Baking makes them quick to load; what limits the distance is mesh memory (London fills 62 of 96 MB, Houston 36 MB) and drawing. Doubling every distance is about four times the memory.

1. **Let the distance follow the memory:** one factor on all three ranges, as large as fits the budget, moving slowly. Quiet places then see much further with no new memory. Start from 20 / 8 / 3 km.
2. **A light far version** for landmarks and large buildings: plain outline, no storeys, shared corners where possible. Measure the bytes per building.
3. Far buildings rise out of the ground too, so nothing pops at the new edge. Roof lights should be visible as far as the towers are.
4. Measure memory, frame time and hitches over London and Houston, by day and night. Do not raise the 96 MB before that: Oliver's card was at 7.4 of 8 GB.

## C3. Aerial photos for Europe and beyond

Today: the US, New Zealand's Mahia and a few more. Europe is Sentinel-2 at 10 m.

1. **A JPEG decoder for TIFF** comes first: without it none of these can be read. Permissive licence or our own code.
2. Then, in this order, each only after its licence page has been read:

| Country | Photo | Found on 15 Dec | Still needed |
|---|---|---|---|
| Netherlands | 25 cm, 2024 | COG on source.coop, CC BY 4.0 | JPEG, Dutch grid |
| Austria | 20 cm | COG, CC BY 4.0 | JPEG, EPSG:3035 |
| Switzerland | 10 cm | COG | JPEG, Swiss grid, licence |
| Germany | 20 cm | by state; at least one as COG, CC BY 4.0 | list per state |
| France, French Guiana (Kourou) | 20 cm | open licence; archives to download, or a JPEG tile service | check the tile service's terms |
| England (London) | unknown | open licence; ECW files in zips | convert and host ourselves |
| Spain, Italy, Nordics, Poland, Luxembourg, Estonia | | not checked enough | search |

3. Look at Mapterhorn Imagery: an open project gathering Europe's official aerial photos into one tile set. If it already has tiles, it replaces most of the table. Not ready as of the last news found.
4. Outside Europe (Japan, Canada, Australia, Brazil): list sources only.
5. The colour match and the fade at the photo's edge are the ones the US photos already use.

London comes last by this list, although it is a test city: its photos need our own hosting, which waits for Oliver's go-ahead to publish on source.coop.

## D. A start on props and launch sites (only once A has passed)

- **Props (step 4):** cars and containers, two detail levels, made by script, drawn through the building mesh arena. First on the car parks of the Overture map. Tonight at most: meshes, placement and tests, off by default.
- **Launch sites (step 5):** LC-39A first. Tonight at most: which aerials, lidar and maps exist, what is wrong against the photo, and a recipe draft. No change of ground height, since that moves craft in saves.

## Rules for the night

- Order: 0, A, A2, A3, B, C, C2, C3, D, then the list at the end of these rules. If a piece is stuck, write down why and take the next.
- Test profile only; nothing goes to the main profile. No flight while a game is running that the run did not start.
- Each piece: build, full offline check, flight, commit, push to `feature/streaming-engine`. No pull request, no merge.
- The rule stands: slow loading is fine, hitches are not.
- Also from the list, if time is left: the stutter check with building lights (`tonight-sweep`, twice), then the tree fade, then whether an AI model is needed.
- Stop at 85 % of the weekly usage. Leave a report in `docs/reports/`.

## Questions, and what happens without an answer

| # | Question | Default |
|---|---|---|
| 1 | How much may be downloaded tonight, and kept on disk for the world floor? | L5 and L6 only, stop at 10 GB downloaded |
| 2 | Is it fine to look softer right under the craft for a moment, if the view to the horizon is filled sooner? | Yes, above 30 km only |
| 3 | Up to which time warp should the track load? | 100x, coarse levels only above 10x |
| 4 | Where did the coasts look wrong? | The six places in C |
| 5 | Props: cars and containers first, or something else? | Cars and containers |
| 6 | Launch site: LC-39A first? And may its ground height change later? | LC-39A, no height change |

---
name: earthstream-launch-sites
description: Build a real launch site in KSA EarthStream from its map, aerials and lidar - finished ground, joined roads, water, plants, structures, working floodlights, level terrain - or review and repair one. Use for "make launch site X", "do Starbase / SLC-40 / Vandenberg the same way", LC-39A or Starbase changes, site textures (FLUX), pads, towers, pipes, floodlights, buried spawns, cliffs and missing height pages at a launch site.
---

# EarthStream launch sites

[Machine setup and release bake](../../LAUNCH-SITES-SETUP.md)

Make a place a spacecraft can stand on and fly away from: finished, tidy, lit, and joined to the streamed world around it. LC-39A (grass, a lidar-modelled mound) and Starbase (a paved, filled site with concrete circles) were both made this way. A new site is a settings file and a few runs, not new code.

- **Steps, with commands:** [references/new-site.md](references/new-site.md). Follow it in order.
- **State of each site, open points, flights:** [references/handoff.md](references/handoff.md).
- **Sources, coordinates, structures, LC-39A details:** [references/workflow.md](references/workflow.md).
- **Every setting and file format:** `tools/buildings/sitegen/README.md`.

## What Oliver wants of a site

1. **No launch tower and no mount.** The vehicle brings its own. Where a site has no measured mound worth modelling, the pad is a plain concrete circle.
2. **Never a building site.** The newest map footprint rules. Aerials are often a year or two behind it. Draw works finished, with a best guess in the site's own character: grass with pads at the Cape, concrete and gravel at Starbase. Plain ground beats invented buildings.
3. **All roads join up.** No road ends in nothing, every pad is reached, and there is a way round the site. The map rarely has the last links: add them, and say they are ours.
4. **Pipes climb smoothly** to the pad, never in steps.
5. **Water and plants come from EarthStream,** as everywhere else: cut mapped ponds below sea level, lay measured plant heights over the streamed map, keep the compound clear.
6. **Colours meet the streamed ground** without a line.
7. **Floodlights that work.** Use the light masts the map has. Where it has none, or leaves a side dark, make them up: evenly round the pad, off roads, buildings and water. They are real lights of the game, wide enough for a tall rocket.
8. **Structures that fill the view get detail.** A water tower in front of the pad needs round surfaces and legs. Far tanks can be plain.
9. **A mound, ramp or trench is modelled by hand** as clean flat faces that follow the lidar. Lidar drawn directly looks ragged.

## Rules that do not bend

- Bake into a staging root (`D:/KSAData/work/sites-next`). The game reads `D:/KSAData` live. Swapping assets or a DLL into the main profile needs Oliver's yes for that one time.
- A flight on the test profile (`~/KSA-TexProfile`) may go ahead unless a game is already running. Never close one you did not start.
- Never open `D:/KSAData/cache` with a build that has other recipe numbers. Reading its files is fine.
- The survey is the ground, except where the site is newer than the survey. Then `levels` in the settings file says what was levelled and why. Never bend terrain to hide a bad model.
- AI makes colour and grain only. Surfaces, edges, water, heights and collisions come from the map and measurements.
- No `overpass-api.de`, no `rockyweb.usgs.gov`, no retry loops against public servers.
- Commit and push to a branch as soon as something builds and its checks pass. No pull request unless asked.

## Look before saying it is done

Look at the plan, the blend over the streamed photo, then the flight's pictures: the whole site from 700 m, each pad from its mast height, where roads meet, the water, the border, and **by night with something tall on the pad**. Send Oliver the pictures. Say what is invented, what is not checked, and how old each source is.

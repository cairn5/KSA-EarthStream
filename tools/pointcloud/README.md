# Starbase lidar point-cloud viewer

GPU point-cloud viewer for the USGS 3DEP airborne lidar over Starbase / Boca Chica
(survey `TX_LowerRioGrande_2_D22`, flown Jan-Feb 2023), coloured from the NOAA 2022
25 cm ortho. Two parts:

* `prepare.py` fetches the Entwine Point Tile (EPT) nodes for an area from the public
  `usgs-lidar-public` S3 bucket and builds a level-of-detail dataset.
* `serve.py` + `viewer/` is a static three.js viewer that streams that dataset.

Python: `D:\KSAData\venv\Scripts\python.exe` (needs numpy, pyproj, rasterio, laspy[lazrs]).

## Run

```powershell
$py = 'D:\KSAData\venv\Scripts\python.exe'
cd C:\Users\Oliver\Code\KSA-EarthStream\.claude\worktrees\streaming-engine\tools\pointcloud

# 1. prepare (fetches only node files that are not cached yet, then rebuilds the dataset)
& $py prepare.py --area wide --max-depth 10 --full-area pada   # the main build -> ...\starbase
& $py prepare.py --area pada --dataset starbase_pada            # Pad A only, full density

# 2. serve, then open http://127.0.0.1:8766/ in Chrome/Edge (Ctrl+C stops the server)
& $py serve.py
```

Both datasets are already built (13 Dec 2026), so for a play session only step 2 is
needed. Open `http://127.0.0.1:8766/` for the wide build (107.2 M points) or
`http://127.0.0.1:8766/?data=starbase_pada` for Pad A only (62.6 M points). The browser
needs internet access once to load three.js 0.170 from jsDelivr.

Each `prepare.py` run rebuilds its `--dataset` folder (default `starbase`) under
`D:\KSAData\work\pointcloud\` from the cached nodes. A rebuild of the wide area takes
about 4 minutes and needs several GB of RAM.

Current builds:

| dataset | area | points | LOD nodes | on disk |
| --- | --- | --- | --- | --- |
| `starbase` | wide, EPT depth <= 10 (about 2.5 pts/m², 0.6 m spacing), Pad A box at full depth (about 30 pts/m²) | 107.2 M | 2605 | 2.1 GB |
| `starbase_pada` | Pad A box, full depth | 62.6 M | 1368 | 1.25 GB |

### prepare.py options

| option | meaning |
| --- | --- |
| `--area pada\|wide\|lat0,lat1,lon0,lon1` | crop area. `pada` = 25.990-26.002 N, 97.163-97.150 W; `wide` = 25.982-26.008 N, 97.195-97.145 W |
| `--max-depth N` | deepest EPT level to use (11-12 is full density here; 10 is about 1/12 of the points) |
| `--full-area A` | an area kept at full depth even when `--max-depth` is lower; repeatable |
| `--plan-only` | walk the hierarchy and print node and point counts per depth, without fetching any nodes |
| `--no-fetch` | no network at all, build from whatever is cached |
| `--no-build` | fetch only |
| `--dataset NAME` | output folder under `D:\KSAData\work\pointcloud\` |
| `--shift-e/--shift-n M` | extra metres added to the lidar easting/northing (to fix the alignment against the ortho if needed) |

Fetching is sequential (one request at a time over a kept-alive connection), uses its
own User-Agent, and stops at the first 403/429/5xx or network error without retrying.
Re-running carries on where it stopped. Node files are cached forever in
`D:\KSAData\raw\lidar_ept\` (`ept.json`, `ept-hierarchy/*.json`, `ept-data/*.laz`).
The point density is about 30 pts/m², and the LAZ files take about 7 bytes per point, so
Pad A alone is about 0.25 GB of LAZ. The cache now holds 3209 node files, about 0.59 GB.
The whole wide area at full depth would be about 4 GB (roughly 560 M points), which is why
`--max-depth 10 --full-area pada` is the wide build. To add full density somewhere else,
add another `--full-area lat0,lat1,lon0,lon1`. For example, the build site is roughly
`25.984,25.992,-97.191,-97.183`. Check the size first with `--plan-only`.

Colour comes from every local NOAA 2022 tile (EPSG:6343, 25 cm) found in
`D:\KSAData\raw\imagery\noaa_14632\`. Today that is `2022_684000e_2877000n` and
`2022_681000e_2877000n`, which together cover E 681000-687000 and N 2874000-2877000.
Tiles that are still downloading are skipped. Points outside the tiles have no ortho
colour and are drawn grey-blue from intensity. That covers everything north of
N 2877000 (local y > 250), the strip west of E 681000, and the sea. Each point takes
the nearest ortho pixel at its XY, so tall structures pick up the colour of the 2022
roof or ground below them. The ortho is a year older than the lidar and is not a true
ortho. If `2022_684000e_2877000n_orthomosaic.tif` is missing, a 0.5 m window of the
remote COG is read once and cached under `D:\KSAData\work\pointcloud\cache\`.

## Dataset format

`D:\KSAData\work\pointcloud\<dataset>\index.json` plus `nodes\<id>.bin`.

* Coordinates are metres in a local frame: `x = E - 684750`, `y = N - 2876750`
  (EPSG:6343, NAD83(2011) / UTM 14N), `z` = NAVD88 height. The EPT is EPSG:3857 with Z
  left unchanged from the source. `ept.json` declares no vertical CRS. Ground (class 2)
  has a median of +0.83 m, with 1-99 % at 0.21-4.9 m, and water (class 9) has a median
  of +0.35 m. That matches orthometric NAVD88 (GEOID18) heights on this coast, where
  ellipsoidal heights would be about -25 m. XY goes EPSG:3857 -> EPSG:6343 through
  PROJ's null NAD83(2011)/WGS 84 step. On the tank farm, the lidar lines up with the
  ortho to within about 0.5 m.
* LOD is a random-priority quadtree. Points are put in a density-equalised random
  order: each point gets the key `Exp(1) * local density`, with density counted on an
  8 m grid. As a result, the first points of any region are spatially uniform even
  where full-density Pad A meets the thinner wide area. Each node keeps the first
  65,536 points in its square and passes the rest to its four quadrant children. A node
  drawn together with its ancestors is therefore an even sample of its square. Each
  node also stores `s`, the spacing of that sample over the occupied part of its square
  (from a 32x32 occupancy grid), which the viewer uses for adaptive point size. Node
  z bounds ignore noise classes 7 and 18, which reach up to 1.3 km.
* Node file layout (little endian, struct-of-arrays, `n` = node count):
  `float32 position[3n] | uint16 intensity[n] | uint8 rgb[3n] | uint8 class[n] | uint8 returns[n] | uint8 flags[n]`
  (20 bytes per point). `returns` = return number in the low nibble and number of returns
  in the high nibble. `flags`: bit0 has ortho colour, bit1 synthetic, bit2 key point,
  bit3 withheld, bit4 overlap.
* The index also has the bounds, the class histogram, the intensity stretch, the
  z range, the origin/CRS, the presets and the node tree
  (`id, l` level, `n` count, `s` spacing, `b` bounds, `c` children, `p` parent).

## Viewer controls

| input | action |
| --- | --- |
| left drag / right drag / wheel | orbit / pan along the ground / zoom towards the cursor |
| double-click | orbit around the clicked point |
| W A S D, Q E | fly forward, left, back, right, down, up (moves the camera and the orbit centre) |
| Shift / Alt | 5x faster / 5x slower flying (base speed slider in the panel) |
| click | shows the clicked point's E/N/height in the panel |
| M, then two clicks | measure: 3D distance, horizontal distance, height difference, bearing, slope |
| Esc | clear the measurement |
| 1-9 | camera presets: Pad A tower, orbital launch mount, tank farm, beach, suborbital pads, build site (wide build only), overview |
| C | cycle the colour mode |
| H | hide or show the panel |

Panel:
* Colour modes: true colour (NOAA), elevation (adjustable ramp), classification,
  intensity, return number.
* Class toggles: ground, building, vegetation, water, bridge, unclassified, noise, other.
  Noise is off by default.
* Height clip: hide everything below a height, or clip everything above one.
* Point budget from 1 to 30 M. Size modes: adaptive (from the LOD spacing), fixed world
  size, or fixed pixels. Max point size in pixels. Detail threshold: how fine the LOD
  refines, in pixels per point.
* Eye-dome lighting on/off, strength, radius.
* The HUD shows FPS, points drawn against the budget, nodes, points in GPU memory, and
  the camera position.

Nodes are streamed nearest and biggest-on-screen first, at most six requests at a time,
and only while the point budget lasts. Nodes not used recently are dropped once GPU
memory holds about 1.6x the budget.

Measurements and picks are read from the rendered depth of the last frame, so they land
on whatever point is visible under the cursor, with the current class filters and clip
applied.

## What is in the 2023 data

* The Pad A tower is at local (-52, -193), with a lattice about 17 m square. It stands
  vertical: the centroid of each 10 m slice stays within about 3 m from 20 m up to the
  top. The lattice top is at 150-159 m NAVD88 on a pad at about +2 m, and a few points
  reach 177 m.
* A 9 m column on the orbital launch mount at (-21, -193) runs from the table (about
  20-30 m) to about 139 m. This is most likely the full Ship 24 / Booster 7 stack, which was on the
  pad during the survey. The chopsticks are visible at about 80-100 m and 120-130 m.
* The tank farm has eight tanks about 39 m tall at (0..50, -100..-75). The build site
  has the mega bay at about 102 m, the high bay at about 83 m, and cranes up to about
  135 m, around (-3400, -1350).
* Classes present: 1 unclassified, 2 ground, 3/4/5 vegetation, 6 building (tower, stack
  and tanks are class 6), 7 low noise, 9 water, 18 high noise, 20 ignored ground. There
  is no class 17 (bridge) here.

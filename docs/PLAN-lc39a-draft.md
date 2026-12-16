# LC-39A: draft (16 Dec 2026)

Nothing here is built. Ground height stays as it is: changing it moves craft in saves.

## Sources

| Source | What | Date | Detail | Licence | State |
|---|---|---|---|---|---|
| NOAA Emergency Response Imagery (Milton) | Aerial photo | Oct 2024 | about 0.25 m | CC0 | In the mod already, read live at the Cape |
| The same (Ian) | Aerial photo | Oct 2022 | about 0.25 m | CC0 | In the mod already |
| [Florida Peninsular lidar, Brevard](https://www.fisheries.noaa.gov/inport/item/75872) | Height grid | Dec 2018 to Mar 2019 | 0.76 m | No access limits stated | NAVD88 in US survey feet. Not checked: gaps over the space centre |
| OpenStreetMap | Pad outline, flame trench, 6 tanks, 1 tower, pipelines, about 25 buildings | live | | ODbL | Read in part. No crawlerway or hangar seen by name |

Not checked: NAIP 2023/24 over the Cape, county and state photos, Overture.

## Steps

1. Compare the 2024 photo with what the mod shows now, and list what is wrong. This decides the rest.
2. Save an OpenStreetMap extract of the pad, as for Starbase (`tools/baker/esbaker/osm.py`).
3. Fetch the lidar for the pad and take heights of the tower, hangar and tanks from it. The lidar is older than the pad's latest changes, so the photo wins.
4. Buildings with `tools/buildings/build_buildings.py --site lc39a`. Its inputs, landmark and `exclusions.json` are Starbase's and need Florida entries. Tower and flame trench as plain shapes.
5. Check with the baker's tests, once their Starbase points can be set.

Only if the ground is to change as well: `bake_heights.py`, `heightbuild.py` and `datum.py` are tied to Starbase (UTM 14N, its height offset, its river) and need a Florida version.

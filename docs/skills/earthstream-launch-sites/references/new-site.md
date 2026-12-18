# A launch site, step by step

Work in the feature checkout. `$geo` is `D:/KSAData/venv/Scripts/python.exe`, `$gen` is `D:/KSAData/sitegen/venv/Scripts/python.exe`, `$root` is `D:/KSAData/work/sites-next`. Set `TMP` and `TEMP` to `D:/KSAData/sitegen/tmp` before using `$gen`.

## 1. Gather, and find out what is newest

1. **Map.** An OpenStreetMap extract of the area as `<root>/sitegen/<site>/map.json` (the API's `map.json?bbox=`). Check the date on every large way: `timestamp`, `check_date`, notes. Anything tagged `construction` is a work to draw finished.
2. **Sharp aerial.** NAIP from Planetary Computer (STAC search, collection `naip`). Newest first. Write down its date.
3. **Is the map right?** Put the map over a cloud-free Sentinel-2 pass of the last weeks (collection `sentinel-2-l2a`, asset `visual`, 10 m). It is coarse, but it shows which ground is built now. At Starbase it confirmed the 2026 fence, two years ahead of the sharp photo.
4. **Ground.** Sample the game's own height layer over the site, not only the lidar. Look for heaps, ponds and slopes older than the site.
5. **Lidar points** for plants and for any mound: a public EPT from `usgs-lidar-public`.
6. **What stands there already:** the building set (`D:/KSAData/buildings`), the game's own pad, other mods' pads and lights.

Draw all of it in metres from the launch marker, on one picture, before deciding anything.

## 2. Write `tools/buildings/sitegen/sites/<site>.json`

Copy the site that is most alike: `lc39a.json` for grass and a mound, `starbase.json` for a paved site.

- **Compound.** `compoundWays` from the map, or `compoundEN` corners taken from the fence. Let it reach over an adjoining road if the old photo has shadows or works there.
- **Finished works.** `finishedWays.ways` for a part, or `"all": true` for the whole compound. `ground` is what lies between things: `grass`, `gravel`, `concrete`. `surfaces` sets parts of it apart. `colours` fixes colours when the photo shows no finished ground to measure.
- **Pads.** `pads` with `circleM` draws a concrete circle, and the mod leaves out the game's own pad there (and any other mod's on that landmark, with its masts and lights), so craft stand on the ground itself. Two or more pads are fine. A pad without coordinates lies as far from its tower as the known one does.
- **Roads.** Mapped roads come by themselves. In `roads` add a loop inside the fence, a way to every pad from two sides, and links between loops. Give each made road ends that lie on another road or in a pad's circle. Keep them out of ponds. `facility.py` joins what dead ends are left.
- **Left out.** `removedWays`: towers, mounts, trenches under construction. Used for ground and structures alike.
- **Water.** `basins`: the map's ponds.
- **Ground in use.** `worn` for a yard rather than a finished pad: `raggedM` lets surfaces run into each other, `edgeM` frays the plate's border, `stains` puts brown patches where pictures show them. The model then draws stains, drifted sand and tyre marks, and only each surface's overall colour is set from `colours`. Without `worn`, `colours` paints flat surfaces (fine for a tidy pad, wrong for a working yard). Sandy tracks (`"surface": "track"` on a road) stay on sand: where they cross paving they become a worn lane of it.
- **Things.** `things`: car parks (`photo: true` puts a model on each car of the streamed photo, also along a road verge; `false` fills by chance where the plate covers the photo), rows of containers, and a chain-link `fence` along the compound with a gate wherever a road crosses. Keep containers away from the pads.
- **Levels.** `levels` when the survey is older than the site: the compound at the level of its measured finished part, each pad on top, a blend of 10 to 15 m.

## 3. Ground, if the site needs levelling

`level.py <site> --root $root` writes a changed copy of the height layer. It touches only the pages under the site. Physics and drawing both use it. Keep the level a saved craft already stands on. For a layer that ships with the mod, rebuild `mod/Ground` from the new one (handoff, "Rebuild").

A measured mound is modelled instead: see `esbuildings/cape_plate.py`. Fit flat faces to the lidar, cut them against each other exactly, keep physics on the survey and lower only the drawn terrain under the model.

Line the newest picture you have up with the map before drawing the layout (match its edges against the streamed photo; Starbase's fitted to a few metres). Use such a picture only to see where things are: never put its pixels into the mod.

## 4. Plan and lights

```powershell
& $geo tools/buildings/sitegen/facility.py <site> --root $root --pages <a page cache that has the site>
& $geo tools/buildings/sitegen/lights.py <site> --root $root
```

Look at `facility-plan.png` with the structures and lights drawn over it. Fix the settings until every road meets another and no light stands on one. This is the cheapest place to find a mistake.

`lights.py` uses mapped masts (`tower:type=lighting`) between 25 and 260 m from a pad, ignores heights of centimetres, and fills any gap wider than 80 degrees. With none mapped it makes six a pad. The result is `pads.json`: the mod stands the masts and lights them from sunset to sunrise. The beam is full within 40 degrees of its axis and ends at 66, aimed 60 m up. Strength follows from the distance (`PadLights.AtPad`).

## 5. Paint

```powershell
& $gen tools/buildings/sitegen/generate.py facility <site> --root $root --seed 48
```

About 40 s a picture. Try four to six seeds and compare them with the plan side by side. Reject any with pools, lawns, vehicles or roads of their own.

The model draws whatever the text names. The instructions leave out grass and water when the plan has none, and mapped ponds are painted afterwards. If a new kind of ground keeps turning into something else, change the text and the plan's colours, not the number of seeds. Write the chosen seed into the settings file.

Give the surfaces' colours in `colours` on a paved site. Then each mapped surface keeps its own colour and takes only wear and grain from the picture, whatever the model drew there.

For a sharper plate, once the seed is chosen, draw it again with `--tiles 3` (3 x 3 overlapping tiles at 2 px/m, about 4 min a site; run the plain call first, it supplies the broad tone), for `facility` and then `relief`. `materials.py` accepts either size.

Then `generate.py relief`, `materials.py`, `pack.py`, `plants.py`, in that order. Look at `pbr-<seed>/blend.png`: the plate on the streamed photo, as the game shows it.

## 6. Structures

`merge_buildings.py --out $root/buildings/<set>` and `prepare_site.py <set> --root $root` (for LC-39A add `--site lc39a`). Compare ids with the live set: only what you meant to remove may be gone. Building bases sample the terrain, so they follow the levelled ground.

Tall landmarks (water towers, masts, pylons, floodlights) are drawn by the mod from the map: `src/EarthStream.Core/Props/Landmark.cs`.

## 7. Check, then fly

1. Offline: build, Core, Bake, Predict and Driver tests, ShaderCheck, Python tests. Run `dotnet test` for Predict and Driver.
2. Other sites' outputs must not change: compare `classes.png` and `coverage.png` of the sites you did not touch.
3. Deploy to the test profile with **full paths** and compare the installed DLLs with the built ones. A relative `-ModDir` installs another checkout without a word.
4. Point that profile at the staging root: `dataRoot`, `heightsPyramid`, `buildingsSet`, `additionalBuildingSets`.
5. Fly the tour (`EARTHSTREAM_SAVE_TOUR`, `SaveTour.cs`) with a craft on the pad: day views first, then night. Read the log for "Launch site ground", "left out" and the floodlight count.
6. Send the pictures, fix, fly again.

## 8. Finish

Update the handoff: sources and dates, what is invented, what was seen, what was not. Commit and push. Copy this skill folder over `~/.claude/skills/earthstream-launch-sites` and `~/.codex/skills/earthstream-launch-sites`. Installing on the main profile is a question of its own.

## Traps we fell into

| Seen | Cause | Do |
|---|---|---|
| Nothing new in the flight | The wrong checkout was installed | Full paths, compare hashes |
| Lawns and pools on a paved site | The text named grass and water | Leave them out of the text |
| Works still visible | Only a part was "finished" | `all`, and reach over the road |
| A 6 m heap under a new pad | Lidar older than the site | `levels` |
| Ragged trench and ramp | Lidar drawn directly | Hand-made flat faces |
| Mound brighter than the ground | Building materials are lit brighter | `GROUND_SHADE` |
| Towers back after a rebuild | Left out in one tool only | `removedWays` feeds them all |
| A round lawn over our concrete | The game's own pad | `circleM` on the pad |
| Masts there by day, gone by night | Only the near version of a block had them | Fill both versions |
| Orange patches, teeth along roads | The model's edges are not the map's | `colours` |
| Marsh colour in the concrete's rim | Border blending meant for grass | `colours`, small `featherM` |
| Old tank shadows outside the fence | The plate ended at the fence | Take the outline over the road |
| Site looks square and flat | `colours` without `worn`, drawn roads on paving | `worn`, tracks only on sand |
| Roadside cars stay flat | The plate covered them, or no car park there | Plate edge short of them, a `photo` park |
| Light mast 0.2 m high | The map's `height` | Heights under 8 m are ignored |

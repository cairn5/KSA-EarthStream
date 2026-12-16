# 13 · Props: parked cars and tall landmarks

Cars on mapped car parks, and pylons, wind turbines, masts, lightning towers and water towers. Both are drawn by the mod but **off** in `mod.toml` (`parkedCars`, `landmarks`) until someone has seen them in the game. Visual only: no colliders, nothing in saves.

![Cars at the KSC visitor complex, LC-39B, pylons near Palm Springs, San Gorgonio wind farm](13-props-views.jpg)

*From `tools/props/PropCheck`, not the game: flat ground, no shadows, no haze. The car picture is over the real aerial photo.*

## Where the data comes from

Overture's base theme, layer `infrastructure` (`base.pmtiles`, ends at zoom 13). It is mostly OpenStreetMap, under the same ODbL as the buildings, so the credit line stays as it is. Found within about 7 km of each place (release 2026-11-18.0):

| Place | Car parks | Tall things |
|---|---|---|
| Starbase | 25 | none but street lamps |
| LC-39A and B | 91 | 11 lightning towers, 15 light masts, 3 water towers, 6 radio masts |
| Cape Canaveral SFS | 98 | 12 lightning towers, 84 light masts, 26 pylons, 25 radio masts, 3 water towers |
| Brownsville port | 82 | 87 pylons, 35 radio masts |
| Vandenberg | 8 | 3 radio masts, a water tower |
| Kourou | 30 | 73 pylons, 8 lightning towers |
| Baikonur | 4 | 176 pylons |

Wind farms are mapped turbine by turbine, many with rotor size or power.

## Cars

- **With an aerial photo** (`PhotoCars`): the cars are found in the photo (the cached level 16 page, 0.6 m a texel) and each model stands on the flat car it replaces, in about its colour. An empty car park stays empty.
- **Without one** (`ParkingLayout`): rows, 45 % of the bays taken, always the same.
- Cars wait up to about 30 s for a photo that may still come, then stand by chance.
- Only open car parks: none with storeys, along streets or on roofs. None on launch pads or in buildings.
- Drawn to 1.5 km, at most 1400 in a quarter of a map tile.

## Landmarks

- Heights: the map's where it has them; a pylon's from the voltage of its line, a turbine's from rotor or power; else the usual (light mast 24 m, phone mast 35 m, radio mast 45 m, water tower 38 m, lightning tower 90 m).
- From 60 m up drawn to 10 km, the others to 5 km.
- Some are mapped as buildings too, and stood there as solid blocks: the three lightning towers of LC-39B (146 m) and its water tower (88 m). With `landmarks` on, the landmark takes their place and their height.
- Left out: wires, street poles, small turbines, and everything in the area of the Starbase set.

## Cost

Same mesh space and draw path as the buildings, so no new textures or shaders. Props may use a twelfth of the arena (8 of 96 MB), are built after buildings, and give way when a building needs the room. A full car-park block takes about 2 MB near, 1 MB from 450 m. Finding about 800 cars takes 0.3 to 0.5 s on a bake thread.

## Not known yet

- **The game:** look, brightness, flicker of thin lattices far off, and frame time.
- **Waiting:** with `landmarks` on, a tile's buildings wait for the landmark map, at most 8 s.
- **Misses:** some cars in full rows are not found. Dark ones appear now and then at tree edges and corners of shadows. Saturated reds and blues come out duller, because the paints are the roof colours.
- **Turbines** stand still and all face the usual wind.
- **Not prefetched:** the prefetch tool does not fetch the landmark map.

## Checking a place

```
EarthStream.Prefetch area --lat 28.5215 --lon -80.6805 --radius-km 0.8 --layers aerial --min-level 15 --max-level 16 --cache-root D:/KSAData/props_check
PropCheck D:/KSAData/props_check 28.5215 -80.6805 300 50 60 out.ppm 300
```

Never point either at the game's own cache.

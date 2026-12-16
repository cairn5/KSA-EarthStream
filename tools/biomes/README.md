# Biome plants

What grows where, and the plants themselves. Background, choices and wiring: `docs/research/12-biome-plants.md`.

| File | Does |
|---|---|
| `biomes.toml` | The table: biomes, their plants and shares, and the rules from ecoregion to biome. Edit this. |
| `build_biome_map.py` | Table + RESOLVE shapefile -> `mod/Biomes/biome_map.png`, `biomes.json` |
| `check_places.py` | What would stand at fourteen real places (small network reads) |
| `plants/build_plants.py` | Draws the textures and meshes -> `mod/Meshes/Biomes`, `mod/Textures/Biomes`, `mod/BiomePlantsAssets.xml` |
| `plants/contact_sheet.py` | The pictures in `docs/research/12-*` |
| `PlantCheck` | `dotnet run --project tools/biomes/PlantCheck`: loads the results with the game's own loader classes |
| `test_biomes.py` | `python -m pytest tools/biomes` |

Python: `D:/KSAData/venv/Scripts/python.exe`. The textures need `zstandard` to come out small; it is in
`D:/KSAData/biomes/pylib` (`PYTHONPATH`). Source data is in `D:/KSAData/biomes`, not in git.

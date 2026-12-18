# Test data root

A small copy of the data root (`D:\KSAData`) for CI: point `EARTHSTREAM_DATA` here and the building tests that read
real site data run without the full data root. About 14 MB.

- `buildings/lc39a`, `buildings/starbase_merged2`: `manifest.json`, `report.json` and `tiles/` of the two launch-site
  building sets, as baked for the 2026.12.18 release.
- `buildings/starbase_lod2/buildings`: the LoD2 JSON sidecars (not the `.npz` meshes), for the far-LOD roof check.

Not here, so those tests skip on CI: the prepared packs (`prepared/`, about 415 MB), the materials, the raw imagery and
heights, and the game's own files.

After rebaking a site, copy the same files from the data root again so the tests follow the new bake.

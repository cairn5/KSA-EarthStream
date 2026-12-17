# KSA-EarthStream

Terrain imagery streaming for Kitten Space Agency: a multi-level tile pyramid on disk, paged to the GPU and sampled by the planet shader. First data packs: a global ~60 m land mosaic and a sub-metre SpaceX Starbase (Boca Chica) patch with generated buildings.

Bulk data lives outside the repo (default `D:\KSAData`).

## Builds and releases

The same route as KSAero and AdvancedFlightComputer:

1. **CI** (`ci.yml`) runs the offline tests and builds the mod package for every pull request and every push to `main`. The game's assemblies are replaced by reference copies without code, fetched for the `TestedGameVersion` in `src/EarthStream/EarthStreamMod.cs`.
2. **Nightly** (`nightly.yml`) publishes that package as a pre-release once a day if `main` has changed, or when started by hand.
3. **Promote nightly** (`promote.yml`, by hand) turns a nightly into a draft release with the same zip. It refuses a `mod.toml` that points at a folder on one PC (`D:\...`). Publishing the draft is the release.
4. **Publish to SpaceDock** (`spacedock-publish.yml`) uploads a published release. It is skipped until the repository variable `SPACEDOCK_MOD_ID` is set.

Repository secrets: `KSAREFS_ID` and `KSAREFS_KEY` (read-only key for the reference assemblies), later `SPACEDOCK_USERNAME` and `SPACEDOCK_PASSWORD`.

`dotnet build src/EarthStream -c Release -p:DeployToMods=false` makes the same zip locally, in `src/EarthStream/bin/Release/net10.0/`.

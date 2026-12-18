# Handoff: finish the release preparation (branch `codex/release-wip`)

Branch `codex/release-wip` (from `codex/lc39a` at 82a49e8) holds unfinished, **unbuilt, untested** work from two helpers stopped at the usage limit. Read `docs/RELEASE-REVIEW.md` first: it lists what a player without `D:\KSAData` gets today and the fixes.

## Oliver's decisions

- Everything lives **next to the mod** (each game profile has its own `mods\EarthStream` under Documents). `dataRoot ""` = the mod folder; cache = `<modDir>\cache`; launch sites ship in `<modDir>\Sites\sitegen\<site>\{site.esmat,plants.esmk,pads.json}` and `<modDir>\Sites\buildings\<set>\`. Look in `Sites` first, then `dataRoot`.
- Shipped `mod/mod.toml` has no `D:\` paths. Oliver's own paths go in a git-ignored `mod.local.toml` next to it (same keys, overriding).
- Cache: default **30 GB**; Sentinel-2 (`ondemand_s2`) levels **5–7 never evicted** (about 6 GB for the whole Earth at ~330 m a pixel); warn in the window when the drive has less free space than the cap; show cache folder/lock failures in the window, not just the log.
- Launch sites go **in the main zip**. Shrink the plates first: in `pack.py`, fill BC7 blocks wholly outside the coverage (dilated a few blocks) with one constant block at every mip; blocks inside must stay byte-identical. Today: plate 179 MB raw, ~145 MB 7z each; building sets 380 MB → 108 MB zipped.
- The launch-site baking must work on any machine: no hard-coded paths, requirements for both Python envs, and a setup guide.

## State of the branch

Done in part (check every piece):
- C#: `src/EarthStream.Core/ModPaths.cs`, `Sites` lookup in `SitePlate/SitePads/SitePlants`, `EarthStreamConfig`, `PageCache` kept levels plus `tests/EarthStream.Bake.Tests/CacheKeepTests.cs`, `CacheRootLock`, `OnDemandRuntime`/`OnDemandWindow` messages, `mod.toml`, `README.md`, `.gitignore`.
- Tools: `tools/buildings/esbuildings/paths.py` (`EARTHSTREAM_DATA`, default `D:\KSAData`) and paths replaced across `tools/buildings` and `tools/roofs`; `pack.py` blanking (unfinished); `tools/release/pack_release.ps1` (unfinished).

Not started:
- `docs/LAUNCH-SITES-SETUP.md`: fresh PC → both venvs → `fetch_models.py` → inputs (no Google imagery in the mod; never use overpass-api.de or rockyweb.usgs.gov) → bake sequence from `tools/buildings/sitegen/README.md` with `--tiles 3` → test profile → install into `mods\EarthStream\Sites`. Link it from the sitegen README and the skill.
- Requirements files from `D:/KSAData/venv` (geo) and `D:/KSAData/sitegen/venv` (model).
- `mod.local.toml` with Oliver's current values (`dataRoot 'D:\KSAData'`, `pyramid 'D:\KSAData\pyramid_blend3'`, plus any other `D:\` keys from the old `mod.toml`).

## To finish

1. `dotnet build EarthStream.slnx -p:DeployToMods=false` (0 warnings), all `tests/` pass, `D:/KSAData/venv/Scripts/python.exe -m pytest -q tools/buildings/sitegen tools/buildings/tests`.
2. **Recipe check:** the page bake fingerprint covers `Bake/(Bake|Geo|Tiff|Layers|Heights|Maps|Jpeg)` and `Core/(CubeMap|Page*|Packs|Heights|Buildings…)`. Its numbers must be unchanged, or opening `D:\KSAData\cache` deletes Oliver's pages. Test with a separate cache folder first.
3. Finish `pack.py` blanking; re-pack both sites in `D:/KSAData/work/sites-next` only, never the live `D:\KSAData\sitegen`. Then run `pack_release.ps1` (built mod + `Sites`, newest `prepared\` folder only, never `mod.local.toml`, `user-settings.json` or a cache) and report the zip size.
4. Fly the test profile (`C:\Users\Oliver\KSA-TexProfile`, allowed) with a fresh mod folder and no `mod.local.toml`, to check a player's first run. Never deploy to the main profile without Oliver's yes.
5. Commit and push to `codex/release-wip` or `codex/lc39a`, never main; ask Oliver before opening a PR.

# Before release: where EarthStream keeps its data (review, 17 Dec 2026)

Read-only review of the code; nothing was run on a machine without D:. File references are to this branch.

## What a player gets today

- **No D: drive (or a read-only one):** no streamed imagery, heights, roads, buildings, plants or night lights. `dataRoot` defaults to `D:\KSAData` (mod.toml:21 and `EarthStreamConfig.cs:18`), the cache to `<dataRoot>\cache` (`EarthStreamConfig.cs:315`). `Directory.CreateDirectory` in `CacheRootLock.cs:21` runs outside its `try`, so the whole on-demand tier switches off with one log line and nothing on screen.
- **A writable D:** everything streamed works (no keys needed anywhere), the folder is created.
- **Launch sites:** none for anyone but Oliver. Plates, plants, pads (lights, fences, cars) and the two building sets are only looked for under `dataRoot` (`SitePlate.cs:32`). The mod ships only the Cape and Starbase ground heights (`mod/Ground`, 45 MB). README line 25 promises the launch sites.
- **Other D:\ keys** (`pyramid`, `heightsPyramid`, `buildingsSet`, `additionalBuildingSets`) fail soft; a missing building set is skipped without a log line (`BuildingRuntime.cs:153`).
- **One process per cache folder:** a second game or the prefetch tool waits 60 s, then runs with streaming off for the session.
- **First run** shows stock ground until pages arrive; nothing says to expect that.
- **Updates** overwrite mod.toml, so a player's own `dataRoot` or `cacheRoot` is lost (cache sizes survive in `user-settings.json`).

## Smallest changes, in order

1. `EarthStreamConfig.cs`: default `dataRoot` to `%LOCALAPPDATA%\EarthStream` (and treat "" or a relative path as that), cache under it.
2. `CacheRootLock.cs` / `OnDemandRuntime.TryStart`: catch a folder that cannot be made, fall back to the per-user folder, say so in the window.
3. `mod/mod.toml`: no D:\ paths in the shipped file (keep Oliver's in a local override).
4. Launch-site data, about 740 MB in all: per site only `site.esmat` (179 MB), `plants.esmk`, `pads.json`, plus the building sets (`lc39a` 151 MB, `starbase_merged2` 215 MB, of which part may be optional). Ship as a separate download unpacked into the data folder, or in the mod with the lookups also trying the mod folder. Until then the README should not promise them.
5. Show an on-demand start failure in the window, not only the log; log a missing building set.
6. README: a short "first run" note (imagery comes as it downloads, about 20 GB cache by default, one game per cache folder) and where the cache lives.

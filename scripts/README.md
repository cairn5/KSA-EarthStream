# Windowed test loop

Scripted, windowed KSA runs against a dedicated test profile. The Documents profile
(`Documents\My Games\Kitten Space Agency`) is never touched. Every script refuses paths under
Documents, Program Files or the game install. Paths are compared in full after resolving junctions,
symbolic links and 8.3 short names, never by substring.

Each game run and each deploy needs Oliver's go-ahead. A run takes about 35 s to boot plus the
scenario time. The first boot of a new profile is slower because it rebuilds the pipeline cache.

## One-time setup

```powershell
dotnet build src\EarthStream.Driver\EarthStream.Driver.csproj -p:DeployToMods=false   # stages .\driver-mod\
powershell -ExecutionPolicy Bypass -File scripts\new-test-profile.ps1 -Mods .\driver-mod
```

`new-test-profile.ps1` creates `%USERPROFILE%\KSA-TexProfile` with:
- a marker file;
- `settings.toml`: Windowed 1920x1080, no welcome popup, no changelog, no update check, no
  system-selection screen (boots straight into a Sandbox game in Sol), no warp-stop interruptions;
- `manifest.toml`: Core plus the given mods.

## Per change

```powershell
powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod
powershell -ExecutionPolicy Bypass -File scripts\run-windowed.ps1 -Scenario smoke -TimeoutSec 180

# Imagery runs: safeMode must be false (the worktree's mod.toml has that); -SafeMode sets the deployed copy only,
# and optionally point it at another pyramid (any [EarthStream] key works with -Set key=value).
powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false -Set "pyramid=D:\KSAData\pyramid_blend"
powershell -ExecutionPolicy Bypass -File scripts\run-windowed.ps1 -Scenario starbase-checker -TimeoutSec 400

# Buildings ship off (buildings = false) until the first buildings run passes; turn them on in the
# deployed copy for starbase-buildings. -Set also takes a one-entry inline table as written:
powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false -Set "pyramid=D:\KSAData\pyramid_blend,buildings=true"
powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false -Set "clutterLayerStrength={ gulf_landsat202507 = 0.4 }"
```

Start with `smoke`. It boots, waits until the game is in flight, takes one nadir screenshot of
Starbase from 1500 m and exits. It uses no time warp and no save, so it is the shortest run that
proves the whole chain: profile, mods, driver, camera and screenshot.

Each run writes to `D:\KSAData\screens\<yyyyMMdd-HHmmss>-<scenario>\`:

| File | Contents |
|---|---|
| `NN-<pose>.png` | One screenshot per pose |
| `driver-result.json` | Status, current step, sun target and achieved elevation, per-shot data (altitude, terrain height, sun elevation, camera offset), notes and the driver log. Rewritten after every step and shot, so a timeout keeps the partial data. |
| `starmap.log` | StarMap console output, written live (kept even when the game is killed) |
| `logs\` | Game logs written during the run |
| `unclaimed\` | Screenshots the driver did not claim |
| `window-at-timeout.png` | The game window when a timeout hit, if it could be captured |
| `run.json` | Summary written by `run-windowed.ps1`: manifest changes, warnings, window titles, the timeout snapshot, what was killed |

Exit codes:
- 0: every shot was taken.
- 1: the driver reported a failure.
- 2: setup failed, or there is no final driver report.
- 3: timeout; the game was killed.
- 4: another run holds the mutex, or StarMap/KSA is already running.

## What run-windowed.ps1 does around the game

- **Before launch** it syncs `manifest.toml` with every mod folder the game will find: the
  profile's `mods\` and the game's `Content\`. An unlisted folder opens a blocking "MOD FOUND"
  dialog (`ConfirmMods`) before the game loads. Unlisted folders are added disabled, missing ones
  are dropped, and `EarthStreamDriver` is enabled. The changes are printed and kept in `run.json`.
- **While it runs**, every `-StatusEverySec` (15 s) it prints the driver's step, the shots so far
  and the game's window titles. It warns once per kind when the run looks stuck:
  - no driver report after `-NoReportWarnSec` (120 s): the game has not loaded mods, so it is
    probably blocked by a dialog or still on a slow first boot;
  - mods loaded but no game frame yet;
  - `driver-result.json` not rewritten for `-StallWarnSec` (60 s), which means the frame loop
    stopped. The driver rewrites it at least every 10 s;
  - a native dialog window;
  - console lines about orphaned or new mods, restarts or fatal errors.
- **On timeout** it collects first: the driver report, game logs, window titles, an image of the
  game window and the console tail. Then it kills the StarMap process it started and that
  process's own children (for example the crash monitor), and nothing else. Children are matched
  by parent id and start time, so a reused process id cannot pull in a stranger.

## How the profile is selected

KSA always uses `Documents\My Games\Kitten Space Agency` (`KSA.Constants.DocumentsFolderPath`).
StarMap 0.5.4 patches that getter (`StarMap.Core.Patches.DocumentsPathOverride`). It returns the
argument after `-InstancePath` on the command line, or else the `STARMAP_INSTANCE_PATH` environment
variable. `run-windowed.ps1` sets the variable for the game process only.

## Scenarios

Scenarios are defined in `scenarios.json`, which must stay plain JSON because Windows PowerShell
reads it too:
- `smoke`: one 1500 m nadir shot of OLM-A, no time warp. The shortest first run.
- `starbase-checker`: OLM-A at 1500 m and 300 m nadir, plus 300 m and 30 m oblique.
- `starbase-descent`: 100 km down to 50 m, nadir.
- `gulf-overview`: Houston and the Gulf from 400 km and 50 km.

Pose altitudes are above the local ground by default (`"altitudeReference": "terrain"`).

The optional `sun` block warps time forward until the sun reaches that elevation at the site.
- **Targets.** They are 35 deg at Starbase and 30 deg at Houston. In December the sun peaks at
  about 41 deg and 37 deg there, so these targets are reachable.
- **`ifUnreachable`.** `"noon"` (the default) warps to local noon when the target never occurs on
  the game's date, or to local midnight for a target below the day's low. `"keep"` leaves the time
  alone.
- **Overshoot.** A warp that lands just past the target is accepted only if the elevation is within
  `overshootToleranceDeg` (2 deg). Otherwise the driver warps to the next day's crossing, up to
  `maxIterations` times.
- **What gets recorded.** The result's `sun` block holds the target, the measured elevation, the
  error, the day's range and the outcome: `reached`, `overshoot-accepted`, `fallback-noon`,
  `fallback-midnight`, `kept-time`, `not-converged`, `warp-timeout`, `impossible` or `no-sun`.
  A one-line summary also goes into the notes.

### On-demand imagery scenarios (`ondemand-starbase`, `ondemand-europe`, `ondemand-delete-cache`)

Design 10: Sentinel-2 (and aerials where published) fetched and baked as the camera needs them.
Deploy with the imagery on (`onDemand = true` is the default; it needs the network the first time,
after that the cache at `<dataRoot>\cache`):

```powershell
powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false
powershell -ExecutionPolicy Bypass -File scripts\run-windowed.ps1 -Scenario ondemand-starbase -TimeoutSec 1500
```

Pose keys for these runs:
- `waitOnDemandIdleSeconds`: after the settle frames, wait up to this long until the on-demand
  baking is idle (three idle answers in a row, 30 frames apart). The shot records
  `onDemandIdle` and `onDemandWaitSeconds`; a timeout is a note, not a failure.
- `earthStream`: a command run through the mod's driver hook (`OnDemandRuntime.DriverCommand`)
  before the camera moves: `delete:worldcover`, `delete:aerials`, `delete:all` (the window's
  delete buttons' code path), `offline:true|false`. The answer goes into `earthStreamCommand`.
- Scenario key `logOnDemand`: record the on-demand status line (the window's counters) with every
  shot (`onDemandStatus`, also in the driver log).

Give these runs a long `-TimeoutSec` the first time: every pose may wait for bakes.

### Flight scenarios (`prefetch-drop`, `prefetch-drop-control`, `prefetch-entry-chase`)

The test profile boots into an empty Sandbox with no vehicle, so the flight makes its own. These
are the steps, and each one is logged:
1. **Spawn.** The optional `flight.spawn` block sets this up:
   `{ "when": "ifNone" | "always" | "never", "vehicles": [...], "timeoutSeconds": 20 }`.
   - The default is `ifNone` with `["Gemini7:capsule", "Gemini7", "Rocket"]`. The three prefetch
     scenarios use `always`, so the gate and the control fly the same vehicle.
   - A candidate is a vehicle save name. The driver looks first in the stock
     `Content\Core\defaultvehicles`, then in the profile's `Vehicles` folder.
   - `:capsule` keeps the root part, plus only those of its children whose subtree has 8 parts or
     fewer. On the stock Gemini7 that gives five parts: the capsule, the IVA, the nose tank, the
     parachute bay and the docking port. The service module and launcher (157 parts) are dropped.
   - The vehicle is built the way the launch menu builds one: the save's part tree,
     `GetInitialKinematicStateForLocation` for the attitude, then `InputEvents.CreateVehicleData`.
     It is created directly at the flight's start state, and gets the id `EarthStreamDrop`.
   - The step passes once that id has been the controlled vehicle for 10 frames. Otherwise the
     next candidate is tried. `flight.spawn.attempts` records each try: what was built, the part
     count, the mass, and the outcome (`refused`, `timeout`, `lost-control` or `controlled`).
2. **Launch.** The existing teleport through `TeleportInputBuffer`. After the hold, the driver
   checks the altitude against the start, with a tolerance of max(1 km, 5 %). If it is outside
   that, the teleport is queued again, up to 3 times. The result is in `flight.launch`.
3. **Fly.** Every 5 s the log gets two lines:
   - position, AGL, speed, vertical speed and acceleration;
   - the predictor's status (read by reflection from the EarthStream mod) and a digest of its
     telemetry file.

   The driver tails `logs\EarthStream-telemetry-*.jsonl` (written with `predictTelemetry=true`).
   It logs the first record of each kind, accelerometer verdict changes (capped at 40), plan
   outcome changes and the mod's impact record. At the end, `flight.predictor` holds the counts,
   the first and last plan, and the last plan's miss distance from where the vehicle came down. A
   vehicle lost more than 1 km above the ground is noted, which is a sign it was destroyed in flight.

The driver mod (`src\EarthStream.Driver`) is idle unless `EARTHSTREAM_SCENARIO` is set. It logs
every step to the game log, prefixed `[EarthStream.Driver]` with the wall-clock time and the
seconds since load. A step that waits more than 10 s logs a heartbeat with the game's state: load
state, open popups, camera altitude, controlled vehicle, sim time, pause and warp. Pass `-KeepOpen`
to leave the game running after the last shot.

### Hero shots (`scenarios-hero.json`)

Pictures for the repository's pages, at the window's size (1080p): Miami, London, Houston and NASA's Johnson Space Center, the
Grand Canyon (morning and afternoon light), Cape Canaveral from 40 to 70 km and Boca Chica from 12 to 30 km. One scenario, and one
game start, for each place and light. `hero-shots.ps1` deploys to the test profile, runs them all and collects the pictures in
`D:\KSAData\screens\<time>-hero-shots\`.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\hero-shots.ps1 -List                          # what there is; starts nothing
powershell -ExecutionPolicy Bypass -File scripts\hero-shots.ps1
powershell -ExecutionPolicy Bypass -File scripts\hero-shots.ps1 -SkipDeploy -Only hero-cape     # take one place again
```

## Offline self-test

```powershell
powershell -ExecutionPolicy Bypass -File scripts\selftest.ps1
```

This checks the profile guard (including a junction and an 8.3 name into a protected scratch
folder), the junction refusal in deploys, the manifest sync, the process-tree kill and the live
console capture. It runs in a scratch folder under `%TEMP%` and never starts the game.

# Prefetch client (out of game)

`tools/EarthStream.Prefetch` fills the on-demand cache before you fly: it lists the pages of an area or a route and bakes them
through the scheduler's external lane into the same cache the game reads. No game is launched. Only one process may use a cache
folder: with the game (or another prefetch run) holding it, the tool exits with code 2 and a message, and the game started
second turns on-demand imagery off for that session (it logs "cache folder in use"; local and stock imagery stay).
`status` and `--dry-run` only read and work either way.

```powershell
& dotnet run --project tools\EarthStream.Prefetch -- area --lat 25.99 --lon -97.15 --radius-km 50 --max-level 12 --dry-run
& dotnet run --project tools\EarthStream.Prefetch -- area --lat 25.99 --lon -97.15 --radius-km 50 --max-level 12 --layers s2,aerial
& dotnet run --project tools\EarthStream.Prefetch -- route --points "46.2,6.1;47.4,8.5;48.1,11.6" --corridor-km 5 --max-level 11
& dotnet run --project tools\EarthStream.Prefetch -- status
& dotnet run --project tools\EarthStream.Prefetch -- delete --group aerials      # worldcover | aerials | all
```

- Cache folder: `--cache-root <dir>`, else `cacheRoot` from `--mod-toml <file>` (empty = `<dataRoot>\cache`), else `D:\KSAData\cache`.
  `--mod-toml` also supplies `cacheMaxGB`, `blockCacheMaxGB`, `fetchConcurrency` and `bakeThreads`; `--cache-max-gb` and `--threads` override them.
- Layers: `s2` (Sentinel-2, L5..L12, the default) and `aerial` (NOAA/NAIP, L11..L18, up to L16 unless `--max-level` is given). `--min-level` defaults to 5.
- Order: coarse level first, nearest the centre (or earliest along the route) first within a level. Pages already cached are skipped.
- `--dry-run` prints pages per level, pages already cached, and estimated MB fetched and MB on disk (measured per-level figures; aerial figures are guesses), and warns if the request would not fit the page cap.
- A progress line every 5 s: pages done/total, MB fetched, pages per second, ETA. Ctrl+C stops cleanly (running bakes are cancelled, no half-written pages); the same command resumes.
- The run stops at the cache cap (exit 3) rather than evicting what it just baked, and stops if 24 pages in a row fail after retries (exit 4: network down).
- Exit codes: 0 done, 1 bad command line, 2 cache in use, 3 cache cap reached, 4 some pages failed, 130 stopped.

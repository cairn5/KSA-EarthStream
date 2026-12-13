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

# Imagery runs: the worktree's mod.toml ships safeMode = true; switch it off in the deployed copy only,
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

The driver mod (`src\EarthStream.Driver`) is idle unless `EARTHSTREAM_SCENARIO` is set. It logs
every step to the game log, prefixed `[EarthStream.Driver]` with the wall-clock time and the
seconds since load. A step that waits more than 10 s logs a heartbeat with the game's state: load
state, open popups, camera altitude, controlled vehicle, sim time, pause and warp. Pass `-KeepOpen`
to leave the game running after the last shot.

## Offline self-test

```powershell
powershell -ExecutionPolicy Bypass -File scripts\selftest.ps1
```

This checks the profile guard (including a junction and an 8.3 name into a protected scratch
folder), the junction refusal in deploys, the manifest sync, the process-tree kill and the live
console capture. It runs in a scratch folder under `%TEMP%` and never starts the game.

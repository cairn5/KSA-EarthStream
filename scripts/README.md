# Windowed test loop

Scripted, windowed KSA runs against a dedicated test profile. The Documents profile
(`Documents\My Games\Kitten Space Agency`) is never touched: every script refuses paths under
Documents or the game install.

Each game run needs Oliver's go-ahead. A run takes about 35 s to boot plus the scenario time, and
the first boot of a new profile is slower because it rebuilds the pipeline cache.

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
powershell -ExecutionPolicy Bypass -File scripts\run-windowed.ps1 -Scenario starbase-checker
```

Each run writes to `D:\KSAData\screens\<yyyyMMdd-HHmmss>-<scenario>\`:

| File | Contents |
|---|---|
| `NN-<pose>.png` | One screenshot per pose |
| `driver-result.json` | Status and, per shot: altitude, terrain height, sun elevation, camera offset; plus notes and the driver log |
| `starmap.log` | StarMap console output |
| `logs\` | Game logs written during the run |
| `unclaimed\` | Screenshots the driver did not claim |
| `run.json` | Summary written by `run-windowed.ps1` |

Exit codes:
- 0: every shot was taken.
- 1: the driver reported a failure.
- 2: setup failed, or there is no driver report.
- 3: timeout; the game was killed. The kill only targets the process the script started.
- 4: another run holds the mutex, or StarMap/KSA is already running.

## How the profile is selected

KSA always uses `Documents\My Games\Kitten Space Agency` (`KSA.Constants.DocumentsFolderPath`).
StarMap 0.5.4 patches that getter (`StarMap.Core.Patches.DocumentsPathOverride`). It returns the
argument after `-InstancePath` on the command line, or else the `STARMAP_INSTANCE_PATH` environment
variable. `run-windowed.ps1` sets the variable for the game process only.

Every folder under `mods\` must be listed in `manifest.toml`. An unlisted folder is flagged as new,
and that makes KSA (`ConfirmMods`) and StarMap (`ConfirmRestart`) stop at a modal dialog. The
scripts keep the manifest in sync.

## Scenarios

Scenarios are defined in `scenarios.json`, which must stay plain JSON because Windows PowerShell
reads it too:
- `starbase-checker`: OLM-A at 1500 m and 300 m nadir, plus 300 m and 30 m oblique.
- `starbase-descent`: 100 km down to 50 m, nadir.
- `gulf-overview`: Houston and the Gulf from 400 km and 50 km.

Pose altitudes are above the local ground by default (`"altitudeReference": "terrain"`).

The optional `sun` block warps time forward until the sun reaches that elevation at the site. If the
target cannot be reached on that date, the warp goes to local noon (or midnight) and a note is
recorded. For example, 45 deg is not reachable at Starbase in December.

The driver mod (`src\EarthStream.Driver`) is idle unless `EARTHSTREAM_SCENARIO` is set. Pass
`-KeepOpen` to leave the game running after the last shot.

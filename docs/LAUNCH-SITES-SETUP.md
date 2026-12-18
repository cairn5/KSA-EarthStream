# Bake and package LC-39A and Starbase

Run PowerShell from the repository root. Players only need the release zip. Authors need Python 3.13 x64, the .NET 10 SDK, the game installation described in the [README](../README.md), and an NVIDIA GPU for generation. Allow about 27 GiB for the models plus space for surveys, output and temporary files. The reference GPU has 8 GiB of memory.

## Install the two environments

Choose a writable data directory outside the game. Keep EARTHSTREAM_DATA set in every authoring shell. The model environment uses the CUDA 12.8 PyTorch wheel. FLUX loads its own Diffusers version from klein-lib.

~~~powershell
$data = $env:EARTHSTREAM_DATA = Join-Path $HOME 'EarthStreamData'
$root = "$data/work/sites-next"
$tool = 'tools/buildings/sitegen'
$geo = "$data/venv/Scripts/python.exe"
$gen = "$data/sitegen/venv/Scripts/python.exe"
New-Item -ItemType Directory -Force "$data/sitegen/tmp","$root/sitegen/lc39a","$root/sitegen/starbase"
$env:TMP = $env:TEMP = "$data/sitegen/tmp"
py -3.13 -m venv "$data/venv"
py -3.13 -m venv "$data/sitegen/venv"
& $geo -m pip install -r tools/buildings/requirements.txt
& $gen -m pip install --extra-index-url https://download.pytorch.org/whl/cu128 -r "$tool/requirements.txt"
& $gen -m pip install --target "$data/sitegen/klein-lib" --no-deps diffusers==0.37.1
& $gen "$tool/fetch_models.py" --root "$data/sitegen"
~~~

Check each command succeeds. The fetcher verifies the pinned hashes. Keep model weights out of the mod and review model licences before distribution.

## Gather the inputs

The repository contains the site definitions, not the survey archive. For a repeat bake, copy the authoring inputs with their original relative paths. For new data follow the [survey guide](skills/earthstream-launch-sites/references/new-site.md) and [building pipeline](../tools/buildings/README.md).

- Save the OpenStreetMap API map.json bounding-box response for each site under $root/sitegen/<site>/map.json. Include all referenced ways and check IDs against the site JSON. Keep OSM attribution. Never query overpass-api.de or rockyweb.usgs.gov.
- Use NAIP from Microsoft Planetary Computer, NOAA aerials and public USGS lidar from usgs-lidar-public. Keep Google imagery out of the mod. Supply the DEM and EPT paths listed under lidar in each site JSON under $root. The plants tool can fetch missing EPT blocks.
- Restore the building inputs under $data/raw, including osm, lc39a, elevation and imagery, and the fitted $data/buildings/starbase_lod2. Stage the raw tree under $root/raw as well, or use a directory junction to the same authoring inputs. Keep generated output away from live site folders.
- Supply $data/pyramid_h1/starbase_heights for the levelling step. For each site supply streamed.png beside map.json or add --pages <test-profile-cache> to facility.py on the first pass. Fly over the site first to populate its aerial pages, then close the game. Use a separate test cache.

## Bake in staging

Run each command in order and stop on errors. Inspect the pbr-<seed>/blend.png result before packing. Both tiled passes depend on their matching one-metre pass.

~~~powershell
foreach ($site in 'lc39a','starbase') {
    if ($site -eq 'starbase') { & $geo "$tool/level.py" $site --root $root --source $data }
    & $geo "$tool/facility.py" $site --root $root
    & $geo "$tool/lights.py" $site --root $root
    foreach ($pass in 'facility','relief') {
        & $gen "$tool/generate.py" $pass $site --root $root
        & $gen "$tool/generate.py" $pass $site --root $root --tiles 3
    }
    & $geo "$tool/materials.py" $site --root $root
    & $geo "$tool/plants.py" $site --root $root
    & $geo "$tool/pack.py" $site --root $root
    $set = if ($site -eq 'lc39a') { 'lc39a' } else { 'starbase_merged2' }
    & $geo tools/buildings/merge_buildings.py --site $site --out "$root/buildings/$set"
    & $geo tools/buildings/prepare_site.py $set --root $root --raw "$data/raw"
}
~~~

Rebuild Starbase when exclusions change. The prepared folder must match the new manifest hash. Verify that Starbase leaves both launch towers to the vehicle. Check the LC-39A mound and both plate edges. The optional waterTowers list in the site JSON supplies lat, lon, heightM and widthM. LC-39A uses OpenStreetMap node 6961284134 and the existing landmark renderer's 24 m fallback tank width. Run lights.py again after changing the list.

## Test and install

~~~powershell
$env:EARTHSTREAM_DATA = $root
& $geo -m pytest -q tools/buildings/sitegen tools/buildings/tests
$env:EARTHSTREAM_DATA = $data
./tools/release/pack_release.ps1 -Build -DataRoot $root -OutDir "$data/release"
~~~

Check the zip against its .sha256 file. Extract into a fresh test profile's mods folder. The expected paths are mods/EarthStream/Sites/sitegen/<site>/{site.esmat,plants.esmk,pads.json} and mods/EarthStream/Sites/buildings/<set>. A fresh profile shares the Windows user cache by default. For isolated tests, create mod.local.toml with an [EarthStream] table and cacheRoot = "cache" in the new mod folder. Before copying any cached pages, test each site with an empty cache and no network. Check the concrete ground, masts, LC-39A tower, Starbase cars and fences. Check that the UI starts hidden and Ctrl+Shift+E opens it. Confirm the isolated cache appears beside the mod and check for any cache errors in the window. With network access, verify the surrounding imagery streams in. Check a second launch with the same test cache. Compare bake recipe numbers with the previous build before reusing an existing cache. Keep the main profile untouched unless its owner approves installation.

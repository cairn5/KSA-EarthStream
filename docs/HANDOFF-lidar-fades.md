# Handoff: US lidar ground, the mesh flicker, and fades

Written 16 Dec 2026. Covers commits `7d37ac5` and `09984a3` on `feature/streaming-engine`. The whole project: `docs/HANDOFF.md`. Background: `docs/HANDOFF-step3.md`, and `docs/research/10-ondemand-baker-design.md` (sections 10.8 and 10.9).

## What is new

| Piece | Where | In short |
|---|---|---|
| Lidar file list | `Usgs3dep.cs` (`LidarTiles`), `lidar_tiles.txt.gz`, made by `tools/baker/lidar_catalogue.py` | All 128,306 USGS 1 m files ship with the mod. The National Map's lookup answered 3 of 9 calls. Newest survey first; older ones fill what it leaves open. |
| Lidar on by default | `onDemandHeights3dep` in `mod.toml` | Levels L11 to L15 over the 30 m ground, under the hand-baked heights. |
| Buildings and plants wait for the ground | `OnDemandHeights.Settled`, `CityRuntime`, `VegetationRuntime` | Held until the L13 ground has come, 15 s at most. |
| Launch pads | `PadGround.cs` | The game's own pads stand on level ground, blended back to the real ground over 60 m, in GLO-30 and lidar alike: Vandenberg LC-4 152.5 m, Baikonur Site 1 107 m, Kourou ELA-4 8 m, Mahia LC-1A 92.5 m. LC-39A keeps its survey and Starbase its baked ground. At a pad it does not know, no lidar. |
| Partial redraw of ground windows | `ClipmapComposer`, `ClipmapWindows.Touches`, `HeightRuntime.PagesChanged` | New pages redraw only what they touch: 18.0 s of composer time against 37.5 s on the same flight. |
| Mesh flicker | `MeshHold.cs`, `MeshHoldPatch.cs` | See below. |
| Fades | `PartGlowPatch`, `ClutterFadePatch`, `FadeSlots`, `BuildingShadowPatch` and `BuildingShadowHook` | See below. |

## When lidar is used

Per level, pages are wanted while a level's texel is at least the camera's height / 2000: 1.6 m ground below about 3 km, 3 m below 6.5 km, 6.5 m below 13 km, and so on (`UpdateWants`). Only round the camera's ground point, craft with a physics bubble and the predicted impact. At the lidar's edge it blends into the 30 m ground over 250 m.

Ground within 2 km of a craft at rest or below 1 km never changes. A craft that spawns before its lidar has come keeps the 30 m ground until it leaves.

## The flicker

The game draws the whole planet with one mesh and picks it by the camera's height over the ground straight below, with hard limits (250 m, 1 km, 12 km, 22 km, ...). Crossing a canyon rim swapped the mesh and back. `MeshHold` takes a finer mesh at once and leaves it only at twice its limit, at most 2 km beyond it. Same two camera runs: 10 swaps before, 2 after.

The 2 km cap matters: the 250 m mesh is the 1 km mesh plus two inner rings, but higher up a finer mesh is coarser at the horizon.

The partial redraw was first meant as the flicker fix. It was not the cause; it stayed because it halves the work.

## The fades

- **Buildings:** state bits 14 to 19 say how much is missing; both part shaders drop pixels by an 8 x 8 pattern. If the shader splice fails, buildings rise as before.
- **Building shadows:** the game's shadow pipeline has no fragment shader. While it builds that pipeline, the hook gives it our vertex shader and a small fragment shader. If that fails, shadows come at once. Lamp shadows are not changed.
- **Plants:** `CullInstances.comp` treats an empty place as "nothing here", so a plant put there takes the game's own fade, in 0.8 s.
- **Plant shadows:** each comes at its own moment of the fade.
- **`FadeSlots` is required for the plant fade.** The game deals out the fade table anew at each regeneration (every few seconds while ground arrives), and then whole woods faded in again. Measured: 179,118 cells changed place without it, 0 of 151,676 with it. If it cannot be installed, the plant fade stays off. Do not enable one without the other.

## Checked

- 220 Bake, 212 Core, 74 Predict and 119 Driver tests, ShaderCheck, 232 Python tests.
- Last flight, the canyon runs: 14.1 and 13.8 ms typical frame, 16.8 and 15.7 ms at the worst 1 %, one frame over the hitch limit in each.
- Tiles made by the partial redraw were compared with tiles made from nothing about 200 times in each of two flights: no difference.
- Frozen half-way, buildings, trees and their shadows were seen half there in screenshots.

## Not checked

- Fades at night, in the docking cameras or other extra views, and with part deformation on (compiled, not flown).
- A long flight, a landing on lidar ground, and old saves over lidar ground.
- A first visit with nothing cached, beyond short flights: only one or two lidar pages arrived during a 25 s run.
- Lidar away from Florida, Boca Chica, the Grand Canyon, Boulder and Vandenberg.

## Open

1. **Far-north ground fix: merged on 16 Dec.** Coarse pages north of about 49 N bake now. 164 pages that worked before came out identical, so no cache is thrown away. Flown over Norway and Svalbard (scenario `far-north`): no height page failed. Coarse pages up there are slow to make on a first visit, about 60 in four minutes.
2. **Ground detail still changes in one step.** A blend in our height shader is possible, but physics reads the finest page at once, so the ground seen and the ground hit would differ while it runs.
3. **Plants that leave range still vanish at once.** Buildings fade out too, since `docs/research/14-sources-and-building-range.md`.
4. **Lidar at a spawn.** It has to be there before the craft is. Nothing loads it ahead yet.
5. **LC-39A's pad** is the game's disc on top of the real mound.
6. **Canyon walls look smeared close up.** Aerial photos are taken from above; the lidar makes the walls steeper, so it shows more.

## Testing

`scripts/scenarios-lidar.json` has `lidar` (Florida, Boca Chica), `lidar-canyon` (stills: canyon, Boulder, Vandenberg), `lidar-canyon-run` (two camera runs over the rims) and `far-north` (dark from Tromso up in December). The sun is set for the first place of each.

```powershell
.\scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false
.\scripts\run-windowed.ps1 -Scenario lidar-canyon-run -ScenarioFile .\scripts\scenarios-lidar.json -TimeoutSec 400
```

- **Never test on `D:\KSAData\cache`.** It is Oliver's. `deploy-test.ps1` now sets `cache_test`, but check the log line "attached to the page cache". About ten flights on 16 Dec ran on the real one by mistake; they added pages, and no loss was found.
- **Read shaders and meshes from `C:\Program Files\Ahwoo\Games\Kitten Space Agency`.** `C:\Program Files\Kitten Space Agency` is an older copy with different files.
- **Compare like with like.** Two runs from caches in different states gave a false result here. Copy the same pages in before each run.
- Put this kind of fault to the test with a count in the log, not a screenshot: the wood that faded again was caught by luck.
- Main-profile installs need Oliver's yes each time. Test-profile flights do not.

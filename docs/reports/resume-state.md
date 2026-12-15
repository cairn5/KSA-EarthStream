# Resume state (2026-12-12 night)

If a usage limit stops any of these, resume with `Workflow({scriptPath, resumeFromRunId})`. Finished agents replay from cache; only unfinished ones run again.

Workflow scripts are under `C:\Users\Oliver\.claude\projects\C--Users-Oliver-Code-VAi\13a00606-370a-46d2-865f-ec566d72c957\workflows\scripts\`.

| Workflow | Run ID | Script | Owns |
|---|---|---|---|
| Overnight build (7 components, integrate, game test, report) | wf_9716320c-e8c | earthstream-overnight-build-wf_9716320c-e8c.js | src\, tests\, tools\{ShaderCheck,baker,viewer,buildings}\, scripts\, mod\ |
| Point-cloud viewer (EPT source) | wf_de7c6043-e0d | earthstream-pointcloud-viewer-wf_c897030f-f1f.js | tools\pointcloud\ |
| Lidar LoD2 roofs | wf_e45b2a8a-4dc | earthstream-lidar-roofs-wf_e45b2a8a-4dc.js | tools\roofs\ |

## Background downloads

The fetcher is `tools\data\fetch_phase1.py` (it resumes .part files; re-run the same command):

```
D:\KSAData\venv\Scripts\python.exe -u tools\data\fetch_phase1.py --only noaa,naip,dem1m,copdem,gibs,msh,landsat
```

It logs to `D:\KSAData\raw\fetch_phase1.log` and records status per file in `D:\KSAData\raw\manifest_phase1.json`.

## After all three workflows finish

1. Commit the worktree (no agent commits).
2. Merge `tools\roofs` LoD2 output into the `tools\buildings` generator (roofs replace LoD1 prisms per building).
3. Send Oliver: point-cloud viewer link and screenshots, roof previews, game-test screenshots, and the morning report at `docs\reports\2026-12-13-overnight.md`.

## Approvals

- The windowed game runs and deploys into `C:\Users\Oliver\KSA-TexProfile` were approved for the night of 2026-12-12 only.
- From then on, ask again before each run or deploy (CLAUDE.md).
- Never use the Documents profile.

## Do not use

- overpass-api.de: this IP is permanently banned.
- rockyweb.usgs.gov: returned 429; use the AWS EPT bucket instead.

## Status 2026-12-13 02:11
- Committed: bab819d (overnight v0), 6c91e70 (roofs), 7bc6cc1 (pre-launch hardening; review pass, full offline gate green).
- In-game tests NOT run: another session's run-matrix.ps1 (profiles 1+2) keeps StarMap busy. Idle watcher task b5kk6p2os fires after 5 min idle (5 h max).
- When idle and still night of 12->13 Dec: new-test-profile.ps1 -Mods .\driver-mod; deploy-test.ps1; run smoke (safeMode=true, checker), then starbase-checker; then set safeMode=false in the DEPLOYED mod.toml for starbase-descent and gulf-overview.
- After dawn: ask Oliver before any run/deploy.

## In-game runs 2026-12-13 03:56-03:59 (test profile, overnight approval)
- smoke: exit 0. Planet.frag splice active in game; checker drawn at Starbase.
- starbase-checker (safe mode): exit 0, 4/4 shots; checker locked to ground 1500 m -> 30 m (M1 gate). Stock tree clutter hides much of the ground.
- starbase-descent (safeMode=false set in the DEPLOYED mod.toml only): exit 0, 6/6 shots, D:\KSAData\screens\20261213-035845-starbase-descent\sheet.jpg. Not yet reviewed in detail.
- NOT run: gulf-overview. Usage limit hit. Any further run/deploy needs Oliver's fresh yes.

## 2026-12-13 day: integration
- Oliver, in chat: "Approved for all of today. Work autonomously on the integration. You may run the game". Interpreted as: windowed runs + deploys into C:\Users\Oliver\KSA-TexProfile only, today only. Documents profile untouched.
- gulf-overview ran 05:12, exit 0 (D:\KSAData\screens\20261213-051202-gulf-overview).
- Integration workflow wf_96c5d2c0-816 (script earthstream-integration-day1-wf_96c5d2c0-816.js): research (blend, clutter, buildings, predict) -> sequential game-tested builds that commit "M-<key>:" -> reviews -> final fixes, regression, docs/reports/2026-12-13-integration.md.
- Defaults taken autonomously: pool stays 1024 pages (344 MiB); no L0..L4 bake for now (stock colour map shows where no imagery); datum A kept.

## M-clutter (build task "clutter", research 05)
- Masks baked into both pyramids (`clutter_L14.esmk` for NOAA and NAIP, `clutter_L7.esmk` for Landsat). Previews: D:\KSAData\previews\clutter.
- Mod: the placement shaders get a spliced kill test (ClutterPatch), the masks go to the GPU (ClutterGpu), and the handle and policy ride in EcotypeData padding. Config: `clutterMask` and `clutter<Ecotype>`. Window: on/off and per-ecotype cap. Fail-soft restores stock.
- Offline gate green, including ShaderCheck: 6 compute variants compile through the game's shaderc, and the reflection checks pass.
- Game runs NOT done. The subagent got the run approval only through workflow-computed text, so it held the runs and the deploy for Oliver's direct yes. To do:
  1. `deploy-test.ps1 -ModDir .\mod -SafeMode false`
  2. `run-windowed.ps1` with starbase-checker, starbase-descent and gulf-overview, ~5-7 min each.

## Integration final stage (2026-12-13, after 08:10)
- Commits on feature/streaming-engine (local, not pushed): c61b6c5 M-blend, 0689c13 M-clutter (also holds research 06/07 docs by mistake), 6e16043 M-buildings, 378ac30 M-predict, 517a5ad M-fixes, then the report commit.
- Report: docs\reports\2026-12-13-integration.md (before/after, ranked still-wrong, decisions, run plan).
- M-fixes: per-layer clutter strength (Landsat 0.4 in tools\clutter\config\clutter.toml -> clutter.json; mod.toml `clutterLayerStrength` overrides), Landsat re-baked in both pyramids; deploy-test -SafeMode lower-cases its value; buildings ship OFF (`-Set buildings=true` for starbase-buildings); predictor/clutter/shader minors; ODbL credit in sea_polygons.json. Offline gate green: build 0/0, Core 121, Driver 90, Predict 74, ShaderCheck all passed, pytest baker 50 / clutter 11 / prefetch_report 8.
- **Still NO in-game run or deploy of any of today's milestones.** Every stage, including the final one, held them: the approval reached the subagents only as workflow-computed text, and CLAUDE.md asks for Oliver's direct yes. The test profile still has the 03:56 DLLs. Newest screens: 05:12.
- Next: Oliver's direct yes -> run plan in the integration report (deploy safe -> smoke, starbase-checker; deploy -SafeMode false -Set pyramid=D:\KSAData\pyramid_blend -> starbase-descent, gulf-overview, clutter A/B, starbase-buildings with buildings=true, prefetch-drop + control, face-edge; ~50-60 min). If the multi-face shader regresses the 05:15 imagery, the last known-good state is 079d803.
- Shipped mod.toml still points at <dataRoot>\pyramid (old bake); switch to pyramid_blend only after the in-game pass.

## 2026-12-13 late morning: every milestone run in game (main session ran them)
- Test profile only (C:\Users\Oliver\KSA-TexProfile), windowed, under today's approval. From tomorrow ask before every run/deploy again.
- Commits: 57bac72 round 2 (M7b atlas, driver spawn, tone fix, Landsat clutter window), f66cfd2 clutter policies (Tree/SmallTree lo 0.62, Shrub [0.30,0.90,0.50]), 8758223 entry-chase start lon -95.15, then the round-3 commit (pyramid_blend3, shipped defaults).
- In game: blending, tone, clutter, buildings with materials, prefetch (drop + entry chase, all landing pages resident by T-60) and face edge all pass. See docs/reports/2026-12-13-integration.md table.
- Shipped mod.toml: pyramid = D:\KSAData\pyramid_blend3, buildings = true. ShaderCheck self-test updated to match.
- Open: olive field east of the beach below 1500 m (datum B); predictor ellipse too tight in the high-q phase (79 % containment); Mega Bay wall moire; Raptor Nest roof; Starfactory roof; L0..L4 bake; Oliver's decisions (datum B timing, CDSE/Earthdata accounts, AFC API PR, GEE author message).

## 13 Dec afternoon: tank farm, ground override, main-profile deploy

- Pad A tank farm restored: `make_exclusions.py --tank-farm off` (KSAStarship has no tank farm; D8 assumed it did). New set `D:\KSAData\buildings\starbase_merged2`: 557 buildings (410 LoD1, 147 LoD2). The old `starbase_merged` (501) is left in place. Tools, tests and mod.toml default to `starbase_merged2`.
- Ground override (`src/EarthStream/Buildings/GroundOverride.cs`, key `hideGroundObjects`): KSAStarship's slab pieces at Starbase OLM A are not drawn; collider, 0.3 m pad height and floodlight masts stay. Oliver's direction: ground belongs to EarthStream; KSAStarship drops its pad later.
- Checked in game 16:26 (`starbase-pad` scenario, test profile with a copy of KSAStarship, now disabled there): slab gone, masts stay, tanks drawn. KSAStarship logs "Aero" tag errors there only because KSAero is not in the test profile.
- Main profile (`Documents\My Games\Kitten Space Agency\mods\EarthStream`) deployed twice on Oliver's yes: 15:52 and 16:28 (this build, safeMode false). Manifest backup `manifest.toml.bak-before-earthstream-20261213`.
- Direction agreed, not built: fuse all sources per area with coarser levels as fallback; stream heights into the stock mesh (idea 2) for Starbase with the water fix; every stock launch site gets the Starbase treatment; no LOD privilege for Starbase.

## 13 Dec evening: heights and water (design 09), M0 build in flight

- Design: `docs/research/09-heights-water-design.md` (written by workflow `wf_51ef7d62-33f`, reviewed; one blocker and about 20 lesser findings being folded in by the build workflow's first agent).
- Build workflow (M0, offline only): run id `wf_b5778f15-ab1`, task `wppd965jr`. Order: revise-design, then build:core + build:shaders + build:baker in parallel, then build:runtime, then three reviewers, then fix-and-gate.
- Script: `C:\Users\Oliver\.claude\projects\C--Users-Oliver-Code-VAi\13a00606-370a-46d2-865f-ec566d72c957\workflows\scripts\earthstream-heights-m0-build-wf_b5778f15-ab1.js`. Journal (one result line per finished agent) is in `...\subagents\workflows\wf_b5778f15-ab1\journal.jsonl`.
- To resume after a stop: `Workflow({scriptPath: <script>, resumeFromRunId: "wf_b5778f15-ab1"})`. Finished agents come back from cache; the agent that was cut off runs again from its start and will find its own half-written files in the worktree. Before resuming, add a line to that agent's prompt only (not to COMMON, which would void the cache): "an earlier attempt was cut off; inspect the files your package owns and continue from them".
- Nothing from this build is committed. The agents were told not to commit; the lead commits after the gate.
- Usage watch (Oliver, 13 Dec): a session cron checks plan usage every 10 minutes and stops the workflow when either weekly figure reaches 94% (so it lands at or under 95%). At 21:45: 5-hour 92%, weekly all models 85%, weekly Fable 41%.
- NOAA CUDEM sea-bed tiles downloaded with Oliver's yes: `D:\KSAData\raw\elevation\noaa_cudem\ncei19_n26X00_w097X25_2020v1.tif` (102,968,780 bytes) and `ncei19_n26X25_w097X25_2020v1.tif` (112,315,125 bytes). Not yet opened or used; the M0 bake uses synthetic depths.

## 14 Dec 01:20: lean relaunch, world download

- Oliver: keep usage to a minimum. The M0 build was stopped (task `wppd965jr`) and relaunched from the same run id `wf_b5778f15-ab1` as task `w61orwlw4`, in a cheaper form: design revision reused from cache; Core on Opus, shaders on Opus, baker on Sonnet, runtime on the session model, then ONE review-fix-gate agent on Opus (was three reviewers plus a fixer). The previous script is kept beside the new one as `.js.bak`.
- Usage at relaunch: 5-hour 11%, weekly all models 88%, weekly Fable 46%. The usage watch (session cron, every 15 minutes) stops the workflow at 94% weekly.
- World base imagery (Oliver's yes, up to 100 GB): `tools/data/fetch_world_s2.py` is downloading the Sentinel-2 L2A 120 m Mosaic (AWS open data, CC-BY 4.0), 647 tiles, 83.2 GB transfer, stored lossless as 3-band uint16 in `D:\KSAData\raw\global\s2_mosaic120_2020\` (about 60 GB expected). Northern tiles from 2020-07-12, southern from 2020-01-11. Log: `fetch.log` there. Re-running the script resumes. It stops itself if D: drops under 25 GB free.
- Why not the OpenLandMap Landsat used for the Gulf: its 30 m tiles have no overviews, so the world would be about 700 GB.
- Not done: nothing bakes the world yet. The baker has only ever produced face 3, and a world bake at L9 (about 104 m) is about 65 GB of pages on today's format, which does not fit beside the source; L8 (about 207 m, about 16 GB) does.
- Game runs: the 13 Dec "approved for today" no longer applies. Ask before every run and deploy.

## 14 Dec 03:26: build stopped by the usage watch at 94% weekly

- Usage at the stop: weekly all models 94%, weekly Fable 53%, 5-hour 54%. Weekly resets Fri 18 Dec 18:00. The watch cron is deleted.
- Finished (results in the journal, files uncommitted in the worktree, 45 changed or new paths): design revision; A Core (`src/EarthStream.Core/Heights/`, tests); C Shaders (two GLSL libraries, splice builders, `HeightSelfTest`); D Baker (`D:\KSAData\pyramid_h1\starbase_heights`, L5..L15, 4497 pages, 235 MB, synthetic depths; imagery rebake also ran); B Mod runtime (`src/EarthStream/Heights/`, all hooks behind `heights = false`). B reported the whole offline gate green with 0 build warnings. I have not re-run the gate myself.
- Cut off: `review-fix-gate` (the single reviewer and fixer). It may have left edits in the worktree: check `git status` and `git diff` before trusting anything it touched.
- Resume: `Workflow({scriptPath: <the m0-build script>, resumeFromRunId: "wf_b5778f15-ab1"})` reruns only the review agent.
- Still to do after that: commit; CUDEM depths rebake (tiles are on disk); M1 in-game check (ask Oliver first).
- World download still running (task `bqq2jm84g`): 205 of 647 tiles, 23.7 of 83.2 GB at 03:25, 3.2 MB/s.

## 14 Dec 08:35: M0 committed, M1 run in game

- Commit `472d0ee`: heights and water M0. Gate re-run by the lead: build 0 warnings, Core 150/150, pytest 206, ShaderCheck all passed. The cut-off review agent had made no repo edits.
- Test profile deployed 08:31 with `heights=true heightsDebugMarkers=true heightsOceanMask=false` (Oliver's yes for this deploy and the two M1 runs).
- `heights-pad` (screens `20261214-083129-heights-pad`): armed, slot 12, all five splices ok; CPU terrain at OLM-A 2.69 m; real beach, surf, dunes, South Bay water; buildings on the real ground. Open: from 5 km the Gulf reads as pale sand with dark ripples and a teal square where the aerial's sea ends (transparent shallow water over the sea-bed fill; M2 subject). The stock pad disc shows at OLM-A because KSAStarship is off in the test profile (M3).
- `heights-drop` (screens `20261214-083313-heights-drop`): the capsule fell from 100 m (the driver's lowest start) past the old 65 m plateau level and was destroyed at the real ground about 4.5 s after release, as free fall predicts. Not shown: a craft resting on the ground, Situation Landed not Sailing. Needs a softer landing (lower spawn or a parachute craft).
- In flight: a Sonnet agent is adding NOAA CUDEM depths to the baker, baking into `D:\KSAData\work\pyramid_h1_cudem` (not into `pyramid_h1`). Its changes are uncommitted until checked.

## 14 Dec 09:40: real sea-bed depths swapped in

- Baker: new prep stage `cudem` merges NOAA CUDEM into water heights only (min(CUDEM + 0.02, -0.3), 200 m feather to the invented depths where CUDEM has no data). 83 baker tests pass; validate clean.
- `D:\KSAData\pyramid_h1\starbase_heights` now holds the CUDEM bake (235 MB). The invented-depth pages are kept at `D:\KSAData\work\starbase_heights_synthetic_depths_backup`. The ground stack in `work\heights\stack` was patched in place.
- Depths: Gulf 2 km off the beach 11.0 m; Brazos Santiago Pass 13.9 m; South Bay 0.7 m; Rio Grande mouth 0.3 m (the clamp).
- Seen in the preview (`previews\baker\heights_cudem_depth.png`), not fixed: a straight step in the sea bed along the Rio Grande latitude (CUDEM's own data changes at the border) and a step at CUDEM's east edge near lon -97.0 (about 22 m to the 15 m cap). Both are under deep water.
- Not run in the game with the new depths.

## 14 Dec 09:35: sea runs, work in flight (Oliver: finish step 1 except the code review, stop at 99% weekly)

- `heights-coast` with `heightsOceanMask=true` (screens `20261214-091350-heights-coast`, sheet.jpg): correct from 25 km to orbit (real coast, Laguna Madre, ship channel). From 300 m to 15 km the Gulf reads as brown sand with ripples plus a teal rectangle at Starbase: KSA's clear water shows the imagery under it (sand-coloured sea-bed fill; aerial sea kept to the photo edge). Inland at 80 km: smooth, no terraces.
- `heights-splash`: capsule destroyed on the water from 100 m, so floating is not shown.
- Driver: minimum drop height lowered from 100 m to 5 m, `situation` added to the vehicle description, new scenario `heights-rest` (7 m release, ends on a 25 s timeout that logs the resting craft). Built, not yet run.
- Noted: the driver's AGL is 8.6 m off at the pad, which matches the stock base height. Callers of the non-accurate height query still see stock ground (design 09 lists this under Later).
- In flight (background agents): KSAStarship branch `feature/earthstream-ground` in worktree `C:\Users\Oliver\Code\KSAStarship-earthstream-ground` (Opus); sea colour fix in the imagery bake, output to `D:\KSAData\work\pyramid_h1_sea` (Sonnet). Usage watch cron stops them at 98% weekly.

## 14 Dec: resting craft shown, KSAStarship branch built, Pad A levelled

- `heights-rest` (screens `20261214-093805-heights-rest`): capsule at rest 40 m west of OLM-A, alt 4 m, AGL 2 m, speed 0, contact yes, situation Landed. The run ends "failed" by design (timeout).
- KSAStarship: branch `feature/earthstream-ground` in worktree `C:\Users\Oliver\Code\KSAStarship-earthstream-ground` (commits 98e99cd, d3a2d59, ef3e51b; cut from feature/launch-clamps 3680230). Slab gone, pad object keeps four floodlights, PadAboveSeaM 2.9, build 0 warnings, 2234 checks pass. Masts and apron not moved (Oliver's call). Deployable folder: that worktree's `mod`. Not run in game.
- Pad A: new baker stage `flatten`; `config/flatten_starbase.json` (old slab + 10 m, rounded, level 2.90, blend 15 m). Mount 2.94 -> 2.90, SE mast 0.78 -> 2.90, apron 1.23 -> 2.90; no water cells inside. `D:\KSAData\pyramid_h1\starbase_heights` now holds the CUDEM + flattened bake; the previous pages are at `work\starbase_heights_cudem_unflattened_backup`. Preview `previews\baker\pad_a_flatten.png` (not viewed by the lead). Not run in game.
- Still to do for the pad test: empty `hideGroundObjects`, redraw the `pad_a_base` exclusion, deploy both mods to the test profile, run.

- 14 Dec ~10:45: MAIN profile deploy on Oliver's yes (EarthStream + KSAStarship branch): EarthStream 964ef63 build with safeMode=false, heights=true, hideGroundObjects=[]; KSAStarship feature/earthstream-ground ef3e51b (vent settings kept). Previous folders in mods\backup-before-earthstream-ground-deploy-20261214. Sea colour fix not in yet.

- 14 Dec ~11:10: sea colour fix baked to D:\KSAData\work\pyramid_h1_sea (3.8 GB; Landsat, NOAA, NAIP): sea-bed fill darkens with depth (e-fold 3 m), aerial open sea kept only 200-500 m off the waterline. Preview previews\baker\sea_colour_before_after.jpg: teal rectangle and sand sea gone; a pale streak remains within 1 km of the beach. NOT swapped in: the game was running. Swap when it is closed: robocopy D:\KSAData\work\pyramid_h1_sea D:\KSAData\pyramid_h1 /E

- 14 Dec ~11:40: sea colour imagery swapped into D:\KSAData\pyramid_h1 (game closed). docs/HANDOFF.md written. Usage watch cron deleted (no agents running).

## 15 Dec ~00:50: overnight build of all remaining step 2 (design 10), Oliver AFK

- Oliver, in chat (14 Dec late): "let's build all of part 2. that is, all of 10.x remaining. i'll be AFK, so please run the game as you require. ideally, tomorrow morning i'd like to be able to run the game and see terrain loading in automatically. including deleting the cache (allow separate options to delete the worldcover, as well as the aerials separately). make a very simple imgui box in-game which lets the user see the current LODs, delete the cache etc."
- Read as: game runs and test-profile deploys approved for tonight (lead session runs them), and a main-profile deploy at the end so he can fly in the morning (backup first). Approval ends in the morning.
- Done before: 10.1-10.4 (8acce18, 0260b56).
- Order: 10.5+10.6 with the in-game window, and 10.7b (aerials, ladder colour, S2 tone) in parallel; integrate and test in game; 10.7 prefetch client; 10.8 elevation; 10.9 if usage allows. Weekly usage 70% at start; stop new agents at 95%.
- Oliver: wrap up at 85% weekly usage. Session cron dd7163da checks every 15 min and winds down at 85%.
- 15 Dec ~02:00 state: committed 6cbffd1 (10.5/10.6 + window), f1f1e89 (10.7b), 0729615 (notes), 42f8c78 (perf pass, bakeThreads 4). In game: ondemand-europe ran 01:16 (works, was slow; clouds hid shots -> test profile settings.toml clouds=false). Running now: ondemand-starbase on the test profile (perf build); agents building 10.7 prefetch (tools/EarthStream.Prefetch) and 10.8 GLO-30 heights (off by default). Still to do: look at starbase shots, run ondemand-europe and ondemand-delete-cache on the perf build, commit 10.7/10.8, 10.9 if usage allows, then MAIN profile deploy (back up mods folder first; KSAStarship branch stays) and the morning report docs/reports/2026-12-15-overnight.md. Weekly 74% at 02:00.
- 15 Dec ~02:20: in game on the test profile (perf build): ondemand-starbase (01:56) good: S2 L12 and aerials L13 at 5 km, 0 failed, NOAA blends into S2 at 1 km oblique. ondemand-delete-cache (02:09) good: delete:all then rebake. Brown sand-coloured sea beyond ~5 km offshore is pre-existing: control run with onDemand=false (02:14) shows the whole sea brown-green with local packs; on-demand is better nearshore. gulf_landsat stays in the stack (commit after f93e51d). 10.8 heights agent still running.
- 15 Dec ~02:45: committed d1431b9 (keep gulf_landsat), e758c9f (10.8 GLO-30 heights, onDemandHeights=false by default). Running: heights-pad on the test profile with onDemandHeights=true (check OLM-A terrain 2.6-3.0 m, published>0, failed 0); 10.9 agent (Earth Index V7 s2Source option, 3DEP onDemandHeights3dep, both off). Weekly 75%.
- NEXT for the lead: (1) read heights-pad result; (2) when 10.9 reports: gate, commit; (3) MAIN profile deploy for Oliver's morning: back up `Documents\My Games\Kitten Space Agency\mods\EarthStream` (and manifest) to mods\backup-before-ondemand-20261215, copy the repo's mod\ folder over EarthStream, keep his deployed mod.toml values (safeMode=false, heights=true, hideGroundObjects=[]) and take the new on-demand keys with defaults (onDemand=true, onDemandAerials=true, onDemandHeights=false); KSAStarship untouched; (4) set clouds? No: leave his main settings alone; (5) write docs/reports/2026-12-15-overnight.md (what to expect, window Ctrl+Shift+E, delete buttons, known issues: brown far sea pre-existing, cold load ~30-60 s at 1.5 MB/s link, L8/L9 brightness step in places, olive sea-fade band, GLO-30 off), commit, delete cron dd7163da.
- 02:28 heights-pad with onDemandHeights=true: OLM-A terrain 2.71 m, GLO-30 published 98, failed 0, 116 MB. Pass.
- 15 Dec ~03:10: all of 10.x committed (last 63c4260). Morning report docs/reports/2026-12-15-overnight.md. Main profile backed up to mods\backup-before-ondemand-20261215; the copy of the new build was blocked by the permission check and waits for Oliver's yes. Usage cron deleted.

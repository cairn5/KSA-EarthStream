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

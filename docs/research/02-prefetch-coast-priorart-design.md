# KSA-EarthStream design addendum: trajectory-driven prefetch, coast and ocean, prior art

Tags: VERIFIED means checked in source or data by research or verification. INFERRED means derived but not checked. `KSAsource.cs` means `C:\Users\Oliver\Code\KSAsource.cs`. I re-checked three points for this addendum:
- `ITerrainTrajectory` and the `TryFind` signature (244416-244470).
- KSAero's posing hook: `KSAero\KSAero\AeroWaitMeter.cs:36-39` calls `SurfaceAeroPanels.Apply`, a postfix on `PartTree.AwaitAerodynamics`.
- The AFC layout constants.

## 0. Corrections that change the earlier research

1. **Wrong: a cached private `AeroSurfaceFlow` does not track KSAero flap deflection.**
   - Its constructor snapshots per-face centroids (KSAsource.cs:424536-424544) and skips recomputing within 1 degree (424550-424565).
   - KSAero patches only the live flow (`FinPanelSet.cs:109-138`), and the mesh hash never changes with deflection (`SurfaceAeroPanels.cs:9-20`).
   - Fix: build a fresh private flow for every sample, after the panels have been posed. See 1.3.
2. **Gate on `PartTree.Aerodynamics != null`, not only on `IsRebuildingAerodynamics`.** The field stays null after a build finishes, until the next `AwaitAerodynamics` (148856-148874). VERIFIED.
3. **AFC `PlannedTrajectories` publishes only terminal plans:** the 6-DOF touchdown and G-FOLD (`Modes/TrajectoryPublication.cs:46-80`). Entry is not covered, so EarthStream needs its own predictor regardless. VERIFIED.
4. **AFC `ImpactPredictor` path times are time of flight.** Add the start `UniverseTime` before using them. VERIFIED.
5. **The orbit-view land mask is one-sided.** It can remove ocean but never add it (depth test GreaterOrEqual, KSAsource.cs:192628; Ocean.frag:244). VERIFIED.
6. **Shallow-water transparency depends on view angle.** The 100 m opacity path runs along the view ray, so 1 m of water seen at 3 degrees elevation is about a 19 m path. VERIFIED from the formula.
7. **Trajectories (KSP) already normalises its aero cache by q** (`StockModel.cs:39-55`). Its inaccuracy is not caused by a missing q-normalisation. VERIFIED.
8. **AutoOrtho's earliest-deadline-first planner was never built.** What shipped, and reached 97.6% / 99% ready in replay, is a patched prefetcher (`prediction-plan.md` lines 3-17, 365). VERIFIED.
9. **Runtime BC7 encoding is about 10-20 Mpx/s across a whole 6-core CPU**, which is about 40-80 ms per 256² page on one thread. Pre-encode offline. VERIFIED (Aras 2020).

---

## 1. Trajectory-driven prefetch

### 1.1 Prediction sources, in priority order

| # | Source | Covers | Cost |
|---|---|---|---|
| A | AFC `PlannedTrajectories.Get` (reflection) | Terminal touchdown / G-FOLD, exact site and aim point | Free |
| B | EarthStream aero predictor: 3-DOF point mass holding the current angle of attack and bank | Entry, glide, coast in atmosphere | Under 5 ms per run on a worker (INFERRED) |
| C | Stock vacuum impact: `CurrentFlightPlan` patch with `EndTransition == Impact`, from `MarchImpactSearch` 154361-154471 | Above the atmosphere; sanity bound | Free; read in the snapshot window |
| D | Camera working set (demand lane) | Always: free camera, map view, misses | Per frame |

A plan from A overrides B for t in [ValidFrom, ValidUntil]. B covers the time before ValidFrom. Use C when there is no drag: no atmosphere, or above `PhysicalAtmosphere.Height`. D always runs, in its own lane (1.7).

### 1.2 Snapshot hook (main thread)

- **Hook:** Harmony postfix on `KSA.Universe.ApplyVehicleSolvers` (KSAsource.cs:275886).
  - Frame order: `VehicleSolver.Wait` 169789, then `ApplyVehicleSolvers` 169798, then input/UI, then `PartTree.FlushDirtyDerived` 169851, then `ExecuteNextVehicleSolvers` 169854. VERIFIED.
  - In the postfix the vehicle solver is idle and the published aero mesh is stable.
  - AFC already uses this hook (`Api/ExternalContact.cs:24`, `Core/GameReflection.cs:196`). Keep the postfix cheap, because it is shared with other mods.
- **Rate:** 2 Hz. Also trigger early on part-count or `Aerodynamics.Mesh` identity change, when the angle of attack changes by more than 5 degrees, when bank changes by more than 10 degrees, or on staging.
- **Copy out** (never hand game objects to the worker):
  - `vehicle.GetPhysicsStates()` (279771): `Time`, `GetStatesCcf(pos, vel, body2Ccf)` (157859), `ComputeAirVelocityBody()` (157829, air relative to body; the flow is its negative), `GetBodyRates()`, `Props.TotalMass`, `Props.CenterOfMassAsmb`.
  - `Environment`: `ClosestParent`, `InPhysicsRadius`, rho, T, a.
  - From the body: `Mu`, `MeanRadius`, `GetAngularVelocity()`, `OceanReference?.Level`, `PhysicalAtmosphere.Height`.
  - An atmosphere table: sample `PhysicalAtmosphere.ComputeConditionsAtAltitude` (155388-155407) at 256-512 log-spaced points plus the temperature-profile corners. This is AFC's `KsaAeroSweep.BuildAtmosphere` recipe (`KsaAeroSweep.cs:1272-1333`). Rebuild it only when the parent body changes. Speed of sound comes from `Mixture.ComputeSpeedOfSound(T)` and gamma from `Mixture.ComputeGamma(T)`. VERIFIED.
- **Held attitude:**
  - Flow direction in the body frame: dB = -v_air_body/|v_air|. This fixes the angle of attack and sideslip.
  - Bank: the angle of the measured lift vector about v_air, measured from the plane (r, v_air). Using the measured lift avoids needing a lift reference axis on axisymmetric boosters.

### 1.3 Aero coefficients (main thread, in the same postfix)

**Gates.** Panel aero exists only when all of these hold:
- `env.InPhysicsRadius`
- `props.AerodynamicCdABody.ComputeCdA(dir) > 0` (157463, 157469)
- `vehicle.Parts.Aerodynamics != null` (Volatile read, 148330)
- `!Parts.IsRebuildingAerodynamics`
- `Mesh.Surface.FaceCount > 0`

If any gate fails, keep the previous coefficients. Never call `AwaitAerodynamics` directly. Never call `GetSurfaceFlow().Update` at another direction: that changes later physics through the 1-degree cache (417902-417909, 424550). Never hold `Mesh.Surface` across frames: a rebuild runs `_pool.Clear()` on the reused shell (417911-417927, 417978-417985). Key caches on the `aero.Mesh` reference, never on the `Aerodynamics` instance, which is reused across builds.

**Step 1: live probe, which is ground truth at the current state.**
- Copy AFC's `KsaAeroSweep.TryLiveAero` (`KsaAeroSweep.cs:1446-1475`). It calls `PhysicsStates.ComputeDerivatives` (157421) twice: once at the live state and once at a 0.01 m/s crawl in the same direction. The difference is the aero force only; gravity, thrust and buoyancy cancel. VERIFIED.
- What it includes: drag saturation (157588), real skin friction, and the current KSAero deflection. Because `ComputeDerivatives` goes through `AwaitAerodynamics`, KSAero's postfix (`AeroWaitMeter.cs:36-39`, then `SurfaceAeroPanels.Apply`) poses the flap panels first, under `lock(map)`. That is benign while the solver is idle. VERIFIED: hook location. INFERRED: benign.
- Outputs:
  - Force per dynamic pressure, F/q (m²), resolved in wind axes: CDA = -F·u/q, CLA along the lift direction, CYA as side force.
  - The measured bank.
- Use the force only. The probe's torque skips the moment limiter.

**Step 2: Mach row at the held direction.**
- Right after the probe (panels are already posed), build a fresh `new AeroSurfaceFlow(mesh.Surface, privatePool)` (public constructor, 424521) and call `Update(dB)`.
- Then, for Mach in {1.3, 2, 3, 5, 8, 12, 18, 25}, call `new LocalInclinationLaw(M, gamma(T_rep)).ComputeLoads(flow, friction, dB, 0, CoM)` (425893, 425919). The `SkinFrictionLaw` (440101) uses the representative rho, T and V at the altitude where that Mach is expected, taken from the previous prediction.
- Scale the row by k = live CDA / private CDA at the current Mach. The scale absorbs saturation, friction and any remaining KSAero mismatch.
- Release the private pool straight away.
- The pressure law clamps Mach to at least 1.3 and gamma to [1.1, 1.667] (425895-425896). Below Mach 1.3 only friction varies (unclamped Mach and Re, 440101-440110). A row plus a per-sample rescale is enough. VERIFIED.
- Cost: one Update (running lengths plus shielding) and 8 ComputeLoads. INFERRED to be well under a frame; measure it (Q5). If it is too slow, skip Step 2 and hold the probe values constant. Trajectories ran constant-ish coefficients with acceptable results.

**Smoothing and persistence.**
- Low-pass CDA, L/D and bank with tau of 5 s, and accept the estimate only while drag exceeds 0.3 m/s². This is AFC's `OrbitalEntry.cs:292-325` pattern.
- Freeze the estimate while body rates are above a threshold (flip, bellyflop entry), as AFC freezes it in Bellyflop.
- Above the atmosphere, use the last value persisted per craft name. Failing that, use a default ballistic coefficient of mass / (1.0 × bounding-box frontal area).
- Chutes are not in panel loads (157503-157552). Add the chute CdA separately if any are deployed.

### 1.4 Predictor (background)

- **Thread:** one mod-owned thread at BelowNormal priority. Do not use `JobSystems` pools: `VehicleWorkerPool` runs physics post-work and aero builds (92351-92402, 148862). The worker consumes the latest snapshot via `Interlocked.Exchange` (latest wins) and touches no game objects except `TerrainImpactFinder` (below).
- **State:** r and v in CCF as doubles, constant mass (unpowered coast).
- **Equation of motion** (CCF, ω = (0, 0, Ω) about +Z):
  a = -Mu·r/|r|³ - 2ω×v - ω×(ω×r) + (q/m)·[-CDA(M)·u + CLA(M)·l(bank) + CYA(M)·s]
  - u = v/|v|. In CCF the air velocity is v, because the atmosphere co-rotates with no wind (157440-157461).
  - q = ½ρ|v|², with altitude = max(|r| - MeanRadius, 0) and zero air above `Height` (156321-156344).
  - Gravity is point mass only: there is no J2 or third body in KSA vehicle physics. VERIFIED.
  - l is the lift direction rotated by bank about u from the vertical plane (r, u); s = u × l.
- **Integrator:** RK4 with a fixed step that switches by density.
  - 0.25 s where ρ > e⁻⁸·ρ0 (AFC `FineStepDensityRatio`, ImpactPredictor.cs:357).
  - 2 s in thin air.
  - Analytic Kepler, or 8 s RK4, in vacuum.
  - Horizon: 3600 s. Accuracy needs are loose, since pages cover tens of metres to kilometres.
  - Copy the structure of AFC's `DragCoastSystem` / `Predict` (`Numerics/Flight/ImpactPredictor.cs:49-225, 375-540`) as a plain-double port (about 150 lines). AFC is MIT, copyright Maximilian Neßlauer & Oliver Cairns; keep the joint notice.
- **Runs per snapshot:** nominal, ballistic coefficient ×0.5, ×2, and bank ±15 degrees. That is 5 runs, about 2,400 steps each to impact from 120 km. INFERRED: a few ms in total.
- **Samples:** record (t_abs, r_ccf, v_ccf) every step below 20 km and every 2 s above.
- **Termination and impact:**
  - Stop integrating at |r| < MeanRadius + body max terrain + 500 m.
  - Wrap the samples in `readonly struct SampledTrajectory : ITerrainTrajectory` with cubic Hermite interpolation in CCF. The interface is `double3 PositionCcf(UniverseTime)` (244416-244419), VERIFIED.
  - Call `TerrainImpactFinder.TryFind(body, in traj, t0, tEnd, coarseDt, out tImp, out pImp, floorRadius: ocean ? MeanRadius + Level : 0, clearanceMargin: boundingRadius)` (244461). It does a coarse march, then 24 bisections, using bilinear heights (`accurate:false`). VERIFIED.
  - Use the stock coarseDt rule, 100 m / (v_surface + Ω·R) (154389-154392), so ridges and dunes are not tunnelled (the KSPTrajectories #173 analogue).
  - Do not copy the stock 50 m+ clearance margin, which shifts the impact up-range.
- **Thread safety of terrain height:** the game itself calls `MarchImpactSearch` inside `VehicleWorkerPool` post-work, concurrently with the main thread (159029-159041). Calling it from the worker is therefore INFERRED safe. Wrap it in try/catch and reject NaN heights (Principia Klein / Kummer lessons). If it is unsafe, run `TryFind` alone in the next snapshot postfix; it is about a hundred height lookups.
- **Output:** an immutable `Prediction` record holding:
  - impact time and CCF point;
  - per-sample (t, lat, lon, height above ground, ground speed);
  - the dispersion impacts.

  Lat/lon use KSA's spherical convention: lat = asin(z/r), lon = atan2(y, x), east positive (KSAsource.cs:16015-16021). VERIFIED.

### 1.5 Using AFC's plan (reflection, no assembly reference)

- **Binding:** copy KSAStarship's `src\KSAStarbase\Game\AfcBridge.cs:22-128`:
  - AppDomain scan for `AdvancedFlightComputer.Api.PlannedTrajectories`;
  - `GetMethod("Get", [typeof(Vehicle)])`;
  - check `ReturnType == typeof(ReadOnlyMemory<double>)`;
  - `Delegate.CreateDelegate`;
  - retry every 5 s of real time;
  - WarnOnce on exceptions.
- **Reader:** copy the game-free `src\KSAStarbase\Core\PlanSampler.cs` (TryReadHeader :53, Sample :90) and rename its namespace.
- **Layout** (`Api/PlannedTrajectoryLayout.cs`, VERIFIED):
  - Schema 1, header length 32, stride 17, `StaleAfterS` 0.5.
  - Header: HPlanId 4, HSource 5, HFlags 6, HValidFrom 8, HValidUntil 9, HBodyMeanRadius 11, HSiteLatDeg 12, HSiteLonDeg 13, HOriginCcf 15, HEastCcf 18, HNorthCcf 21, HUpCcf 24, HAimEnu 27.
  - Sample: t 0, position (ENU) 1, velocity 4, acceleration 7, mass 16.
  - Times are absolute sim seconds.
- **Use:**
  - Reject the plan if the schema is not 1, the lengths are below the minimums, or `BodyMeanRadius` differs from the parent's.
  - Per `PlanId`, build `AfcPlanTrajectory : ITerrainTrajectory` with PositionCcf(t) = Origin + E·x + N·y + U·z. The frame is fixed to the ground in CCF.
  - Site lat/lon plus `AimEnu` gives the finest-level bubble immediately, with deadline `ValidUntil`. Samples give the ground track for [ValidFrom, ValidUntil].
  - Keep the last good buffer for 1-2 s of sim time after `Get` returns empty. Publication is driven from the `Vehicle.PrepareWorker` prefix and can flicker under warp. INFERRED.
- **Optional AFC additions** (Q2): publish Source 2 (entry: `Plan3Dof` is node-in-time; `EntryPlan` is on an energy grid and needs dt = R·dS/(v·cosγ)), a new `PredictedImpacts.Get`, and `Target()` for the LAND AT site. EarthStream must work without all three.

### 1.6 Path to tile requests

- **Required ground sample distance:**
  - gsd_req(d) = d · 2tan(fov/2) / H_px / bias. With a 60-degree vertical FOV and 1440 px this is about 8.0e-4·d. INFERRED arithmetic.
  - Level L needs d ≤ d_L = gsd_L / 8.0e-4. For example:
    - 60 m mosaic: from about 75 km.
    - 2 m: about 2.5 km.
    - 0.5 m: about 620 m.
    - 0.3 m: about 375 m.
    - From a 400 km orbit only about 320 m/px is needed.
  - Use the live camera FOV and screen height each frame.
- **Viewpoints:** predicted camera C(t) = vehicle(t) + the current camera offset in local ENU, plus vehicle(t) itself. This follows cesium-native's multi-ViewState rule: the largest screen-space error wins.
- **Planning, once per prediction** (AutoOrtho's patched prefetcher, the version that is proven):
  - For each level L, from coarse to fine, take the tiles whose ground point comes within d_L of any viewpoint sample. The ground radius is sqrt(d_L² - h²) around the ground track.
  - For each tile, record the level it needs and `t_need`, the first time the path crosses that level's d_L. That is the ring-crossing time (F2 / F4).
  - Add a corridor (F1): the dispersion hull from 1.7.
- **Ordering:** sort by slack = t_need - now - estimated load time.
  - Classes:
    - Due: currently sampled at a coarser level than needed.
    - Planned: slack below a 120 s lead.
    - Ahead: spare capacity.
  - Under overload, cut by level, not area: every tile gets its coarse levels before any tile gets its finest.
  - Never abandon a started job unless the tile is now two or more levels away.
  - Cancel unstarted jobs that dropped out of the new plan (Cesium, SolSat).
- **Starbase special case:** 10×10 km at 0.3 m is about 1.1 Gpx, about 1.1 GB BC7 (INFERRED). Once the dispersion ellipse intersects the patch, queue the whole patch coarse to fine, with finest-level deadline = t_impact - 120 s.
- **Uploads:** a per-frame budget of 8-16 pages of 128² (van Waveren). Fade new levels in over 0.25-0.5 s.

### 1.7 Uncertainty, hysteresis, camera fallback

- **Ellipse:** the hull of the 5 dispersion impacts, plus a margin of max(2% of remaining ground range, 1 km).
  - Coarse levels cover the whole ellipse. Fine levels cover only the core: the nominal impact ± the ellipse minor axis.
  - An AFC plan, or a time to impact under about 60 s, collapses the ellipse.
- **Hysteresis:** replace the request set only when the nominal impact moves by more than 25% of the ellipse size, or a new `PlanId` appears.
- **Demand lane** (XEarthLayer's no-harm contract):
  - Frustum tiles at the camera's screen-space-error level, and later the feedback-pass misses, go in their own queue with their own decode/upload slots.
  - Prefetch admission pauses while demand jobs are in flight.
  - Prefetch keeps a floor share of about 0.25-0.35 (AutoOrtho `prefetch_live_share` 0.25; XEarthLayer 0.35).
- **Always resident:** global levels 0 to about 6, pinned (Gaia Sky / Cesium `preloadAncestors`). The shader samples the best resident ancestor and never blocks.
- **Eviction:** finest levels first, then LRU. Never evict anything the plan needs within its horizon. Evict behind the vehicle first.
- **Telemetry from day one:** per near-field read, log sharp / coarse / late / never-predicted. In AutoOrtho's data, "coarse" made up 55-90% of blurry reads.

---

## 2. Coast and ocean at Starbase

### 2.1 How KSA draws water (VERIFIED)

- **Geometry:** the ocean is a separate sphere at MeanRadius + Level (Earth Level 0, Astronomicals.xml:1917; KSAsource.cs:313232). It is drawn after the terrain with ReverseZ GreaterOrEqual. It replaces the pixel with refraction, Fresnel sky, specular and foam (Ocean.frag:241).
- **Coastline below 10 km camera altitude:** wherever the rendered terrain mesh is below 0 m. That mesh includes modifiers and decals.
- **Above 10-20 km:** the coarse base `Earth_Height` land mask is faded in (OceanFragmentShaderFunctions.glsl:48-65). It can only remove ocean (where the mask says land) or force it opaque (where the mask says water, OceanFunctions.glsl:146).
- **Base `Earth_Height`:** R16, 4096²/face, about 2.44 km/texel, 0.298 m steps.
- **Shallow water:**
  - Opacity = (water path along the view ray) / 100 m. The refracted terrain is untinted.
  - Opaque water is dark (0.03·sun in-scatter, Ocean.frag:227-228).
  - Planet.frag outputs black below about -110 m (Planet.frag:67-79).
- **Waves:** damped to zero on the whole Boca Chica shelf (bias 150 m, ramp 40 m). Fragment normals and foam are not damped.
- **Stock coarse heights at Starbase:**

  | Location | Height |
  |---|---|
  | Pad | 13.8 m |
  | Beach (25.99, -97.15) | 1.9 m |
  | Lagoon (26.0, -97.2) | -3.5 m |
  | Lagoon (26.1, -97.25) | -0.5 m |
  | Gulf at -97.10 | -10.6 m |

- **Sea-level bias (INFERRED):** the XML Maximum was raised from 8.627 to 8.631 km (Astronomicals.xml:637). That lifts sea-level texels by about 2.24 m above the source datum.

### 2.2 Rules

- **R1. Albedo only.** EarthStream replaces only the terrain albedo inside Planet.frag, before the ocean-occlusion black (Planet.frag:67-79, 94-98). Do not write after it, and do not touch Ocean.frag or `Earth_Ocean_Color`. That texture is about 10 km/texel and feeds only a 3% in-scatter term.
- **R2. Colour alone cannot fix the waterline.** With a colour-only Starbase patch, the waterline follows the stock 2.4 km heightmap plus BeachProfile. Two failure modes:
  - Ortho land over stock water: it shows through the ocean, clear at steep views but dark at grazing views from the pad.
  - Ortho water over stock land: photographed water appears on dry ground, with no glint and no motion.

  This will be visible at the beach, South Bay, Laguna Madre and the Rio Grande mouth. A correct waterline needs a height patch (Q1).
- **R3. The height patch, when it ships:**
  - Use the stock Decal path, non-additive, with Order above 100 (use 9999 as the launch sites do) so BeachProfile (Order 100, remaps [-20, +12] m) leaves it alone.
  - Carve from a water mask: water ≤ -0.3 m (or real topo-bathymetry such as CoNED or NOAA CRM), land ≥ +0.15 m. Keep heights off a ±0.3 m band around 0, because the ocean is flat at exactly 0 m there and the line would z-fight.
  - Replace hydro-flattened 3DEP water surfaces (about +0.1 to +0.3 m), or the lagoons render dry.
  - Clamp unwanted inland pits above 0. Water is not connectivity-aware.
  - The decal applies only inside the inscribed circle (radial feather). Feather back to stock heights over at least 1 km, allowing for the possible +2.2 m step.
  - Beware the `AltitudeOffset` Km quirk: the raw number is fed into a metre pipeline. INFERRED.
  - The sharpest possible shoreline is set by mesh vertex spacing, not DEM resolution.
- **R4. Store a water mask in the pyramid.** Keep a per-texel water bit, as alpha or a BC4 side layer, for three uses:
  - (a) Offline: median or low-pass filter open-Gulf and surf-zone pixels, to remove frozen breakers, foam and glint that would read as seabed under KSA's moving water.
  - (b) Offline: carve the DEM (R3).
  - (c) Later at runtime: shore effects.

  Keep lagoon and tidal-flat colour unfiltered. It is the perceived water colour at steep and near views.
- **R5. Global 60 m mosaic is land-only.** Nodata (alpha 0) falls back to the stock `Earth_Diffuse`. Prefetch skips tiles whose stock height is below -110 m, since they render black.
- **R6. Orbit views, v1 accepts:**
  - Carved water that the coarse mask calls land: ocean is removed, and the photographed water shows. Acceptable.
  - Coarse-water shallows: forced opaque, so lagoons look dark from orbit, and lagoon colour pops between 20 and 10 km.
  - Fixing this means patching the land-mask binding (`OceanRenderData.UpdateFrameBindings`, KSAsource.cs:325358) or Ocean.frag. Deferred.
- **R7. Datum and registration:**
  - KSA sea level is the MeanRadius sphere.
  - Use WGS84 geodetic lat/lon directly as KSA spherical lat/lon (asin(z/r), atan2(y, x)). INFERRED, because stock equirect maps are indexed this way. Geocentric correction would be wrong by about 0.17 degrees (about 19 km) at 26°N.
  - h_KSA = h_NAVD88 - (MSL - NAVD88) at NOAA station 8779770 Port Isabel. Take the value from the datum sheet; it is not yet known here. The tidal range is about 0.4 m, so choose MSL or MHW deliberately.
  - Do not calibrate against stock coastal heights (+2.2 m bias).
  - Validate registration at two or more widely separated control points, e.g. the north beach end and the Rio Grande mouth / Brazos Santiago jetties. RSS-CanaveralHD had opposite-sign errors (+0.029°, -0.026°) that a single shift could not fix.
  - For the impact floor, use MeanRadius + Level.

---

## 3. Prior art: what to copy, what to avoid

| Source | Copy | Avoid / correct |
|---|---|---|
| **Trajectories** (GPL-3) | Fixed RK4 at about 2 s; a ground check every 1 s below 10 km; descent-profile idea | Altitude+speed-indexed 32×33×32 cache (already q-normalised, still inaccurate, #160). Index on Mach instead. Main-thread coroutine whose "2 ms" is soft (at least 120 RK4 steps per frame). Float impact interpolation. Code is GPL: reference only |
| **MechJeb** (GPL-3) | Worker thread; snapshot on main thread; adaptive BS3(2), 10 s max step | Its snapshot is incomplete (FIXME at ReentrySimulation.cs:51-53). Its "error simulations" perturb only the chute multiplier |
| **Principia** (MIT) | Defensive terrain code: NaN heights, discontinuities, exceptions from terrain mods, threading races | It has no atmosphere prediction |
| **Kopernicus OnDemand** (LGPL) | Eviction hysteresis (MapSO 10 s + 30 frames; textures in 60 s polls); a CPU-readable copy for anything sampled on the CPU | Planet-granular loading. Synchronous load on a miss. Mass load on view switch (4.5 s freeze, #382). Leaked subscriptions (#861) |
| **KSPTextureLoader** (MIT) | Non-readable async GPU upload | n/a (KSP-specific) |
| **RSS / RSS-CanaveralHD** | Patch layout: local decal, flatten circle, static mesh | Per-vertex colour (16k is about 2.4 km/px). The CanaveralHD colour decal is only 1024² (about 107 m/px); its sharpness comes from an 8k static mesh texture. Hand lat shifts |
| **Kerbal Konstructs** (MIT) | Later, for buildings: group anchors (lat, lon, explicit height reference), groups toggled at packRange + 1.5×groupRange, flatten decal per group | Absolute height offsets without a stated reference |
| **Parallax Continued** (ARR) | Concept only: tiled detail blended under imagery at close range | Do not read or copy its shaders. SolSat redistributes them, which is a licence hazard |
| **SolSat** (GPL-3) | Focus points in lat/lon/alt; maths in double on the CPU, camera-relative floats in the shader; a pinned coarse floor; LRU disk cache; cache-only reads when moving too fast to fetch | Camera clipmap: it cannot hold an impact site 500 km ahead. Its numbers are for quarter-scale Earth (×4). Google tiles break the ToS. Also prior art for DEM (Mapterhorn) and OSM/Overture buildings |
| **AutoOrtho** (PD fork) | Patched prefetcher: corridor (F1), level re-evaluated each cycle (F2), ordered by ring crossing (F4), prefetch floor share (F6), lead of at most about 120 s | Treating the unbuilt EDF planner as proven. The "512 MB default" (conflicting docs) |
| **XEarthLayer** | Demand and prefetch lanes with no-harm contract; prefetch pauses while demand is in flight; 2 s CPU fallback for demand | Boundary-triggered loading (fired too late, #86) |
| **van Waveren SVT** | 128² pages with 120 payload + 4-texel border (anisotropy up to 8); 4096² pool = 1024 pages; feedback about 10× smaller, one frame late; finest-first then LRU eviction; LOD bias with high/low water marks; 8-16 pages per frame | n/a |
| **Gaia Sky** | Pinned roots; indirection texture | Per-fragment mip walk. Fill the coarser indirection entries on insert instead |
| **Cesium** | Multi-ViewState with largest SSE winning; Urgent group; cancel tiles that leave view; preload the destination; `preloadAncestors` true, `preloadSiblings` false | n/a |
| **MSFS** (GDC 2022) | Measure bandwidth to cap the requested level; draw with the parent while loading; marker state machine (Requested / Processing / Available / Failed); camera-relative anchor space | GPU BC2/BC3 compression is for generated layers only, not aerial imagery |
| **Orbiter** | Packed `.tree` archive: one per layer, TOC {int64 pos, uint32 inflated, child[4]}, per-node deflate. Loose-file overlay over the archive (`tileLoadFlags` 0x1/0x2), which suits a "global archive + Starbase patch" split | 20-entry queue that drops the new tile when full; its own comment calls it crude |
| **osm2city / FlightGear** | Later: LOD ranges for buildings by height and area | Low relevance; INFERRED sources |

**Disk format.**
- KSA ships `Ktx.dll` with `ktxTexture2_TranscodeBasis` plus zstd, and the managed Brutal.Ktx binding wraps them. VERIFIED that the binding and export exist; runtime speed INFERRED.
- So: UASTC + RDO + zstd per tile, transcoded to BC7 in-process, for Starbase. BC1 (ISPC/rgbcx, about 650 Mpx/s whole CPU) for the 60 m global layer: about 21 GB BC1 versus 41 GB BC7 before mips (INFERRED).
- Payload tiles: 256² with borders baked in.

---

## 4. Risks, ranked

1. **Starbase coastline mismatch with a colour-only patch.** It is certain and highly visible from low altitude (R2). The mitigation is the height patch.
2. **Georegistration at sub-metre scale.** Mixing geodetic and spherical lat/lon, or using a single control point, gives tens of metres to kilometres of error (R7).
3. **Native crash or physics side effects from aero sampling.** This happens if sampling runs outside the ApplyVehicleSolvers window, touches the live flow, or caches `Mesh.Surface` (1.3).
4. **Held angle of attack and bank is wrong during flip, bellyflop, bank reversal or a burn.** Fine pages would then be fetched in the wrong place. Mitigations: dispersion ellipse, coarse-first ordering, attitude-change triggers, and the AFC plan when one is published.
5. **Planet.frag integration** (runtime-compiled GLSL plus extra descriptor bindings through Harmony) was not covered by this research. It is likely the largest engineering unknown.
6. **Calling `GetTerrainHeightFromDirCcf` off the main thread** is only INFERRED safe. The main-thread `TryFind` fallback exists.
7. **Upload hitches and pool thrash during re-entry or warp.** Mitigations: per-frame budget, LOD bias with water marks, eviction hysteresis.
8. **Disk footprint and data licensing.** The global layer is 21-41 GB. Sentinel-2 cloudless (EOX) is non-commercial; NAIP is public domain.
9. **Stock aero cost per sample** is unmeasured (Q5).
10. **Game updates.** The ocean and shore shaders are under active development (`ShoreTestPoses`, `BeachTerrainDebug`, KSAsource.cs:323303-323600).

## 5. Questions for Oliver (only ones that change the plan)

- **Q1.** Should the first Starbase drop include a height patch (water-mask carve plus DEM through the stock Decal modifier), or ship colour-only and accept a wrong waterline at low altitude? This decides whether DEM, datum and water-mask work is in v1.
- **Q2.** May EarthStream's plan include AFC API additions: Source 2 entry publication, `PredictedImpacts.Get`, `Target()`? AFC is co-owned with Maximilian, so this would be an upstream PR from a branch cut from `main`, not from the dirty `feature/booster-catch` checkout. Without them, AFC helps only in the terminal phase.
- **Q3.** What licence will EarthStream use? MIT allows copying AFC, Kerbal Konstructs and Principia code. GPL-3 would also allow Trajectories, MechJeb and SolSat code.
- **Q4.** Will you ship pre-built pyramids, or a builder tool that users run? What are the source and licence of the 60 m global mosaic? This sets the BC1 vs UASTC choice and download size.
- **Q5.** May I make one headless harness run later, to time the live probe, the fresh `AeroSurfaceFlow` + 8× `ComputeLoads` on a Starship-sized mesh, and an off-thread `TryFind`? It would use the existing HeadlessHarness AeroProbe path. I expect a few minutes, but that is not measured. I won't start it without your yes.

Key files: `C:\Users\Oliver\Code\KSAsource.cs`; `C:\Users\Oliver\Code\KSA-AdvancedFlightComputer\AdvancedFlightComputer\Api\PlannedTrajectoryLayout.cs`; `C:\Users\Oliver\Code\KSA-AdvancedFlightComputer\AdvancedFlightComputer\Features\Guidance\Numerics\Flight\ImpactPredictor.cs`; `C:\Users\Oliver\Code\KSA-AdvancedFlightComputer\AdvancedFlightComputer\Features\Guidance\Adapters\KsaAeroSweep.cs`; `C:\Users\Oliver\Code\KSAStarship\src\KSAStarbase\Game\AfcBridge.cs`; `C:\Users\Oliver\Code\KSAStarship\src\KSAStarbase\Core\PlanSampler.cs`; `C:\Users\Oliver\Code\KSAero\KSAero\AeroWaitMeter.cs`; `C:\Users\Oliver\Code\KSAero\KSAero\SurfaceAeroPanels.cs`; `C:\Users\Oliver\Code\KSAero\KSAero\FinPanelSet.cs`. Scratchpad copies of the prior-art source: `C:\Users\Oliver\AppData\Local\Temp\claude\s\942209554250\scratchpad`.
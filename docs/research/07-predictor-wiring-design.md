# 07: Predictor wiring (M5b) and multi-face clip stacks: design

Status: research only. No code was changed for this document and the game was not run.
It covers overnight report §4 items 6 (one cube face at a time) and 8 (`EarthStream.Predict` is not wired in).

Tags:
- VERIFIED: I read it in source or data while writing this.
- INFERRED: derived from reading, but not run.
- `KSAsource.cs` means `C:\Users\Oliver\Code\KSAsource.cs`.
- Paths with no root are relative to the worktree root.

## 0. Summary

1. **Snapshot.** A Harmony postfix on `KSA.Universe.ApplyVehicleSolvers` copies the controlled vehicle's state into a `PredictionSnapshot` at 2 Hz on the game thread. It also takes early snapshots on attitude change, staging or a vehicle switch.
   - The aero comes from the game's own accelerometer, `Vehicle.AccelerationBody`. The physics step computes it as ForceBody / mass. It is read only, needs no ComputeDerivatives probe, and has no side effects.
   - The `ComputeDerivatives` probe and the private `AeroSurfaceFlow` Mach row from research 02 §1.3 are dropped from v1. They touch the aero pipeline, and research 02 proposed porting AFC code for them, which hard rule 1 forbids.
2. **Worker.** The existing `PredictionWorker` thread, BelowNormal priority, latest-wins.
   - It gains one post-processing hook, which turns the `RequestPlan` into an immutable `PrefetchSet` on the worker.
   - A `PrefetchSet` is page keys with absolute need times, built with the existing Core `PageSelector.AddExternalRequest` maths.
   - The main thread never expands requests into pages.
3. **Ranking.** Every frame, the prefetch pages go into the same `WantedSet` as the camera's, with `PagePriority(due, level, proximity)`.
   - `due` = (need time - now) / sim speed - load latency, in wall seconds. It is recomputed every frame, so priorities age between plans.
   - Camera pages keep due 0, so the camera always wins ties. This is the demand lane, with a no-harm contract.
   - **Budget split.** The predictor gets an adaptive floor of pool slots: at most 35% of the streaming capacity, and only as many as the plan needs within a 120 s lead. The camera budget shrinks by that floor.
   - Prefetch loads are capped at half of the outstanding IO requests, so they can never block camera loads.
4. **Multi-face.** Keep the 3 face slots that the clip stack and parameter layout already reserve, and make them face-agnostic.
   - The slots hold the nadir face plus the faces across the nearest u edge and v edge, which covers any cube corner.
   - Add 12 whole-face tables (L5 and L6 for all 6 faces), so far views on any face get coarse imagery.
   - The shader picks the face per fragment from its direction.
   - Precision: it uses the anchored uv path on every face whose plane the anchor faces (a per-face anchor uv is published). Otherwise it uses a plain fp32 direction capped at L12, the same fallback the game's `CubemapAnchorIsUsable` uses.
   - Derivatives are taken on the 3D delta and projected per face, so face edges do not blow up the mip choice.
5. **Tests.**
   - Offline: unit tests, plus two ShaderCheck replays (multi-face addressing in fp32, and a full-engine "prefetch drop" on the real pyramid).
   - In game, four driver scenarios:
     - `prefetch-drop`: the gate. The vehicle drops from 40 km onto Starbase while an observer camera 80 km away cannot itself want L11+ there.
     - `prefetch-drop-control`: the same with the predictor off.
     - `prefetch-entry-chase`: a suborbital entry from over the Gulf with a chase camera.
     - `face-edge`: a synthetic test layer across the face 3 / face 4 edge.
   - A post-run analyser compares the predicted impact with the actual one and reconstructs page residency around the actual impact over time.

**What to expect.** Today the packs sit on a local disk and inflate in a few ms. Camera-only streaming is therefore probably only a fraction of a second to a few seconds late on a fast descent. The visible gain from prediction at today's data scale may be small. The gate is therefore measured residency in an isolation run, not "looks sharper". The real payoff comes with the global layer and BC7/zstd packs (M5), where IO is the bottleneck.

---

## 1. Starting point (what exists)

| Piece | State | Where |
|---|---|---|
| Predictor, dispersion, planner, worker | Built and unit-tested; not referenced by the mod | `src\EarthStream.Predict\*`; README there |
| External requests to pages | `PageSelector.AddExternalRequest` (texel → level, walks up to an existing page, ancestors, BFS footprint up to 64 pages) | `src\EarthStream.Core\Residency\PageSelector.cs:176` |
| Wanted set and priority | `WantedSet.Add` keeps the more urgent entry; `PagePriority` orders by due bucket (0.5 s), then level, then screen error. The capacity cut uses due, then error, then level | `Core\Residency\WantedSet.cs`, `Core\Streaming\PagePriority.cs` |
| Residency | Camera budget = `StreamingCapacity - ReserveSlots` (128). Outstanding requests capped at 256: when full, new keys are skipped (line 354) | `Core\Residency\ResidencyManager.cs:162, 273, 354` |
| Frame entry | `StreamingEngine.Tick(view)` does camera selection only | `src\EarthStream\Streaming\StreamingEngine.cs:87`, called at `Gpu\VtRuntime.cs:167` |
| Clip stack | 64×64 windows, L5..L18 × 3 face slots = 42 tables; only slot 0 is filled (the nadir face) | `Streaming\ClipStack.cs` |
| Parameters | Slot 13 = faces of slots 0/1/2; slots 16..57 = 42 clip origins; slots 14-15 free | `Params\ParamsLayout.cs` |
| Shader | Hard-coded face slot 0 (`EarthStream.glsl:219`). Returns stock unless `faces.x == anchorFace` (`:339`). The anchored uv exists only on the anchor face's plane (`:153-157`) | `mod\Shaders\EarthStream.glsl` |
| Block writer | VT is enabled only when `vt.Face == anchor.Face`. The anchor is the camera's own nadir | `Params\ParamsBlock.cs:88-102` |

**Rule 1 (green pastures) changes research 02.** Research 02 said to "copy AFC's `KsaAeroSweep.TryLiveAero`", "copy the structure of AFC's `DragCoastSystem`", and "copy KSAStarship's `AfcBridge.cs` and `PlanSampler.cs`". None of that is allowed. This design avoids all of it:
- The aero comes from the game's accelerometer (§2.3).
- The predictor in `EarthStream.Predict` is already our own.
- The AFC plan source is deferred. If it is ever built, it must be written fresh against AFC's public API shape only.

---

## 2. Game-thread snapshot capture

### 2.1 Hook and timing

- **Hook:** a Harmony postfix on `KSA.Universe.ApplyVehicleSolvers()`. It is static and takes no arguments (KSAsource.cs:275886). VERIFIED.
  - Frame order, VERIFIED (main loop around 169789-169854): `VehicleSolver.Wait`, then `ApplyVehicleSolvers`, then input/UI, then `PartTree.FlushDirtyDerived`, then `ExecuteNextVehicleSolvers`.
  - In the postfix the vehicle solver is idle and the states are the ones just applied.
  - Rendering, including our `PlanetRenderer.OnPreRender` prefix, comes later in the same frame. A snapshot taken here can therefore never race the residency tick.
- **Cost budget:** under 0.05 ms per frame. Most frames only do a time check.
  - AFC patches the same method, so the postfix must stay cheap and must never throw.
  - Wrap it in its own try/catch with a **predictor-local fail-soft**: log once, switch the predictor off, and keep the imagery running. The global `FailSoft.Trip` is the wrong tool here; the predictor is optional.
- **Rate:** a snapshot when at least 0.5 s of wall time has passed since the last one, or immediately when any of these happens:
  - the held attitude changes, via `HeldAttitude.ChangedSignificantly` with 5° of flow direction or 10° of bank (already in `AeroModel.cs`);
  - the part count changes (staging);
  - the controlled vehicle id changes: call `CancelCurrent`, clear the plan and reset the aero estimator;
  - the parent body changes: rebuild the `BodyModel`.
- **Active only when** all of these hold:
  - `Program.ControlledVehicle` exists and its parent body is the configured body (Earth);
  - `config.predict` is set and the shader swap is active;
  - the path can reach the ground: the vehicle is in the atmosphere, or the osculating periapsis radius is below `MeanRadius + atmosphereTop`, or the stock flight plan's first patch ends in `PatchTransition.Impact`. Use a pure periapsis check in `EarthStream.Predict` (r, v, Mu in the inertial frame, so add ω×r to the CCF velocity). It is cheap and touches no game objects;
  - the sim speed is at most `predictMaxWarp`, default 10× (`Universe.GetSimulationSpeed()`, 276278, VERIFIED). Above that, or on rails, the snapshot is skipped, and plans older than 5 s of wall time are dropped.

### 2.2 What is copied (values only; no game object reaches the worker)

| Field | Source | Note |
|---|---|---|
| Time | `Universe.GetElapsedSeconds()` (the driver uses the same, `KsaGameHost.cs:47`) | Absolute sim seconds. All plan times stay absolute |
| Position and velocity (CCF), body2Ccf | `vehicle.GetPhysicsStates().GetStatesCcf(out p, out v, out q)` (279771, 157859) VERIFIED | CCF velocity = air-relative velocity: the air co-rotates with no wind (research 02 §1.4) |
| Mass | `vehicle.TotalMass` (a `Vehicle` property, around 279231) | |
| Proper acceleration (body frame) | `vehicle.AccelerationBody` → `KinematicMeasurements.AccelerationBody` (279237) | §2.3 |
| Body rates | `GetBodyRates()` | Freezes the aero estimate while tumbling |
| Environment | `PhysicsEnvironment.InPhysicsRadius`, `AtmosphericDensity`, `SpeedOfSound` (156246-156275) VERIFIED | Gates and cross-checks |
| Camera model | vertical FOV and viewport height, cached by the OnPreRender prefix the frame before (`camera.GetFieldOfView()`, `viewport.Height`) | Feeds `CameraModel` |

**Body model, built once per body and cached by body id:**
- `Mu` and `MeanRadius`.
- Angular velocity: (0, 0, |ω|) in CCF, with |ω| from `IParentBody.GetAngularVelocityCci()` (91208).
- `SeaLevel` = `OceanReference.Level` (Earth: 0 km).
- An `AtmosphereTable` built with `AtmosphereTable.TryBuild`:
  - sample `PhysicalAtmosphere.ComputeConditionsAtAltitude(h)` (155388);
  - speed of sound from `Mixture.ComputeSpeedOfSound(T)` and gamma from `Mixture.ComputeGamma(T)` (5905-5914);
  - 384 nodes up to `Height`. Earth's profile runs to 1000 km in Astronomicals.xml (VERIFIED).
- `TerrainHeight` = `dir => body.GetTerrainHeightFromDirCcf(dir, accurate: false)` (13344 → `Terrain.GetTerrainHeight` 15567, which samples CPU-side heightmaps):
  - wrapped in a try/catch that returns NaN, which the predictor treats as sea level;
  - INFERRED safe off the main thread (research 02 §1.4: the game itself calls terrain search from worker post-work);
  - if a first in-game run shows otherwise, pass `null` (sphere plus sea) and accept tens of metres of impact error.
- `MaxTerrainHeight` = `MaxTerrainHeightApprox` (15529) × 1.1 + 1000 m (the Predict README rule).

Building the atmosphere table costs about 384 `ComputeConditionsAtAltitude` calls once per body (INFERRED: well under 1 ms). Do it on the first snapshot, and log the time it took.

### 2.3 Aero from the game's accelerometer (replaces the probe and the Mach row)

**What the game measures.** VERIFIED by reading:
- `IntegrateVelocityVerlet` sets `measurements.AccelerationBody = ForceBody * TotalMassInv` (157640-157652). That is the proper acceleration: every non-gravitational force over mass, meaning aero, thrust, chutes, buoyancy and contact. Gravity arrives separately as `AccelPhys`.
- The RK8 path sets the same field from its system (157787).
- Substeps are averaged over the frame (160067, 160674).
- The game uses this field for the g-load structural limit (160844).
- The on-rails path instead writes the **gravity** vector into it (161005).

**Estimator.** A new pure class `EarthStream.Predict.AccelerometerAero`, unit-tested offline:
1. Rotate `AccelerationBody` into CCF with body2Ccf to get the aero acceleration `a`, and multiply by mass to get the force `F`.
2. Take q = ½ρ|v|², with ρ from the cached atmosphere table at the snapshot altitude, cross-checked against `env.AtmosphericDensity`.
3. Use the measured bank, `bank = WindAxes.MeasureBank(pos, v, F)`, and the coefficients `(CdA, ClA, CyA) = WindAxes.Decompose(F, q, pos, v, bank)`. Both exist already.
4. **Gates.** Accept a sample only when all of these hold. Otherwise keep the last accepted estimate.
   - `InPhysicsRadius`;
   - q > 50 Pa and |a| > 0.3 m/s² (research 02's drag gate);
   - |a| < 20 g;
   - the drag component -a·u > 0;
   - a rails reading is rejected: |a - g_local| < 0.05·g is the "rails wrote gravity" signature (an INFERRED signature; it is logged so the first run can confirm it);
   - unpowered: no active engine. Detect it by iterating `vehicle.Parts.RocketNozzles` states, as the engine debug overlay does (around 284230); the exact field is to be found at implementation, INFERRED;
   - no chute deployed;
   - body rates below 0.2 rad/s. This is the freeze while flipping or tumbling.
5. **Low-pass:** a first-order filter on CdA, L/D and bank with tau = 5 s. Feed it to `AeroModel(AeroCoefficientRow.Constant(CdA, ClA, CyA), HeldAttitude.FromBodyFlow(flowBody, bank))`.
6. **Before any accepted sample** (above the sensible atmosphere, or at the first snapshot):
   - use the last estimate persisted per craft name (in memory for the session);
   - else a default ballistic CdA = 1.0 × the frontal area of the vehicle's bounding box;
   - mark the snapshot low-confidence, which makes the planner widen the ellipse by `LowConfidenceGrowth`.
7. **Optional later (not v1): a learned Mach row.** Bin accepted (Mach, CdA, ClA) samples as the flight passes through Mach regimes, and build an `AeroCoefficientRow` from the bins seen so far, held constant beyond them. This is pure and needs no game access.

Why this is better than the probe for prefetch:
- It is exactly what the physics just applied.
- It has no side effects. It never calls `AwaitAerodynamics`, never sets KSAero panel poses, and never touches the 1° flow cache. Research 02 ranks those as risk 3.
- It costs nothing.

Its weakness: it describes the current attitude only. The held-attitude assumption is unchanged from research 02. The 2 Hz replan, the dispersion runs and the coarse-first ordering cover it.

### 2.4 Snapshot record

`PredictionSnapshot(State, Body, Aero, Camera, Predictor, Dispersion, Planner, RunDispersion = true) { Tag = (vehicleId, planGeneration) }` already exists; no change is needed.

The mod sets these `PlannerOptions` from the budget in §4.3:
- `MinTexelSize` from the finest shipped level: the catalog's max level, converted with the gnomonic stretch at the impact point;
- `MaxPages` = 2·F_max;
- `MaxPagesPerLevel` = 96;
- `LandingPagesPerLevel` = 40;
- `LandingViewDistance` = 100 m and `MinViewDistance` = 30 m (unchanged).

---

## 3. Worker

- **Thread:** the existing `PredictionWorker`, named "EarthStream.Predict", BelowNormal priority, with `MinInterval` = 0.5 s. It lives in the mod and is created lazily on the first eligible snapshot.
  - Disposed when the predictor or the VT runtime is released, at shutdown, and on predictor fail-soft.
  - Disposing joins the thread for up to 5 s, already implemented. Call it from `EarthStreamMod` unload, not from a render hook.
- **One API addition to `EarthStream.Predict`:** an optional post-processor.
  - The constructor takes `Func<PredictionResult, CancellationToken, object?>? postProcess`.
  - `PredictionResult` gains `object? Payload { get; init; }`.
  - `RunOne` runs it after `Compute` on the worker thread, and publishes `result with { Payload = ... }` only if the run was not cancelled.
  - Exceptions go to `LastError` as today.
  - Unit test: the payload is published atomically with its result, and a cancelled run publishes neither.
- **The post-processor** lives in the mod and is about 20 lines: map each `Predict.TileRequest` to a `Core.ExternalRequest` (copy the Vec3d, texel size, time until needed and radius), then call `PrefetchSet.Build`.
  - Why the worker: 512 requests × a BFS of up to 64 pages, each with `PageGeometry.GetBounds`, is INFERRED to be 1-3 ms. That is fine off-thread but a hitch every 0.5 s on the render thread.
  - `PageSelector` uses `[ThreadStatic]` scratch, and `IPageSource` is documented as safe from several threads (`IPageSource.cs:15`). VERIFIED.
- **`PrefetchSet`:** new, in `src\EarthStream.Core\Residency\PrefetchSet.cs`, pure and immutable.
  - `Entries`: an array of `(PageKey Key, double NeedTime, byte Level, float Proximity, RequestKind Kind)`, sorted by need time, then level.
  - `NeedTime` is absolute: reference time plus the request's time until needed. Ancestors get the same need time.
  - Proximity is in [0, 1]: 1 at the request centre, falling to 0 at the footprint edge. It is computed in the BFS from the angle between the page cap and the point.
  - It also carries `ReferenceTime`, `Sequence`, `ImpactDirection`, `ImpactTime`, `EllipseSemiMajor/Minor`, `LowConfidence`, `Outcome`, `PlannedPages` and `BuildMilliseconds` for telemetry and the window.
  - `Build(IReadOnlyList<ExternalRequest>, double referenceTime, SelectionSettings, IPageSource, int maxPages, CancellationToken)` expands the requests with the existing `AddExternalRequest` into a private `WantedSet`. Keep the most urgent entry per key, cap at `maxPages` coarse level first and then by need time, and sort.
- **Cost:** the README measures about 4-5.6 ms per run for the full pipeline in Release (7 trajectory runs plus the plan), plus 1-3 ms for the expansion, at 2 Hz. That is under 2% of one core at BelowNormal priority. `RunDispersion` stays on.
- **Other sources:**
  - The *stock vacuum impact* (research 02 source C): in v1 it is a fallback and a telemetry cross-check only. When the predictor has `LastError`, returns `NonFinite`, or is off, read `CurrentFlightPlan.Patches[0]` in the postfix. If its `EndTransition == PatchTransition.Impact`, make a one-disc `PrefetchSet` at its end position and time.
  - *AFC plans* (source A): deferred, see §10 Q2.

---

## 4. Ranking against the camera, inside residency

### 4.1 Per-frame merge (main thread, `StreamingEngine.Tick`)

New signature: `Tick(in StreamingView view, in PrefetchInput prefetch)`, where `PrefetchInput(PrefetchSet? set, double nowSim, double simSpeed)`. `TickIdle` takes the same argument. Order of work in `Tick`:

1. `_wanted.Clear()`.
2. Camera selection, exactly as today, but with the camera budget from §4.3.
3. `PrefetchMerger.AddTo(_wanted, set, nowSim, simSpeed, latencyEstimate, settings)`, a new pure Core class. For each entry:
   - `slack = (NeedTime - nowSim) / max(simSpeed, 1e-3) - latencyEstimate` (wall seconds).
   - Skip the entry if `NeedTime < nowSim - 2 s` (the vehicle has passed it) or if `slack > LeadSeconds` (120). A coarse level of L12 or below is never skipped for lead; it is cheap, and research 02 says to cut by level, not area.
   - `priority = new PagePriority(max(0, slack), level, (float)(MaxPixelsPerTexel × Proximity × 0.999))`. The screen-error proxy is always below a camera leaf's error at the same due bucket, so the camera wins ties, both in load order and in the capacity cut.
   - `WantedSet.Add` keeps the more urgent priority. A page wanted by both lanes is therefore treated as a camera page.
4. **Keep-alive (anti-flicker).** The merger keeps a small dictionary from key to (last plan sequence it appeared in, last need time). Pages that drop out of a new plan stay wanted for 3 s of wall time at their old priority. This is cheaper than planner-side hysteresis and kills edge-page churn when the landing disc moves by a few metres per replan. `RequestPlanner.ShouldReplan` stays available, for gating log lines.
5. `_residency.Update(_wanted)`, then `Clip.Update(...)` (§5).

The cost is about 500-700 dictionary operations per frame (INFERRED under 0.1 ms). `latencyEstimate` is an exponential moving average, kept by `ResidencyManager`, of the wall time from first request to upload. It starts at 0.5 s.

### 4.2 Priority semantics (time to arrival, then level, then distance)

| Key | Camera page | Prefetch page |
|---|---|---|
| Due (0.5 s buckets) | 0 | slack = time until the predicted camera reaches the distance where this level is needed, minus latency. The planner already turns closest-approach distance into the level and its need time: the track ladder plus the landing disc (`RequestPlanner`) |
| Level (load order) | coarse first | coarse first: each area's coarse levels before its fine ones |
| Screen error (cut order) | actual px | ≤ 1 × Proximity: the core of a disc before its rim |

The result is earliest-deadline-first between lanes. A prefetch page whose deadline has arrived competes as a camera page would, but loses ties.

### 4.3 Budget split (pool slots)

Let C = `StreamingCapacity` (pool minus pinned; about 980 today with poolPages 1024).

- **Predictor ceiling** F_max = round(`predictShare` × C), with `predictShare` default 0.35. The upper end of research 02's 0.25-0.35 band, because the landing disc needs room.
- **Adaptive floor** F_t = min(F_max, the number of entries in the current set with slack ≤ LeadSeconds).
  - F_t is 0 when no plan is live, so the camera gets everything back.
  - It moves at most 32 pages per second, so the camera's threshold does not pump.
- **Camera budget** = C - H - F_t, with H = 64 slots of hysteresis and transition reserve. The result is passed through `SelectionSettings.MaxPages` via a variant of `FitSelection` that takes the extra reserve.
- **Sizing check, poolPages 1024:**
  - F_max is about 343.
  - The landing disc is 8 levels (L11..L18) × 40 pages = 320, plus about 20 track and ancestor pages, so it fits.
  - The camera then keeps about 570 pages against today's `cameraPages` 640.
  - A pool of 1536 would let the camera keep 640 with the predictor active. This is decision 3 in the overnight report, still open.
- **Over-asking is intended.** The plan may hold up to 2·F_max entries. The capacity cut in `ResidencyManager.Update` admits by importance (due first), so later-due pages wait their turn.

### 4.4 The IO lane: no-harm for the camera

**The problem:** `ResidencyManager` skips new requests once 256 are outstanding (`ResidencyManager.cs:354`). If prefetch pages fill that budget, a new camera page waits up to `CancelAfterFrames`. The loader's own queue does displace by priority (`PageLoader.cs:127-130`), but residency never gets that far.

**Fix:** new pure Core logic in `ResidencyManager`.
- Count outstanding requests whose priority has DueSeconds > 0. Those are the prefetch lane.
- Admit a new prefetch request only while that count is below `MaxPrefetchOutstanding`, default 128, half of 256.
- Camera requests (due 0) may always take a slot. When the total is full, they **cancel the least urgent outstanding prefetch request**, mirroring the loader.
- Uploads need no change. They are taken most-urgent first within `UploadsPerFrame` (16), so camera pages already go first.

### 4.5 Eviction

Unchanged: "a wanted page is never evicted unless it falls below the capacity cut". Prefetch pages are wanted every frame while they are in the plan or the keep-alive, so they are protected within the lead horizon. Pages behind the vehicle drop out of later plans and become normal LRU candidates after `HysteresisFrames`. This is research 02's "evict behind the vehicle first", for free.

### 4.6 Time warp

- `due` divides by the sim speed, so a 4× warp brings deadlines 4× closer in wall time.
- Above `predictMaxWarp` the predictor pauses (§2.1), and the last set ages out after 5 s.
- At 1× nothing special happens.

---

## 5. Multi-face clip stacks

### 5.1 Problem

The camera selection already walks all six faces (`PageSelector.Traverse` pushes six roots), so pages on other faces get selected and loaded. But:
- only face slot 0 gets tables;
- the block writer turns the VT off when the viewport's anchor face is not the clip face;
- the shader returns stock unless `faces.x == anchorFace`.

So near a face edge, and from orbit, the other faces draw stock. Today only face 3 has data, which is why this has not been visible. The global layer (M5) makes it visible everywhere.

### 5.2 Options

| Option | Shader | CPU | Precision | Cost | Verdict |
|---|---|---|---|---|---|
| A. Camera face plus neighbours: 3 slots, windows at every level | Pick the face from the direction, then map face → slot from `faces.xyz` | Windows on 3 faces | Anchored on faces the anchor faces | 3× today's table updates (up to about 2.4 ms per frame worst case at 0.81 ms per 14 tables) unless gated | Good near edges and corners; far views lose faces 4-6 |
| B. Per-face tables (6 × 14) | Choose the table by the fragment's face | Windows on 6 faces | Same | 6×; 84 layers | Wasteful: fine windows on far faces are never addressable |
| **C. Hybrid (recommended)** | A for L7..L18 on 3 face-agnostic slots; whole-face tables for L5 and L6 on all 6 faces | Windowed tables only on slots whose window is visible and wanted | Anchored where the anchor faces the plane; else fp32 direction capped at L12 | +12 small layers (16 KiB each, rarely dirty); slot tables updated only when gated valid | Covers corners up close and the whole globe from far out |

Whole-face L5 (32×32) and L6 (64×64) windows already equal the face (`PageTableWindow.CenteredOn` returns `FullFace` when 2^L ≤ size, `PageTable.cs:92-95`, VERIFIED). They need no origin slots, only fixed table layers.

### 5.3 CPU side (`ClipStack`)

**Tables.**
- Keep layers 0..41 as today: (level - 5) × 3 + slot.
- Add layers 42..53 as whole-face tables: `42 + (level - 5) × 6 + face` for L5 and L6.
- Slot tables for L5 and L6 stay invalid, and the shader uses the whole-face ones.
- `TableCount` becomes 54, and `VtGpu` sizes the R32_UINT image from it. That is about 864 KiB, against 672 KiB today.

**Slot assignment, once per frame from the main camera nadir (face A, u, v):**
- Slot candidates: A, the neighbour across the nearer u edge (u < 0.5 → the u = 0 edge, else u = 1), and the neighbour across the nearer v edge.
- Edge adjacency comes from a 6×4 table, derived once and unit-tested by walking directions over each edge.
- The assignment is sticky: a face already in some slot keeps that slot. When the nadir crosses from A to B, B is usually already in a slot, so nothing is rebuilt; only which face is "primary" for the window centres changes.
- A face entering a slot gets `Invalidate` and a full rebuild of its 12 tables, about 2.2 ms once (INFERRED from 2.62 ms per 14).

**Window centre on a non-primary slot face:** project the nadir direction onto that face's plane and clamp uv to [0, 1]². The window then hugs the shared edge, or the corner.

**Validity gate, which keeps the cost proportional to need.** Slot s at level L is updated, and marked valid, only if both hold:
- the window's bounding cap intersects the camera's horizon cap (`PageSelector.HorizonAngle`);
- this frame's wanted set has a page on that face at level L or finer. Track `maxWantedLevelByFace[6]` while merging camera and prefetch pages.

Otherwise it is invalid and costs nothing. Away from edges, slots 1 and 2 are invalid at every level, and the per-frame cost equals today's.

**Prefetch pages on faces outside the slots** are still resident in the pool. They become drawable once the camera nadir is near enough for a slot window to cover them. Drawing needs the camera nearby anyway, so the prefetch value is unchanged.

### 5.4 Shader side (`EarthStream.glsl`)

Per fragment:

1. `delta = EsAnchoredDelta(v, inWorldPosition)` (unchanged) and `dir = v.anchorDirHi + delta` in fp32.
   - Take `dDeltaDx = dFdx(delta)` and `dDeltaDy = dFdy(delta)` before any per-fragment branch. These replace `dFdx(c.uvDelta)`.
2. `face = major axis of dir`, the same comparisons as `DirectionToCubemap` (SamplingFunctions.glsl:195-230, VERIFIED).
   - A fragment within about 1e-7 of an edge may pick either face. Both are correct because gutters carry the neighbour's data (format.md §2).
3. **Anchored uv, when bit `face` of the new valid mask is set** (published only when dot(anchorDir, axis_face) ≥ 0.2):
   - `uvDelta = CubemapUvDelta(v.anchorDirHi, delta, face)` (PrecisionFuncs.glsl:203, VERIFIED);
   - the anchor uv hi/lo come from the per-face slot;
   - page indices use the existing exact hi/lo split (`EsTableEntry`).
   - The 0.2 threshold matches the current `inFront` constant and bounds |p/q| ≤ 5 on that plane.
4. **Otherwise the plain fp32 path:** `uv = DirectionToCubemap(dir, face)`, and the level is clamped to ≤ `ES_ABS_MAX_LEVEL` = 12.
   - fp32 uv spacing near 1 is 6e-8. An L12 texel is 1/(240·4096) ≈ 1.0e-6 uv, so the error is at most 0.06 texel.
   - Such fragments are at least about 23° (about 2600 km) from the anchor, because the anchor is more than 78° from that face's axis and every point of the face is within 54.7° of it. They never want finer than about L8 at 1080p (INFERRED).
   - The game takes the same fallback: `CubemapAnchorIsUsable` → plain direction (SamplingFunctions.glsl:408-409, VERIFIED).
5. **Derivatives per face:** `duvdx = CubemapUvDelta(dir, dDeltaDx, face)` and likewise for y. This is the gnomonic Jacobian applied to the direction derivative, using the same small-difference formula. The mip choice therefore stays continuous across face edges, with no 2×2 quad that straddles two faces getting a huge footprint.
6. **Table choice:**
   - L5 and L6: the whole-face table for `face`.
   - L7..L18: slot = 0, 1 or 2 where `faces[slot] == face`. With no slot, the loop stops at L6, so far faces get coarse imagery.
   - `EsTableEntry` gains a `table` argument instead of the hard-coded slot-0 index.
   - Fade-parent lookups and the L6 colour-match lookup use the same face and path.
7. **Remove** the `int(faces.x + 0.5) != v.anchorFace` early-out at `:339`. On the CPU, remove the `vt.Face == anchor.Face` condition at `ParamsBlock.cs:102`; the VT flag is now just `vt.Ready`.

### 5.5 Parameter layout v3

| Slot | Content |
|---|---|
| 13 | xyz: face of slot 0/1/2 (-1 = none); w: opacity (unchanged meaning, but the slots are face-agnostic now) |
| 14 | x: valid-face bitmask for the anchored path (an exact small integer as float); y: `ES_ABS_MAX_LEVEL`; zw: reserved |
| 16..57 | Clip origins of slot tables (unchanged indexing) |
| 58..63 | Anchor uv on face f's plane for f = 0..5: xy hi, zw lo (written per viewport by `ParamsBlock`, computed in double from that viewport's anchor) |

`LayoutVersion` becomes 3. ShaderCheck already checks the ES_* defines against `ParamsLayout`, so a mismatch fails the offline gate. Whole-face tables need no origins.

### 5.6 Viewports

Each viewport has its own anchor (its camera's nadir). With per-face anchor uv, a second viewport gets imagery wherever the main camera's slot windows or the whole-face tables cover its fragments. This fixes the "other viewports draw stock if their anchor is on another face" case. The clip windows still follow only the main camera.

---

## 6. Telemetry and debug UI

- **`[predict]` keys in mod.toml.** These are new keys in the `[EarthStream]` table, each optional:
  - `predict = true`
  - `predictShare = 0.35`
  - `predictLeadSeconds = 120`
  - `predictMaxWarp = 10`
  - `predictDispersion = true`
  - `predictTelemetry = false`
  - `faceSlots = 3` (1 restores today's behaviour, as an escape hatch)
- **Window:**
  - the predictor state (off, idle, running or failed, plus the reason);
  - the last run in ms and its outcome;
  - impact lat/lon and T-impact, with ellipse axes and a LOW-CONF flag;
  - plan pages, wanted pages, resident pages, F_t and the camera budget;
  - prefetch outstanding;
  - the per-face slot map.
- **Telemetry file**, only when `predictTelemetry = true`: JSON lines in the game's log folder, named `EarthStream-telemetry-<yyyyMMdd-HHmmss>.jsonl`. `run-windowed.ps1` already copies game logs into the run folder. If the folder path is not resolvable, fall back to `Log.Info` lines prefixed `[EarthStream.Prefetch]`. The records:
  - `snap` (2 Hz):
    - sim time, wall time, vehicle id;
    - CCF position and velocity, mass;
    - accelerometer CCF, q, accepted or rejected plus the reason, estimated CdA/ClA/bank;
    - sim speed.
  - `plan` (each new result):
    - sequence and reference time, outcome;
    - impact time, lat/lon and surface height;
    - ellipse axes, low-confidence flag;
    - request count, page count, compute and expansion ms.
  - `res` (one record per upload or eviction, for levels ≥ 11 only): sim time, wall time, key in hex, the event (up or ev), and whether it was in the current prefetch set. This lets the analyser rebuild the residency of *any* page at *any* time. At 2 Hz there are a few thousand lines per run.
  - `frame` (1 Hz):
    - wanted count, over-capacity, deferred;
    - outstanding total and prefetch;
    - camera budget, F_t, tick ms;
    - the camera nadir's wanted level against its resident level.
  - `nadir` (2 Hz): the camera's finest wanted page under the nadir, classified as one of:
    - **sharp**: resident when first wanted;
    - **late**: planned earlier, resident only after it was wanted;
    - **never-predicted**: not in any plan before it was wanted;
    - **no-data**.

    This is research 02's day-one telemetry. A pure `PrefetchTelemetry` class keeps a key → first-planned-time map, LRU-bounded at 16k entries.

---

## 7. Tests

### 7.1 Offline: added to the gate

**`tests\EarthStream.Predict.Tests`:**
- `AccelerometerAero`:
  - synthetic forces from known CdA/ClA/bank are recovered within 1%;
  - each gate rejects its case: low q, powered, a rails reading equal to gravity, high body rate, a negative drag component;
  - the low-pass has tau = 5 s;
  - the fallback ballistic coefficient is used before the first accepted sample.
- The suborbital/periapsis gate.
- The `PredictionWorker` post-processor: atomic publication; a cancelled run publishes nothing.

**`tests\EarthStream.Core.Tests`:**
- `PrefetchSet.Build`:
  - absolute need times;
  - ancestors included with the same need time;
  - walks up to existing pages;
  - the cap is cut coarse level first, then by need;
  - proximity falls towards the rim;
  - deterministic;
  - safe from two threads at once.
- `PrefetchMerger`: the slack formula with sim speed, the lead skip (but never for ≤ L12), the stale drop, the 3 s keep-alive, and that the camera wins ties.
- The budget: F_t ramps at 32 per second; the camera budget = C - H - F_t; no plan gives F_t = 0.
- The lane cap: fill with 300 prefetch requests, then ask for 50 camera pages. All 50 are requested in the same frame, and the least urgent prefetch requests are cancelled.
- `ClipStack` multi-slot:
  - edge adjacency table round trip;
  - nadir near an edge or a corner gives the expected slots;
  - sticky slots: crossing the edge does not rebuild;
  - the gate makes slot tables invalid away from edges;
  - whole-face L5/L6 contents match the pool;
  - a pure lookup helper agrees with a from-scratch rebuild over 6000 random lookups near edges.

**`tools\ShaderCheck selftest`, new checks:**
- **Multi-face addressing, fp32 replay** of the new shader functions, statement by statement, like the existing VT replay:
  - anchors at a face centre, 1 km from an edge, at a cube corner, and 3000 km from an edge;
  - 10k fragments within 0-500 km of edges and corners;
  - expected: 0 wrong pages, except fragments within 1e-6 uv of an edge, where either face is accepted;
  - the projected derivatives match finite differences within 1% away from edges and stay finite on edges;
  - the absolute path never exceeds L12.
- All 4 Planet.frag variants still compile through the game's shaderc. The ES_* defines match layout v3.
- **Full-engine prefetch replay on the real `D:\KSAData\pyramid`:**
  - **Truth:** a 40 km drop onto Starbase, generated with `EarthStream.Predict` itself, using CdA from a constant row. The predictor is fed a 15% drag error, which it must correct from noisy "accelerometer" samples.
  - **Setup:** the camera is fixed 80 km away; 60 frames per sim second; real IO threads.
  - **Pass:**
    - every L11..L18 page with data within the actual-impact disc radius r_L = min(300 m · 2^(18-L), 5 km) is resident by T-10 s, at ≥ 95% per level;
    - the camera's own wanted pages are resident in steady state, the same as in a no-predictor run;
    - `OverCapacity` is 0 on average.
  - **The control** (predictor off) is printed for comparison and is not gated.

### 7.2 In game: driver scenarios

**Driver additions** (`src\EarthStream.Driver`, pure core with `FakeGameHost` tests). An optional `flight` block per scenario:

```json
"flight": {
  "start": { "lat": 25.99, "lon": -97.16, "altM": 40000, "east": 0, "north": 0, "up": 0 },
  "attitude": "keep",
  "camera": { "mode": "pose", "pose": { "lat": 26.2, "lon": -97.9, "alt": 25000, "heading": 110, "pitch": -15 } },
  "trackHz": 2,
  "endWhen": { "aglBelowM": 3, "vehicleLost": true },
  "timeoutSeconds": 420,
  "shots": [
    { "name": "agl-10km", "aglBelowM": 10000 },
    { "name": "impact-first-frame", "afterImpact": true, "relativePose": { "alt": 120, "heading": 270, "pitch": -35 }, "warmFrames": 1 },
    { "name": "impact-warm", "afterImpact": true, "relativePose": { "alt": 120, "heading": 270, "pitch": -35 }, "warmFrames": 120 }
  ]
}
```

The `start` velocity is ENU in CCF, so (0, 0, 0) means at rest relative to the ground.

New `IGameHost` members:
- **`LaunchVehicle`.** Uses only game APIs, all VERIFIED to exist:
  - r_ccf = (R + alt)·dir(lat, lon), and v_ccf from ENU;
  - r_cci and v_cci via `GetCcf2Cci(t)`, with v_cci = R(v_ccf + ω×r_ccf), the frames `GetInitialKinematicStateForLocation` uses (284117-284130);
  - `Orbit.CreateFromStateCci(body, t, r_cci, v_cci, color)` (128360);
  - `InputEvents.TeleportInputBuffer.Add(new TeleportInputData { Vehicle, Orbit, Body2Cce = null, BodyRates = ω_body })` (89745, 90421 → `Vehicle.Teleport` 281098).
- **`SampleVehicle`:** time, lat/lon, altitude, AGL, CCF velocity, AccelerationBody, and a lost/destroyed flag. `Program.ControlledVehicle` changes or the camera follows a `WreckageMarker` (12060).
- **`FollowVehicle(distance, pitch)`:** `Program.SetCameraMode(CameraMode.Orbit)` plus `camera.SetFollow(vehicle, false, changeControl: false, alert: false)` (199138, 12068).
- **Relative poses after impact:** reuse `CameraPose.Apply` (12383) at the detected impact lat/lon.

Results: `driver-result.json` gains `flight.track[]`, `flight.impact` (time, lat, lon, how it was detected) and the shots.

**Analyser:** `tools\prefetch_report\prefetch_report.py`, Python 3 in the venv, with pytest on synthetic logs. Inputs: a run folder, plus an optional control run. Outputs `report.json` and PNG charts:
- predicted impact error against time to go;
- the fraction of snapshots whose ellipse contains the actual impact;
- the coverage C_L(t) of disc(actual impact, r_L) at each level against time to go, rebuilt from the `res` events;
- nadir class counts;
- the tick-time percentiles;
- the sharpness ratio, variance of the Laplacian, of `impact-first-frame` against `impact-warm`.

**Scenarios.** Each is about 35 s of boot plus a sun warp plus the flight. Per CLAUDE.md, each run needs Oliver's approval; today's standing approval covers the test profile via the two scripts. `predictTelemetry = true` is set in the deployed mod.toml for all four.

| Scenario | Setup | Pass criteria | Time |
|---|---|---|---|
| `prefetch-drop` (gate) | Vehicle at rest relative to the ground at 40 km over Starbase.<br>Aim offset (Coriolis plus drag drift, a few hundred m) computed offline with `EarthStream.Predict` so the nominal impact is near OLM-A. It must stay well inside NOAA coverage (L18 bbox about 5.8 × 3.6 km) and NAIP (about 6.6 × 8.4 km); coverage.json VERIFIED.<br>Observer camera at 25 km altitude, about 80 km west, looking at the site: its own wanted level there is about L9-L10, so every L11+ page at the impact comes from the predictor.<br>About 150 s of flight (INFERRED: ballistic coefficient about 500 kg/m², free fall to about 20 km, then about 150 m/s near the ground) | Predicted impact error ≤ max(1 km, 2% of range) from T-60 s, and ≤ 200 m at T-10 s.<br>Ellipse containment ≥ 80% after the first 30 s.<br>C_L(T-10 s) ≥ 95% for L11..L16 and ≥ 80% for L17..L18 where data exists.<br>Tick p95 ≤ 1.5 ms; no persistent over-capacity.<br>`impact-first-frame` sharpness ≥ 0.9 × warm. | about 5 min |
| `prefetch-drop-control` | The same with `predict = false` | Not gated. The report shows the A/B delta. Expected: C_L at T-10 s near 0% for L11+, and a blurry first frame | about 5 min |
| `prefetch-entry-chase` | 120 km altitude, about 350 km east over the Gulf, about 1.8 km/s westward, flight-path angle about -12°. Exact numbers from the offline aim so the nominal lands within about 20 km of Starbase.<br>Chase camera.<br>Shots at 40 km, 10 km, 2 km and 300 m AGL, plus impact first and warm | Error at T-60 s inside the ellipse; ≤ 300 m at T-10 s.<br>C_L(T-10 s) ≥ 90% at levels with data.<br>Nadir "late" no worse than the control by more than 10%.<br>Judge the screenshots by eye for level pops | about 7 min |
| `face-edge` | Synthetic layer `test_faceedge`, baked under `D:\KSAData\pyramid-test\`. It straddles the face 3 / face 4 edge near 45° N, 90° W: L5..L9 over ±5°, L10..L13 in a 60 km strip, with lat/lon grid lines and a per-face tint.<br>Point `pyramid` at that root in the deployed mod.toml.<br>Poses: 2000 km nadir on the edge; 300 km and 50 km oblique across the edge; 300 km near the 0/3/4 corner (35.26° N, 45° W) after adding a corner patch.<br>Debug views `level` and `faceuv` | Grid lines continuous across the edge, no stock strip, no seam or blur line along the edge, and the level heat continuous.<br>Then repeat the `starbase-descent` scenario for regressions | about 4 min |

The control and the gate share the aim, so their impacts coincide to within the run's stochastic drift.

**If the vehicle runs on rails while the camera is far away** (unknown; risk 4), `snap` records will show accelerometer rejections with the rails signature. The fallback is to move the observer to about 30 km horizontal distance: its wanted level at the site is about L11, and the gate moves to L12+.

---

## 8. Implementation plan (files)

| Phase | Files | Gate |
|---|---|---|
| P1. Pure code | Predict: `AccelerometerAero.cs`, `Suborbital.cs`, the post-processor in `PredictionWorker.cs`.<br>Core: `Residency\PrefetchSet.cs`, `Residency\PrefetchMerger.cs`, `Residency\PrefetchTelemetry.cs`, lane cap and latency EMA in `ResidencyManager.cs`, camera-budget reserve in `FitSelection`.<br>Tests in both test projects | Offline gate |
| P2. Mod wiring | `src\EarthStream\Predict\PredictorRuntime.cs`: Harmony postfix, snapshot builder, body cache, worker lifecycle, local fail-soft, stock-impact fallback.<br>`EarthStream.csproj` references `EarthStream.Predict` and copies `EarthStream.Predict.dll` into `mod\`, beside Core, so the resolver for `EarthStream.*` covers it.<br>`StreamingEngine.Tick(view, prefetch)`; `VtRuntime.Frame` passes `PredictorRuntime.CurrentInput()`.<br>Config keys, `DebugWindow` lines, telemetry writer.<br>ShaderCheck prefetch replay (link `StreamingEngine.cs` as today, plus a `ProjectReference` to Predict) | Offline gate, then `prefetch-drop`, `prefetch-drop-control`, `prefetch-entry-chase` (3 runs, about 17 min) |
| P3. Multi-face | `ClipStack.cs` (slots, whole-face tables, gate), `VtGpu.cs` (54 layers), `ParamsLayout.cs` and `ParamsBlock.cs` (v3, per-face anchor uv, VT flag), `EarthStream.glsl` (§5.4), ShaderCheck replay.<br>Baker: synthetic `test_faceedge` layer (`tools\baker`, pytest) | Offline gate, then `face-edge` plus a `starbase-descent` regression (2 runs, about 8 min) |

- P3 touches no P1/P2 files except `StreamingEngine.cs`, where `Clip.Update` gains the per-face wanted levels. It can run in parallel with P1 and P2 on another agent; merge P3 after P2.
- The driver additions (§7.2) go with P2.
- The analyser goes with P2.

---

## 9. Risks, ranked

1. **The accelerometer meaning is INFERRED from reading.** The rails path writes gravity (161005), and contact, buoyancy, chutes and thrust all leak in. Mitigations: the gates in §2.3, logged rejection reasons, and the low-confidence fallback. The first `prefetch-drop` run confirms it: CdA should be steady while q grows.
2. **The held attitude is wrong during a tumble, flip or burn.** The impact then moves by kilometres between replans. Mitigations: freeze on body rate, the dispersion ellipse, coarse-first ordering, and the keep-alive. This is research 02 risk 4, unchanged.
3. **The camera budget gets smaller while a plan is live.** Up to about 340 fewer camera pages with a pool of 1024, so the camera's threshold relaxes and the far field goes slightly softer. Mitigations: the adaptive floor (0 without a plan, ramped), and the open VRAM decision. With a pool of 1536 it vanishes.
4. **Driver flight set-up is untested.** Unknowns:
   - whether `TeleportInputData` with an in-atmosphere Orbit starts the vehicle in physics (not landed, not on rails);
   - whether a vehicle far from the camera is still simulated with drag;
   - how destruction hands the camera to a `WreckageMarker`.

   Mitigation: the first run logs `snap` and `track`, with the 30 km observer fallback.
5. **Terrain lookups off the main thread** are INFERRED safe. Fallback: `TerrainHeight = null` (sphere plus sea, tens of metres of error at Starbase's 0-15 m relief).
6. **Multi-face edge artefacts.**
   - Fragments right on an edge switch faces in fp32. That is harmless with real gutters, but the synthetic layer must bake gutters through the neighbour face as format.md requires.
   - Projected derivatives remove the mip blow-up. ShaderCheck replays both.
7. **Layout v3 must change C# and GLSL together.** ShaderCheck's define check catches a mismatch offline. An old deployed `EarthStream.glsl` with a new DLL fails the version check in `EsLoadView` and draws stock, which is fail-safe.
8. **Postfix contention with AFC on `ApplyVehicleSolvers`.** It is cheap and isolated, but an exception in our postfix must never reach Harmony's chain: catch it locally.
9. **Little visible gain at today's data scale** (see §0). The isolation gate measures the mechanism. Do not judge M5b by the chase screenshots alone.
10. **Warp and time base.** Plans use sim seconds and residency uses wall seconds. Dividing by the sim speed is correct only while the speed is steady. A warp change between plans makes priorities wrong for up to 0.5 s, which is harmless.

## 10. Questions for Oliver (only ones that change the plan)

- **Q1. VRAM.** Raising the default `poolPages` from 1024 to 1536 (about 520 MiB) would let the predictor run without shrinking the camera budget. Keep 1024 and accept a slightly softer far field during descents, or raise it? (This is overnight-report decision 3, still open.)
- **Q2. AFC plans as a source.** Research 02 §1.5 had EarthStream read AFC's `PlannedTrajectories` by reflection. Under rule 1 that binding would be written from scratch against AFC's public layout, and no KSAStarship bridge code would be reused. Is reading AFC's public API from EarthStream acceptable, or should EarthStream stay independent of AFC entirely? v1 works without it.
- **Q3. Synthetic test layer.** Is a procedural `test_faceedge` pyramid under `D:\KSAData\pyramid-test\` acceptable for the multi-face test until real data exists on a second face (M5 global)? It is small: mostly constant-colour pages plus a thin detailed strip.

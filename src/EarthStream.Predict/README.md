# EarthStream.Predict

The pure (game-free) trajectory predictor and prefetch planner from research 02 §1.4-1.7. The mod copies game state into these records on the main thread. Everything here then runs on a background thread and is unit-tested offline (`dotnet test tests/EarthStream.Predict.Tests`).

## Pipeline

1. **Snapshot** (`PredictionSnapshot`), built by the mod:
   - `VehicleState`: absolute time, CCF position and velocity, mass.
   - `BodyModel`: Mu, MeanRadius, angular-velocity vector, optional sea level, `AtmosphereTable`, terrain delegate and max terrain height.
   - `AeroModel`: an `AeroCoefficientRow` (CdA/ClA/CyA in m² against Mach), a `HeldAttitude` (bank, plus the flow direction or AoA the row was built for), and scale factors.
   - `CameraModel`: vertical FOV, viewport height and SSE threshold.
2. **`TrajectoryPredictor.Predict`**:
   - 3-DOF point mass in CCF: point-mass gravity, Coriolis and centrifugal terms.
   - Wind-axis aero: `q·(-CdA·u + ClA·lift(bank) + CyA·u×lift)`. The air co-rotates, so the air-relative velocity is the CCF velocity.
   - Bank is measured from the vertical plane, which vanishes on a vertical path. Lift and side force therefore fade smoothly to zero within 5° of vertical (`WindAxes.VerticalFade`). Without the fade, lift held against the motion (bank near 180°, a booster on final descent) flips at vertical and the integrator chatters.
   - Integrator: Dormand-Prince 5(4) with error control. The step is also capped by altitude/speed and by air or vacuum.
   - Surface: terrain or sea, whichever is higher. Near the ground the step's Hermite interpolant is marched every 100 m (research 02 §1.4), then bisected, so ridges are not tunnelled.
   - Outcome `NonFinite` means the equations produced NaN even at the smallest step, usually a NaN in the coefficient row. Log it once.
   - Returns `TrajectoryResult`: samples (t, pos, vel, altitude, Mach, q) and `ImpactPoint`. All times are absolute.
3. **`DispersionAnalysis.Run`**: nominal plus drag ±20%, lift ±20% and bank ±15°. The lift and bank runs happen only when `AeroModel.HasLateralForce`, which honours `LiftScale` and `SideScale`.
   - Returns `ImpactEllipse`: semi-axes in metres including a margin of max(2% of range, 1 km), with tangent axis vectors, centred on `Anchor`.
   - Runs that never land are counted in `NonImpactingVariants`. If the nominal misses but some variants land, the ellipse is fitted to those (`CentredOnNominal = false`). Either case sets `IsLowConfidence`.
4. **`RequestPlanner.Plan`** returns a bounded list of `TileRequest(direction, texelSize, radius, timeUntilNeeded, weight, source)`:
   - **Track points:** texel = closest-approach distance × `CameraModel.TexelPerMetre`. Needed from the first time the path comes that close. Each point also gets a short ladder of coarser levels with earlier need times.
   - **Landing disc:** texel ∝ distance from touchdown. A level that is needed out to distance d covers at most `LandingUncertaintyFactor`·d of the ellipse beyond d, so coarse levels span the whole ellipse and fine ones only the core. Each level is then fitted to `LandingPagesPerLevel`.
   - **Ellipse collapse:** under `CollapseTimeToImpact` (60 s) to impact, or with `CollapseEllipse` set (an AFC plan), the landing disc ignores the ellipse. A low-confidence ellipse is widened by `LowConfidenceGrowth`.
   - **Merging and trimming:** same-level requests are merged. Then the list is cut coarse level first, soonest first within a level, against `MaxRequests`, `MaxPagesPerLevel` (256) and `MaxPages` (4096). The page counts are an upper bound on the union of each level's discs, and `RequestPlan.EstimatedPages` reports it. On a long entry this makes the plan a rolling horizon, and later replans fill in the rest.
   - `MinTexelSize` defaults to 0.2 m (format.md L18). The mod should set it from the finest level it actually ships.
   - `Plan` takes a cancellation token; a cancelled plan is empty.
   - `RequestPlanner.ShouldReplan` gives the 25%-of-ellipse hysteresis.
5. **`PredictionWorker`**:
   - One BelowNormal background thread.
   - `Submit` is latest-wins.
   - Runs are spaced by `MinInterval`.
   - `Latest` is published atomically.
   - `LastError` catches exceptions and never throws into the game.
   - `CancelCurrent` and `Dispose` cancel the run in flight.
   - `PredictionWorker.Compute` is the same pipeline, run inline.

## Integration notes

- **Atmosphere:** build it once per parent body with `AtmosphereTable.TryBuild(h => sample(PhysicalAtmosphere.ComputeConditionsAtAltitude(h), Mixture), Height, out table, out error, 384, temperatureCorners)`. On failure, log once and use no atmosphere. `Build` throws on a bad height or a throwing sampler. Bad samples are repaired: a NaN or negative density becomes vacuum, and a NaN temperature, speed of sound or gamma copies its neighbour. Altitude is above MeanRadius and clamped at 0, and the table is vacuum at or above `Height`, as in the game.
- **Max terrain height:** above `MaxTerrainHeight + TerrainMargin` no terrain is looked up, so pass a conservative bound: the game's `MaxTerrainHeightApprox` (KSAsource.cs:15529) plus a safety margin (say 10% and at least 1 km).
- **Live probe to coefficients:** use `WindAxes.MeasureBank(pos, airVel, F)` and `WindAxes.Decompose(F, q, pos, airVel, bank)`. Bank 0 means lift points up in the vertical plane; positive bank rotates lift to the right (velocity × up).
- **Terrain delegate:** it is called from the worker thread. It must be thread-safe, or the mod must pass `null` and handle terrain itself. A NaN height falls back to sea level or the mean sphere, and an exception fails only that run.
- **Converting requests to pages:** turn each request into page keys with the cube mapping from docs/format.md. Pick the level whose texel is no coarser than `TexelSize` and cover the disc of `Radius` around `Direction`.
- **Performance:** in Release, warmed up, a 20-minute lifting entry (~480 steps) takes about 0.3-0.6 ms. The full pipeline (7 runs plus the plan) takes about 4-5.6 ms, of which the plan is about 1 ms. Set `RunDispersion = false` to skip the 6 extra runs.

using EarthStream.Predict;
using static EarthStream.Predict.Tests.Fixtures;

namespace EarthStream.Predict.Tests;

public class PredictorTests
{
    [Fact]
    public void Vacuum_ballistic_arc_matches_kepler_on_a_still_sphere()
    {
        // 100 km up, 6 km/s, 2 degrees below horizontal: a suborbital arc of a few thousand km.
        VehicleState start = EntryState(100_000, 6000, -2);
        BodyModel body = VacuumEarth(rotating: false);

        TrajectoryResult result = TrajectoryPredictor.Predict(start, body, AeroModel.None);
        (double tof, Vec3d expected) = KeplerReference.SphereImpact(start.Position, start.Velocity, EarthMu, EarthRadius);

        Assert.Equal(TrajectoryOutcome.Impact, result.Outcome);
        ImpactPoint impact = result.Impact!.Value;
        Assert.InRange(impact.Time - start.Time - tof, -1e-3, 1e-3);
        Assert.True(Vec3d.Distance(impact.Position, expected) < 2,
            $"impact off by {Vec3d.Distance(impact.Position, expected):F2} m (tof {tof:F1} s)");
    }

    [Fact]
    public void Vacuum_arc_in_the_rotating_frame_matches_kepler_rotated_into_ccf()
    {
        // The same physics seen from the body-fixed frame: Coriolis and centrifugal terms must reproduce the
        // inertial conic once the impact is rotated back by the body's turn during the flight.
        VehicleState start = EntryState(150_000, 5500, 1, time: 0);
        BodyModel body = VacuumEarth(rotating: true);
        Vec3d omega = body.AngularVelocity;

        TrajectoryResult result = TrajectoryPredictor.Predict(start, body, AeroModel.None);
        Vec3d inertialVelocity = start.Velocity + Vec3d.Cross(omega, start.Position);
        (double tof, Vec3d inertialImpact) = KeplerReference.SphereImpact(start.Position, inertialVelocity, EarthMu, EarthRadius);
        Vec3d expectedCcf = Vec3d.RotateAbout(inertialImpact, Vec3d.UnitZ, -EarthOmega * tof);

        Assert.Equal(TrajectoryOutcome.Impact, result.Outcome);
        ImpactPoint impact = result.Impact!.Value;
        Assert.InRange(impact.Time - tof, -1e-3, 1e-3);
        Assert.True(Vec3d.Distance(impact.Position, expectedCcf) < 2,
            $"impact off by {Vec3d.Distance(impact.Position, expectedCcf):F2} m");
    }

    [Fact]
    public void Jacobi_energy_is_conserved_without_air()
    {
        // In a uniformly rotating frame with no drag, E = v^2/2 - mu/r - |w x r|^2/2 is constant.
        VehicleState start = EntryState(400_000, 7670, 0.3);
        BodyModel body = VacuumEarth(rotating: true);
        TrajectoryResult result = TrajectoryPredictor.Predict(start, body, AeroModel.None,
            new PredictorOptions { Horizon = 6000 });

        double Energy(PathSample s)
        {
            Vec3d wr = Vec3d.Cross(body.AngularVelocity, s.Position);
            return 0.5 * s.Velocity.LengthSquared - EarthMu / s.Position.Length - 0.5 * wr.LengthSquared;
        }

        Assert.Equal(TrajectoryOutcome.Horizon, result.Outcome); // a ~low orbit: more than one revolution, no impact
        double e0 = Energy(result.Samples[0]);
        double worst = result.Samples.Max(s => Math.Abs(Energy(s) - e0));
        Assert.True(worst / Math.Abs(e0) < 1e-7, $"relative energy drift {worst / Math.Abs(e0):E2}");
    }

    [Fact]
    public void Free_fall_with_drag_follows_the_tanh_law_and_reaches_terminal_velocity()
    {
        // Constant-density air (no gravity change worth noticing over 3 km): v(t) = vt tanh(g t / vt).
        const double rho = 1.0, cdA = 2.0, mass = 50, dropHeight = 3000;
        AtmosphereTable air = AtmosphereTable.Build(_ => new AtmosphereSample(rho, 288, 340, 1.4), 100_000);
        var body = new BodyModel(EarthMu, EarthRadius, Vec3d.Zero, SeaLevel: 0, Atmosphere: air);
        var start = new VehicleState(0, new Vec3d(EarthRadius + dropHeight, 0, 0), Vec3d.Zero, mass);

        TrajectoryResult result = TrajectoryPredictor.Predict(start, body, Ballistic(cdA));

        Assert.Equal(TrajectoryOutcome.Impact, result.Outcome);
        foreach (PathSample s in result.Samples)
        {
            double r = s.Position.Length;
            double g = EarthMu / (r * r);
            double vt = Math.Sqrt(2 * mass * g / (rho * cdA));
            double expected = vt * Math.Tanh(g * s.Time / vt);
            // g changes by 0.1% over the drop; allow for that.
            Assert.True(Math.Abs(s.Velocity.Length - expected) < 2e-3 * vt + 1e-3,
                $"t={s.Time:F2}: v={s.Velocity.Length:F4}, analytic {expected:F4}");
        }
        double gEnd = EarthMu / (EarthRadius * EarthRadius);
        double vtEnd = Math.Sqrt(2 * mass * gEnd / (rho * cdA));
        Assert.InRange(result.Impact!.Value.Velocity.Length / vtEnd, 0.999, 1.001);
    }

    [Fact]
    public void Drag_only_deceleration_matches_the_analytic_law()
    {
        // No gravity (mu = 0) and constant air: dv/dt = -(rho CdA / 2m) v^2, so v = v0 / (1 + k v0 t).
        const double rho = 0.5, cdA = 3.0, mass = 1000, v0 = 2000;
        AtmosphereTable air = AtmosphereTable.Build(_ => new AtmosphereSample(rho, 288, 340, 1.4), 1e9);
        var body = new BodyModel(0, 1000, Vec3d.Zero, Atmosphere: air);
        var start = new VehicleState(0, new Vec3d(1e6, 0, 0), new Vec3d(0, v0, 0), mass);

        TrajectoryResult result = TrajectoryPredictor.Predict(start, body, Ballistic(cdA), new PredictorOptions { Horizon = 120 });

        double k = rho * cdA / (2 * mass);
        foreach (PathSample s in result.Samples)
        {
            double expected = v0 / (1 + k * v0 * s.Time);
            Assert.True(Math.Abs(s.Velocity.Length - expected) < 1e-4 * expected, $"t={s.Time}: {s.Velocity.Length} vs {expected}");
        }
        Assert.Equal(TrajectoryOutcome.Horizon, result.Outcome);
        Assert.Equal(120, result.EndTime, 9);
    }

    [Fact]
    public void Lifting_entry_flies_further_as_lift_to_drag_rises()
    {
        VehicleState start = EntryState(120_000, 7500, -1.5);
        BodyModel body = AirEarth(rotating: true);

        double previous = 0;
        foreach (double ld in new[] { 0.0, 0.15, 0.3, 0.5 })
        {
            TrajectoryResult r = TrajectoryPredictor.Predict(start, body, Lifting(cdA: 10, liftToDrag: ld));
            Assert.Equal(TrajectoryOutcome.Impact, r.Outcome);
            double range = Geo.GroundDistance(start.Position, r.Impact!.Value.Direction, EarthRadius);
            Assert.True(range > previous + 10_000, $"L/D {ld}: range {range / 1000:F0} km not beyond {previous / 1000:F0} km");
            previous = range;
        }
    }

    [Fact]
    public void Opposite_banks_mirror_the_impact_across_the_entry_plane()
    {
        // Still body, equatorial entry: +bank and -bank must land at mirror-image latitudes and equal down-range.
        VehicleState start = EntryState(120_000, 7500, -1.5);
        BodyModel body = AirEarth(rotating: false);

        ImpactPoint left = TrajectoryPredictor.Predict(start, body, Lifting(10, 0.4, -40)).Impact!.Value;
        ImpactPoint right = TrajectoryPredictor.Predict(start, body, Lifting(10, 0.4, +40)).Impact!.Value;
        ImpactPoint level = TrajectoryPredictor.Predict(start, body, Lifting(10, 0.4, 0)).Impact!.Value;

        Assert.True(Math.Abs(level.Position.Z) < 1, "zero bank stays in the equatorial plane");
        Assert.True(Math.Abs(left.Position.Z) > 10_000, "a 40 degree bank should give real cross-range");
        Assert.Equal(-left.Position.Z, right.Position.Z, 0); // within a metre
        Assert.Equal(left.Longitude, right.Longitude, 9);
        Assert.Equal(left.Time, right.Time, 3);
        // Heading east with lift up and bank positive (to the right), the vehicle turns south (-Z).
        Assert.True(right.Position.Z < 0);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(130)]
    [InlineData(200)]
    public void A_ridge_shorter_than_a_step_is_not_tunnelled(double thickness)
    {
        // A flat shot at 280 m towards a 300 m wall: one long step jumps from before the wall to beyond it, with both
        // ends clear of the ground, so only the sub-step march can see the wall. 100 m is the research 02 §1.4 check
        // spacing, the narrowest ridge that must always be caught.
        VehicleState start = EntryState(280, 200, 0, mass: 1000);
        double wallLon = 600.0 / EarthRadius; // centred 600 m down-range
        double halfThickness = 0.5 * thickness / EarthRadius;
        var body = VacuumEarth(rotating: false) with
        {
            TerrainHeight = d => Math.Abs(Geo.Longitude(d) - wallLon) < halfThickness ? 300 : 0,
            MaxTerrainHeight = 300,
        };
        TrajectoryResult r = TrajectoryPredictor.Predict(start, body, AeroModel.None,
            new PredictorOptions { AltitudeStepFloor = 20_000 }); // allow long steps near the ground

        Assert.Equal(TrajectoryOutcome.Impact, r.Outcome);
        ImpactPoint impact = r.Impact!.Value;
        Assert.Equal(300, impact.SurfaceHeight);
        Assert.InRange(Geo.Longitude(impact.Direction), wallLon - halfThickness - 1e-7, wallLon - halfThickness + 50.0 / EarthRadius);
    }

    [Theory]
    [InlineData(10_000, 200)]
    [InlineData(20_000, 300)]
    public void Steep_descent_with_lift_held_against_the_motion_does_not_chatter(double altitude, double speed)
    {
        // A heavy booster on final descent at -85 degrees with its lift held backwards (bank 180): lift drives the
        // path towards vertical, where the bank's reference plane vanishes. The lateral-force fade must keep the
        // force continuous there, so the step count stays small and the impact stays near the ballistic one.
        VehicleState start = EntryState(altitude, speed, -85, mass: 100_000);
        BodyModel body = AirEarth(rotating: true);
        var lifting = new AeroModel(AeroCoefficientRow.Constant(300, 90), new HeldAttitude(180 * Deg));

        DispersionResult d = DispersionAnalysis.Run(start, body, lifting);
        TrajectoryResult ballistic = TrajectoryPredictor.Predict(start, body, Ballistic(300));

        foreach (TrajectoryResult run in d.Variants.Select(v => v.Result).Prepend(d.Nominal))
        {
            Assert.Equal(TrajectoryOutcome.Impact, run.Outcome);
            Assert.True(run.AcceptedSteps + run.RejectedSteps < 300, $"{run.AcceptedSteps}+{run.RejectedSteps} steps");
        }
        double apart = Geo.GroundDistance(d.Nominal.Impact!.Value.Direction, ballistic.Impact!.Value.Direction, EarthRadius);
        Assert.True(apart < 500, $"lands {apart:F0} m from the ballistic impact");
    }

    [Fact]
    public void A_vertical_fall_with_lift_lands_where_a_ballistic_one_does()
    {
        // Straight down there is no vertical plane to bank in, so held lift must not push the path off in an
        // arbitrary direction. (On a rotating body Coriolis tilts the path a little, hence not exactly zero.)
        VehicleState start = EntryState(10_000, 200, -90, mass: 100_000);
        BodyModel body = AirEarth(rotating: true);
        ImpactPoint lifted = TrajectoryPredictor.Predict(start, body, Lifting(300, 0.5)).Impact!.Value;
        ImpactPoint plain = TrajectoryPredictor.Predict(start, body, Ballistic(300)).Impact!.Value;
        Assert.True(Geo.GroundDistance(lifted.Direction, plain.Direction, EarthRadius) < 100);
    }

    [Fact]
    public void Non_finite_aerodynamics_end_the_run_with_a_diagnostic()
    {
        TrajectoryResult r = TrajectoryPredictor.Predict(EntryState(50_000, 2000, -10), AirEarth(false), Ballistic(double.NaN));
        Assert.Equal(TrajectoryOutcome.NonFinite, r.Outcome);
        Assert.Null(r.Impact);
        Assert.True(r.RejectedSteps < 10, $"{r.RejectedSteps} rejected steps before giving up");
    }

    [Fact]
    public void Sea_level_stops_a_path_over_deep_terrain()
    {
        var body = VacuumEarth(false) with { SeaLevel = 0, TerrainHeight = _ => -4000, MaxTerrainHeight = 0 };
        TrajectoryResult r = TrajectoryPredictor.Predict(EntryState(10_000, 300, -30), body, AeroModel.None);
        Assert.Equal(0, r.Impact!.Value.SurfaceHeight);
        Assert.Equal(EarthRadius, r.Impact!.Value.Position.Length, 6);
    }

    [Fact]
    public void Non_finite_terrain_falls_back_to_the_mean_sphere()
    {
        var body = VacuumEarth(false) with { TerrainHeight = _ => double.NaN, MaxTerrainHeight = 1000 };
        TrajectoryResult r = TrajectoryPredictor.Predict(EntryState(5000, 200, -45), body, AeroModel.None);
        Assert.Equal(TrajectoryOutcome.Impact, r.Outcome);
        Assert.Equal(0, r.Impact!.Value.SurfaceHeight);
    }

    [Fact]
    public void Starting_below_the_surface_reports_an_immediate_impact()
    {
        var state = new VehicleState(5, new Vec3d(EarthRadius - 1, 0, 0), new Vec3d(0, 1, 0), 100);
        TrajectoryResult r = TrajectoryPredictor.Predict(state, VacuumEarth(false), AeroModel.None);
        Assert.Equal(TrajectoryOutcome.Impact, r.Outcome);
        Assert.Equal(5, r.Impact!.Value.Time);
    }

    [Fact]
    public void Bad_input_is_rejected_not_thrown()
    {
        var nan = new VehicleState(0, new Vec3d(double.NaN, 0, 0), Vec3d.Zero, 1);
        var massless = EntryState(1000, 10, 0) with { Mass = 0 };
        Assert.Equal(TrajectoryOutcome.InvalidInput, TrajectoryPredictor.Predict(nan, VacuumEarth(false), AeroModel.None).Outcome);
        Assert.Equal(TrajectoryOutcome.InvalidInput, TrajectoryPredictor.Predict(massless, VacuumEarth(false), AeroModel.None).Outcome);
    }

    [Fact]
    public void A_cancelled_token_stops_the_run()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        TrajectoryResult r = TrajectoryPredictor.Predict(EntryState(120_000, 7500, -1.5), AirEarth(true), Ballistic(10),
            cancellation: cts.Token);
        Assert.Equal(TrajectoryOutcome.Cancelled, r.Outcome);
        Assert.Single(r.Samples);
    }

    [Fact]
    public void Samples_are_time_ordered_and_interpolation_hits_them()
    {
        TrajectoryResult r = TrajectoryPredictor.Predict(EntryState(120_000, 7500, -1.5), AirEarth(true), CapsuleRow(30));
        for (int i = 1; i < r.Samples.Count; i++)
            Assert.True(r.Samples[i].Time > r.Samples[i - 1].Time);
        PathSample mid = r.Samples[r.Samples.Count / 2];
        Assert.True(Vec3d.Distance(r.PositionAt(mid.Time), mid.Position) < 1e-6);
        Assert.Equal(r.Impact!.Value.Time, r.Samples[^1].Time);
        Assert.True(r.Samples.Any(s => s.Mach > 20) && r.Samples.Any(s => s.Mach is > 0 and < 1), "Mach range spans the entry");
    }

    [Fact]
    public void Path_samples_carry_mach_and_dynamic_pressure()
    {
        TrajectoryResult r = TrajectoryPredictor.Predict(EntryState(120_000, 7500, -1.5), AirEarth(false), Ballistic(10));
        foreach (PathSample s in r.Samples)
        {
            AtmosphereSample air = ExponentialTable.Sample(Math.Max(s.Altitude, 0));
            double v = s.Velocity.Length;
            Assert.Equal(0.5 * air.Density * v * v, s.DynamicPressure, 6);
            Assert.Equal(air.IsVacuum ? 0 : v / air.SpeedOfSound, s.Mach, 9);
        }
    }
}

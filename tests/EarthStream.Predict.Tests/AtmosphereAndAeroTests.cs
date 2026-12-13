using EarthStream.Predict;
using static EarthStream.Predict.Tests.Fixtures;

namespace EarthStream.Predict.Tests;

public class AtmosphereAndAeroTests
{
    [Fact]
    public void Table_reproduces_an_exponential_atmosphere_between_nodes()
    {
        var rng = new Random(1);
        for (int i = 0; i < 2000; i++)
        {
            double h = rng.NextDouble() * 139_000;
            AtmosphereSample exact = ExponentialAir(h), table = ExponentialTable.Sample(h);
            // Log-linear density is exact for an exponential; the rest are constant here.
            Assert.Equal(1, table.Density / exact.Density, 9);
            Assert.Equal(exact.SpeedOfSound, table.SpeedOfSound, 9);
        }
    }

    [Fact]
    public void Table_is_vacuum_at_and_above_its_height_and_clamps_below_zero()
    {
        Assert.True(ExponentialTable.Sample(140_000).IsVacuum);
        Assert.True(ExponentialTable.Sample(1e7).IsVacuum);
        Assert.True(ExponentialTable.Sample(double.NaN).IsVacuum);
        Assert.Equal(1.225, ExponentialTable.Sample(-50).Density, 12);
    }

    [Fact]
    public void Breakpoints_are_honoured_so_profile_corners_are_exact()
    {
        // A temperature profile with a corner at 11 km: linear lapse below, isothermal above.
        static AtmosphereSample Corner(double h) =>
            new(1.0, h < 11_000 ? 288.15 - 0.0065 * h : 216.65, 300, 1.4);
        AtmosphereTable without = AtmosphereTable.Build(Corner, 80_000, nodeCount: 32);
        AtmosphereTable with = AtmosphereTable.Build(Corner, 80_000, nodeCount: 32, breakpoints: [11_000]);
        Assert.Equal(216.65, with.Sample(11_000).Temperature, 9);
        Assert.Equal(216.65, with.Sample(12_000).Temperature, 9);
        Assert.Equal(with.NodeCount, without.NodeCount + 1);
    }

    [Fact]
    public void Bad_samples_are_repaired_so_predictions_still_land()
    {
        // A sampler that returns NaN density in one band, a negative density in another, and NaN or zero
        // temperature and speed of sound in places: none of it may reach the integrator.
        static AtmosphereSample Flaky(double h)
        {
            AtmosphereSample s = ExponentialAir(h);
            if (h is > 20_000 and < 25_000) s = s with { Density = double.NaN };
            if (h is > 60_000 and < 61_000) s = s with { Density = -1 };
            if (h is > 30_000 and < 35_000) s = s with { SpeedOfSound = double.NaN, Temperature = double.PositiveInfinity };
            if (h < 100) s = s with { SpeedOfSound = 0, Gamma = double.NaN };
            return s;
        }
        AtmosphereTable table = AtmosphereTable.Build(Flaky, 140_000);
        for (double h = 0; h < 140_000; h += 37)
        {
            AtmosphereSample s = table.Sample(h);
            Assert.True(double.IsFinite(s.Density) && s.Density >= 0, $"density at {h}");
            Assert.True(double.IsFinite(s.SpeedOfSound) && s.SpeedOfSound > 0, $"speed of sound at {h}");
            Assert.True(double.IsFinite(s.Temperature) && double.IsFinite(s.Gamma), $"T or gamma at {h}");
        }
        Assert.True(table.Sample(22_000).IsVacuum, "a NaN density reads as vacuum");

        var body = AirEarth(true) with { Atmosphere = table };
        TrajectoryResult r = TrajectoryPredictor.Predict(EntryState(120_000, 7500, -1.5), body, Ballistic(10));
        Assert.Equal(TrajectoryOutcome.Impact, r.Outcome);
    }

    [Fact]
    public void TryBuild_reports_failures_instead_of_throwing()
    {
        Assert.False(AtmosphereTable.TryBuild(ExponentialAir, double.NaN, out AtmosphereTable? none, out Exception? error));
        Assert.Null(none);
        Assert.IsType<ArgumentOutOfRangeException>(error);
        Assert.False(AtmosphereTable.TryBuild(_ => throw new InvalidOperationException(), 1000, out _, out error));
        Assert.IsType<InvalidOperationException>(error);
        Assert.True(AtmosphereTable.TryBuild(ExponentialAir, 140_000, out AtmosphereTable? table, out _));
        Assert.NotNull(table);
    }

    [Fact]
    public void Coefficient_row_cannot_be_mutated_through_its_views()
    {
        var row = new AeroCoefficientRow([1.0, 2.0], [new(10, 1, 0), new(12, 2, 0)]);
        Assert.False(row.Mach is double[]);
        Assert.False(row.Coefficients is AeroCoefficients[]);
        Assert.Throws<NotSupportedException>(() => ((IList<double>)row.Mach)[0] = 5);
        Assert.Equal(new AeroCoefficients(11, 1.5, 0), row.Evaluate(1.5));
    }

    [Fact]
    public void Lateral_force_honours_the_scales()
    {
        AeroModel lifting = Lifting(10, 0.3);
        Assert.True(lifting.HasLateralForce);
        Assert.False((lifting with { LiftScale = 0 }).HasLateralForce);
        Assert.False(Ballistic(10).HasLateralForce);
        var side = new AeroModel(AeroCoefficientRow.Constant(10, 0, 2), new HeldAttitude(0));
        Assert.True(side.HasLateralForce);
        Assert.False((side with { SideScale = 0 }).HasLateralForce);
    }

    [Fact]
    public void Vertical_fade_is_smooth_and_full_away_from_vertical()
    {
        double edge = Math.Sin(WindAxes.VerticalFadeAngle);
        Assert.Equal(0, WindAxes.VerticalFade(0));
        Assert.Equal(0, WindAxes.VerticalFade(double.NaN));
        Assert.Equal(1, WindAxes.VerticalFade(edge));
        Assert.Equal(1, WindAxes.VerticalFade(1));
        double previous = 0;
        for (int i = 1; i <= 100; i++)
        {
            double f = WindAxes.VerticalFade(edge * i / 100);
            Assert.True(f >= previous);
            previous = f;
        }
    }

    [Fact]
    public void Coefficient_row_interpolates_in_mach_and_holds_at_the_ends()
    {
        var row = new AeroCoefficientRow([1.3, 2, 5], [new(10, 1, 0), new(12, 3, 1), new(9, 3, -1)]);
        Assert.Equal(new AeroCoefficients(10, 1, 0), row.Evaluate(0.5));
        Assert.Equal(new AeroCoefficients(9, 3, -1), row.Evaluate(30));
        AeroCoefficients mid = row.Evaluate(3.5);
        Assert.Equal(10.5, mid.CdA, 12);
        Assert.Equal(3, mid.ClA, 12);
        Assert.Equal(0, mid.CyA, 12);
        Assert.Throws<ArgumentException>(() => new AeroCoefficientRow([2, 1], [default, default]));
    }

    [Fact]
    public void Scales_multiply_the_row()
    {
        var model = new AeroModel(AeroCoefficientRow.Constant(10, 4, 2), new HeldAttitude(0), DragScale: 1.5, LiftScale: 0.5, SideScale: 2);
        Assert.Equal(new AeroCoefficients(15, 2, 4), model.Evaluate(5));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(-70)]
    [InlineData(135)]
    public void Wind_axes_decomposition_round_trips_force_and_bank(double bankDeg)
    {
        var pos = new Vec3d(6.4e6, 1e5, -2e5);
        var vel = new Vec3d(-300, 7000, 900);
        double q = 5000;
        var truth = new AeroCoefficients(12, 3.5, 0);
        WindAxes axes = WindAxes.Build(pos, vel, bankDeg * Deg);
        Vec3d force = q * (axes.Forward * -truth.CdA + axes.Lift * truth.ClA);

        double bank = WindAxes.MeasureBank(pos, vel, force);
        Assert.Equal(bankDeg * Deg, bank, 9);
        AeroCoefficients back = WindAxes.Decompose(force, q, pos, vel, bank);
        Assert.Equal(truth.CdA, back.CdA, 9);
        Assert.Equal(truth.ClA, back.ClA, 9);
        Assert.Equal(0, back.CyA, 9);
    }

    [Fact]
    public void Positive_bank_points_lift_to_the_right_of_the_velocity()
    {
        // At (R, 0, 0) flying east (+Y), up is +X and right is -Z (south).
        WindAxes axes = WindAxes.Build(new Vec3d(EarthRadius, 0, 0), new Vec3d(0, 7000, 0), 90 * Deg);
        Assert.Equal(-1, axes.Lift.Z, 12);
        WindAxes level = WindAxes.Build(new Vec3d(EarthRadius, 0, 0), new Vec3d(0, 7000, 0), 0);
        Assert.Equal(1, level.Lift.X, 12);
        Assert.Equal(-1, level.Side.Z, 12);
    }

    [Fact]
    public void Vertical_flight_still_gives_an_orthonormal_frame()
    {
        WindAxes axes = WindAxes.Build(new Vec3d(EarthRadius, 0, 0), new Vec3d(-50, 0, 0), 0.3);
        Assert.Equal(1, axes.Lift.Length, 12);
        Assert.Equal(0, Vec3d.Dot(axes.Lift, axes.Forward), 12);
    }

    [Fact]
    public void Held_attitude_change_detection_uses_the_tolerances()
    {
        var a = HeldAttitude.FromBodyFlow(new Vec3d(0, 0, -1), 0.1);
        var nearFlow = HeldAttitude.FromBodyFlow(new Vec3d(0.05, 0, -1), 0.1);   // ~2.9 degrees
        var farFlow = HeldAttitude.FromBodyFlow(new Vec3d(0.2, 0, -1), 0.1);    // ~11 degrees
        var banked = HeldAttitude.FromBodyFlow(new Vec3d(0, 0, -1), 0.1 + 12 * Deg);
        Assert.False(a.ChangedSignificantly(nearFlow, 5 * Deg, 10 * Deg));
        Assert.True(a.ChangedSignificantly(farFlow, 5 * Deg, 10 * Deg));
        Assert.True(a.ChangedSignificantly(banked, 5 * Deg, 10 * Deg));
        // Bank wraps: 179 and -179 degrees are 2 degrees apart.
        Assert.False(new HeldAttitude(179 * Deg).ChangedSignificantly(new HeldAttitude(-179 * Deg), 5 * Deg, 10 * Deg));
    }
}

using System.Diagnostics;
using EarthStream.Predict;
using static EarthStream.Predict.Tests.Fixtures;

namespace EarthStream.Predict.Tests;

/// <summary>Research 07 §7.1: the accelerometer estimator, the suborbital gate and the worker's post-processor.</summary>
public class AccelerometerAeroTests
{
    private static readonly BodyModel Body = AirEarth(rotating: false);

    /// <summary>
    /// A reading for a vehicle at <paramref name="altitude"/> moving at <paramref name="speed"/> along -flight-path
    /// <paramref name="gammaDeg"/> with known CdA/ClA/bank: the proper acceleration is exactly the aero force / m.
    /// </summary>
    private static AccelerometerSample Reading(double cdA, double clA, double bankDeg, double altitude = 20_000, double speed = 800,
        double gammaDeg = -30, double mass = 5000, double time = 100, double bodyRate = 0.01)
    {
        VehicleState st = EntryState(altitude, speed, gammaDeg, mass, time);
        double rho = ExponentialTable.Sample(altitude).Density;
        double q = 0.5 * rho * speed * speed;
        WindAxes axes = WindAxes.Build(st.Position, st.Velocity, bankDeg * Deg);
        Vec3d force = (axes.Forward * -cdA + axes.Lift * clA) * q;
        return new AccelerometerSample(time, st.Position, st.Velocity, mass, force / mass, bodyRate);
    }

    [Fact]
    public void Recovers_known_coefficients_within_one_percent()
    {
        var est = new AccelerometerAero(fallbackFrontalArea: 3);
        Assert.Equal(AccelVerdict.Accepted, est.Offer(Reading(12.0, 3.0, 25), Body));
        AeroEstimate e = est.Estimate;
        Assert.True(e.FromMeasurement);
        Assert.InRange(e.CdA, 12.0 * 0.99, 12.0 * 1.01);
        Assert.InRange(e.LiftToDrag, 0.25 * 0.99, 0.25 * 1.01);
        Assert.InRange(e.Bank / Deg, 24.75, 25.25);
        AeroModel model = e.ToAeroModel();
        Assert.InRange(model.Evaluate(2).ClA, 3.0 * 0.99, 3.0 * 1.01);
    }

    [Fact]
    public void Each_gate_rejects_its_case()
    {
        var est = new AccelerometerAero(3);
        AccelerometerSample good = Reading(10, 0, 0);
        Assert.Equal(AccelVerdict.LowDynamicPressure, est.Offer(Reading(10, 0, 0, altitude: 120_000, speed: 100), Body));
        Assert.Equal(AccelVerdict.Powered, est.Offer(good with { Powered = true }, Body));
        Assert.Equal(AccelVerdict.Chute, est.Offer(good with { ChuteDeployed = true }, Body));
        Assert.Equal(AccelVerdict.Tumbling, est.Offer(good with { BodyRate = 0.5 }, Body));
        Assert.Equal(AccelVerdict.NotInPhysics, est.Offer(good with { InPhysics = false }, Body));
        // A force pushing forwards is not drag.
        Assert.Equal(AccelVerdict.NoDrag, est.Offer(good with { ProperAcceleration = -good.ProperAcceleration }, Body));
        // The rails path writes gravity into the field.
        double r = good.Position.Length;
        Vec3d gravity = good.Position * (-EarthMu / (r * r * r));
        Assert.Equal(AccelVerdict.RailsGravity, est.Offer(good with { ProperAcceleration = gravity }, Body));
        Assert.Equal(AccelVerdict.ExcessiveAcceleration, est.Offer(good with { ProperAcceleration = good.ProperAcceleration.NormalizedOrZero() * 400 }, Body));
        Assert.Equal(AccelVerdict.BadInput, est.Offer(good with { Mass = 0 }, Body));
        Assert.False(est.Estimate.FromMeasurement);
        Assert.Equal(0, est.AcceptedCount);
        Assert.Equal(9, est.RejectedCount);
    }

    [Fact]
    public void Terminal_velocity_is_not_mistaken_for_rails()
    {
        // Straight down at terminal velocity: drag = weight, pointing up (-g). That must be accepted.
        double alt = 2000, mass = 1000;
        double r = EarthRadius + alt;
        double g = EarthMu / (r * r);
        double rho = ExponentialTable.Sample(alt).Density;
        double cdA = 2.0;
        double vt = Math.Sqrt(2 * mass * g / (rho * cdA));
        var pos = new Vec3d(r, 0, 0);
        var s = new AccelerometerSample(10, pos, new Vec3d(-vt, 0, 0), mass, new Vec3d(g, 0, 0), 0);
        var est = new AccelerometerAero(3);
        Assert.Equal(AccelVerdict.Accepted, est.Offer(s, Body));
        Assert.InRange(est.Estimate.CdA, cdA * 0.99, cdA * 1.01);
    }

    [Fact]
    public void Low_pass_has_a_five_second_time_constant()
    {
        var est = new AccelerometerAero(3);
        est.Offer(Reading(10, 0, 0, time: 0), Body);
        // A step to 20 m², sampled at 2 Hz: after 5 s the estimate is 1 - 1/e of the way there.
        for (int i = 1; i <= 10; i++)
            est.Offer(Reading(20, 0, 0, time: i * 0.5), Body);
        double expected = 10 + 10 * (1 - Math.Exp(-1));
        Assert.InRange(est.Estimate.CdA, expected - 0.05, expected + 0.05);
    }

    [Fact]
    public void Bank_filters_on_the_circle_across_the_wrap()
    {
        var est = new AccelerometerAero(3);
        est.Offer(Reading(10, 5, 179, time: 0), Body);
        for (int i = 1; i <= 20; i++)
            est.Offer(Reading(10, 5, -179, time: i * 0.5), Body);
        // Never swung through zero: still close to ±180.
        Assert.True(Math.Abs(est.Estimate.Bank) > 175 * Deg, $"bank {est.Estimate.Bank / Deg:F1}°");
    }

    [Fact]
    public void Fallback_is_ballistic_until_the_first_accepted_sample()
    {
        var est = new AccelerometerAero(fallbackFrontalArea: 7.5);
        Assert.False(est.Estimate.FromMeasurement);
        Assert.Equal(7.5, est.Estimate.CdA, 9);
        Assert.Equal(0, est.Estimate.LiftToDrag);

        var remembered = new AeroEstimate(4, 0.3, 0.2, true);
        var again = new AccelerometerAero(7.5, remembered);
        Assert.False(again.Estimate.FromMeasurement); // remembered, not measured on this flight
        Assert.Equal(4, again.Estimate.CdA, 9);
        again.Offer(Reading(12, 0, 0), Body);
        Assert.True(again.Estimate.FromMeasurement);
        Assert.InRange(again.Estimate.CdA, 11.9, 12.1); // the first measurement replaces the guess outright
    }
}

public class SuborbitalTests
{
    [Fact]
    public void Periapsis_of_a_circular_orbit_is_its_radius()
    {
        double r = EarthRadius + 400_000;
        double v = Math.Sqrt(EarthMu / r);
        double rp = Suborbital.PeriapsisRadius(new Vec3d(r, 0, 0), new Vec3d(0, v, 0), Vec3d.Zero, EarthMu);
        Assert.InRange(rp, r - 1, r + 1);
    }

    [Fact]
    public void Ground_reach_gate()
    {
        BodyModel body = AirEarth(rotating: true);
        double r = EarthRadius + 400_000;
        double vCircInertial = Math.Sqrt(EarthMu / r);
        // CCF velocity of a circular prograde orbit: inertial minus ω × r.
        Vec3d pos = new(r, 0, 0);
        Vec3d circular = new Vec3d(0, vCircInertial, 0) - Vec3d.Cross(body.AngularVelocity, pos);
        Assert.False(Suborbital.CanReachGround(pos, circular, body));
        // A 300 m/s retrograde burn drops the periapsis into the atmosphere.
        Assert.True(Suborbital.CanReachGround(pos, circular - new Vec3d(0, 300, 0), body));
        // Inside the atmosphere top: always.
        Assert.True(Suborbital.CanReachGround(new Vec3d(EarthRadius + 40_000, 0, 0), Vec3d.Zero, body));
        // Hyperbolic and climbing away: never.
        Assert.False(Suborbital.CanReachGround(pos, new Vec3d(20_000, 100, 0), body));
    }
}

public class WorkerPostProcessTests
{
    private static PredictionSnapshot Snapshot(double time) =>
        new(EntryState(60_000, 2000, -20, time: time), AirEarth(true), Ballistic(3), new CameraModel(60 * Deg, 1080));

    [Fact]
    public void Payload_is_published_with_its_result()
    {
        using var worker = new PredictionWorker(TimeSpan.Zero, postProcess: (r, _) => $"payload {r.Sequence} {r.Snapshot.State.Time}");
        worker.Submit(Snapshot(42));
        var sw = Stopwatch.StartNew();
        PredictionResult? result = null;
        while (sw.Elapsed < TimeSpan.FromSeconds(10) && (result = worker.Latest) == null)
            Thread.Sleep(5);
        Assert.NotNull(result);
        Assert.Equal($"payload {result!.Sequence} 42", result.Payload);
    }

    [Fact]
    public void A_cancelled_run_publishes_neither_result_nor_payload()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        using var worker = new PredictionWorker(TimeSpan.Zero, postProcess: (_, token) =>
        {
            Interlocked.Increment(ref calls);
            started.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return token.IsCancellationRequested ? "late" : "on time";
        });
        worker.Submit(Snapshot(1));
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        worker.CancelCurrent();
        release.Set();
        var sw = Stopwatch.StartNew();
        while (worker.RunCount < 1 && sw.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(5);
        Assert.Equal(1, worker.RunCount);
        Assert.Null(worker.Latest);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_throwing_post_processor_is_the_runs_error()
    {
        using var worker = new PredictionWorker(TimeSpan.Zero, postProcess: (_, _) => throw new InvalidOperationException("boom"));
        worker.Submit(Snapshot(1));
        var sw = Stopwatch.StartNew();
        while (worker.RunCount < 1 && sw.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(5);
        Assert.Null(worker.Latest);
        Assert.IsType<InvalidOperationException>(worker.LastError);
    }
}

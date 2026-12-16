using System.Diagnostics;
using EarthStream.Predict;
using Xunit.Abstractions;
using static EarthStream.Predict.Tests.Fixtures;

namespace EarthStream.Predict.Tests;

public class WorkerTests
{
    private static PredictionSnapshot Snapshot(double time = 1000, BodyModel? body = null) =>
        new(EntryState(120_000, 7500, -1.5, time: time), body ?? AirEarth(true), CapsuleRow(30), new CameraModel(60 * Deg, 1440));

    private static T WaitFor<T>(Func<T?> probe, TimeSpan timeout) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (probe() is T value)
                return value;
            Thread.Sleep(5);
        }
        throw new TimeoutException("worker did not publish in time");
    }

    [Fact]
    public void Worker_publishes_a_complete_result()
    {
        using var worker = new PredictionWorker(TimeSpan.Zero);
        worker.Submit(Snapshot());
        PredictionResult r = WaitFor(() => worker.Latest, TimeSpan.FromSeconds(10));
        Assert.Equal(TrajectoryOutcome.Impact, r.Nominal.Outcome);
        Assert.NotNull(r.Dispersion.Ellipse);
        Assert.NotEmpty(r.Plan.Requests);
        Assert.Null(worker.LastError);
    }

    [Fact]
    public void Latest_snapshot_wins_and_the_rate_limit_spaces_runs()
    {
        // The rate limit runs on an injected clock that only this test moves, so a slow first run (cold JIT, a
        // loaded machine) cannot let the second run start early and make the test flaky.
        double now = 0;
        using var worker = new PredictionWorker(TimeSpan.FromSeconds(0.5), () => Volatile.Read(ref now));
        // Each submit replaces the last one still pending, so of a burst only the first and the last ever run.
        worker.Submit(Snapshot(1));
        WaitFor(() => worker.Latest, TimeSpan.FromSeconds(10));
        for (int i = 2; i <= 10; i++)
            worker.Submit(Snapshot(i));
        Volatile.Write(ref now, 0.4);
        Thread.Sleep(200);
        Assert.Equal(1, worker.RunCount); // the clock is still inside the 0.5 s interval since the first run started
        Volatile.Write(ref now, 0.6);
        PredictionResult last = WaitFor(() => worker.Latest is { Snapshot.State.Time: 10 } r ? r : null, TimeSpan.FromSeconds(10));
        Assert.Equal(2, worker.RunCount);
        Assert.Equal(8, worker.DroppedCount);
        Assert.Equal(2, last.Sequence);
    }

    [Fact]
    public void A_throwing_terrain_lookup_is_reported_not_fatal()
    {
        var bad = AirEarth(true) with { TerrainHeight = _ => throw new InvalidOperationException("boom"), MaxTerrainHeight = 9000 };
        using var worker = new PredictionWorker(TimeSpan.Zero);
        worker.Submit(Snapshot(body: bad));
        Exception error = WaitFor(() => worker.LastError, TimeSpan.FromSeconds(10));
        Assert.IsType<InvalidOperationException>(error);
        Assert.Null(worker.Latest);

        worker.Submit(Snapshot());
        WaitFor(() => worker.Latest, TimeSpan.FromSeconds(10));
        Assert.Null(worker.LastError);
    }

    [Fact]
    public void Dispose_cancels_a_long_run_promptly()
    {
        // A slow terrain lookup makes the run take far longer than the test allows; Dispose must still return quickly.
        var slow = AirEarth(true) with { TerrainHeight = _ => { Thread.Sleep(1); return 0; }, MaxTerrainHeight = 200_000 };
        var worker = new PredictionWorker(TimeSpan.Zero);
        worker.Submit(Snapshot(body: slow));
        Thread.Sleep(50);
        var sw = Stopwatch.StartNew();
        worker.Dispose();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"dispose took {sw.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Null(worker.Latest); // the cancelled partial run was not published
        worker.Submit(Snapshot()); // ignored after dispose, never throws
    }
}

/// <summary>Timing must not share the CPU with the worker tests, so this runs on its own.</summary>
[CollectionDefinition(nameof(BenchmarkTests), DisableParallelization = true)]
public class BenchmarkCollection;

[Collection(nameof(BenchmarkTests))]
public class BenchmarkTests(ITestOutputHelper output)
{
    /// <summary>
    /// The 5 ms target is for optimised code (the mod ships Release). A Debug build of the library runs with the JIT
    /// optimiser off and is several times slower, so it only gets a sanity bound.
    /// </summary>
    private static bool LibraryIsOptimised =>
        typeof(TrajectoryPredictor).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false)
            .OfType<DebuggableAttribute>().All(a => !a.IsJITOptimizerDisabled);

    [Fact]
    public void Twenty_minute_entry_predicts_in_under_five_milliseconds()
    {
        // A shallow lifting entry from 120 km that lasts about 20 minutes to touchdown.
        VehicleState start = EntryState(120_000, 7400, -0.9);
        BodyModel body = AirEarth(true) with { TerrainHeight = d => 50 * Math.Sin(40 * d.X) * Math.Cos(40 * d.Y), MaxTerrainHeight = 50 };
        AeroModel aero = CapsuleRow(20);

        TrajectoryResult r = TrajectoryPredictor.Predict(start, body, aero);
        double flight = r.EndTime - start.Time;
        Assert.Equal(TrajectoryOutcome.Impact, r.Outcome);
        Assert.InRange(flight, 900, 2400);

        // Warm up long enough for tiered JIT to reach optimised code, as it will have in a long game session.
        var snapshot = new PredictionSnapshot(start, body, aero, new CameraModel(60 * Math.PI / 180, 1440));
        var warm = Stopwatch.StartNew();
        while (warm.Elapsed < TimeSpan.FromSeconds(1))
            PredictionWorker.Compute(snapshot);

        const int runs = 50;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < runs; i++)
            TrajectoryPredictor.Predict(start, body, aero);
        double perRun = sw.Elapsed.TotalMilliseconds / runs;

        sw.Restart();
        PredictionResult full = default!;
        for (int i = 0; i < 10; i++)
            full = PredictionWorker.Compute(snapshot);
        double fullMs = sw.Elapsed.TotalMilliseconds / 10;

        output.WriteLine($"flight {flight:F0} s, {r.AcceptedSteps} steps ({r.RejectedSteps} rejected), " +
                         $"{perRun:F3} ms per prediction; nominal + 6 dispersion runs + plan {fullMs:F2} ms " +
                         $"({full.Plan.Requests.Count} requests from {full.Plan.CandidateCount} candidates)");
        double budget = LibraryIsOptimised ? 5 : 40;
        Assert.True(perRun < budget, $"{perRun:F2} ms per prediction (budget {budget} ms, optimised: {LibraryIsOptimised})");
    }
}

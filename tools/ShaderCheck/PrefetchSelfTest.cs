using System.Diagnostics;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;
using EarthStream.Predict;
using EarthStream.Prediction;
using EarthStream.Streaming;
using CoreVec = EarthStream.Core.Vec3d;
using PVec = EarthStream.Predict.Vec3d;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Research 07 §7.1, full-engine prefetch replay on the real pyramid. A vehicle drops from 40 km, at rest relative to
/// the ground, onto Starbase; an observer camera sits 25 km up and 80 km west, so it never wants L11+ at the site
/// itself. The truth path comes from <see cref="TrajectoryPredictor"/> with a constant drag area; the predictor starts
/// 15% low on drag and has to correct itself from noisy accelerometer samples (<see cref="AccelerometerAero"/>), on the
/// real worker thread with the mod's own post-processor (<see cref="PrefetchBridge"/>), while the engine streams with
/// real IO threads. Gate: by T-10 s every L11..L18 page with data within r_L = 100 m · 2^(18-L) (capped at 5 km) of
/// the actual impact is resident (≥ 95% per level), the camera's own pages are as resident as without the
/// predictor, and over-capacity is 0 on average. The same flight without the predictor is printed for comparison.
/// </summary>
internal static class PrefetchSelfTest
{
    private const double R = 6_371_000.0;
    private const double Omega = 7.2921159e-5;
    private const double Mu = 3.986004418e14;
    private static readonly CoreVec Site = CubeMap.LatLonToDirection(25.9967, -97.1544);

    public static void Run(Options options, Action<bool, string> check)
    {
        if (!Directory.Exists(options.PyramidDir))
        {
            Console.WriteLine($"  skip  prefetch replay: no pyramid at {options.PyramidDir}");
            return;
        }
        Flight? withPredictor = Fly(options, predictor: true);
        Flight? control = Fly(options, predictor: false);
        if (withPredictor == null || control == null)
        {
            Console.WriteLine("  skip  prefetch replay: no albedo layers");
            return;
        }

        var p = withPredictor.Value;
        var c = control.Value;
        bool coverage = true;
        var levels = new List<string>();
        for (int level = 11; level <= 18; level++)
        {
            var (have, total) = p.Coverage[level - 11];
            var (cHave, cTotal) = c.Coverage[level - 11];
            if (total > 0) coverage &= have >= 0.95 * total;
            levels.Add($"L{level} {have}/{total} (control {cHave}/{cTotal})");
        }
        check(coverage,
            $"prefetch replay, 40 km drop onto Starbase, camera 80 km away: at T-10 s resident within r_L of the actual impact: "
            + string.Join(", ", levels));
        check(p.CameraResident >= c.CameraResident - 0.02 && p.MeanOverCapacity < 1.0,
            $"prefetch replay: camera's own wanted pages resident {p.CameraResident:P1} (control {c.CameraResident:P1}); "
            + $"mean over-capacity {p.MeanOverCapacity:F2}/frame; tick p95 {p.TickP95:F2} ms (control {c.TickP95:F2}); floor max {p.FloorMax}");
        check(p.ErrorFirst > p.ErrorAt60 && p.ErrorAt10 <= 200 && p.ErrorAt60 <= Math.Max(1000, 0.02 * p.RangeAt60) && p.Plans > 20,
            $"prefetch replay: predicted impact error {p.ErrorFirst:F0} m on the first plan (15% drag error), {p.ErrorAt60:F1} m at T-60 s, {p.ErrorAt10:F1} m at T-10 s (≤ 200 m); "
            + $"{p.Plans} plans, {p.Accepted} accelerometer samples accepted, CdA estimate {p.FinalCdA:F2} m² (truth 20.00, start 17.00); "
            + $"flight {p.FlightSeconds:F0} s replayed in {p.WallSeconds:F1} s");
    }

    private readonly record struct Flight(
        (int Have, int Total)[] Coverage, double CameraResident, double MeanOverCapacity, double TickP95, int FloorMax,
        double ErrorFirst, double ErrorAt60, double ErrorAt10, double RangeAt60, int Plans, int Accepted, double FinalCdA, double FlightSeconds,
        double WallSeconds);

    private static Flight? Fly(Options options, bool predictor)
    {
        var log = new List<string>();
        using LayerCatalog catalog = LayerCatalog.Open(options.PyramidDir, log.Add);
        catalog.Preload(log.Add);
        CoverageFillSource? source = catalog.CreateAlbedoSource(catalog.AutoBaseMaxLevel(ClipStack.MinLevel));
        if (source == null) return null;

        var settings = new StreamingSettings { PoolPages = 1024, UploadsPerFrame = 16, IoThreads = 2 };
        using var engine = new StreamingEngine(source, settings, log.Add);
        engine.Start();

        // Truth: at rest relative to the ground 40 km over the site, constant CdA 20 m², 10 t.
        var body = new BodyModel(Mu, R, new PVec(0, 0, Omega), SeaLevel: 0,
            Atmosphere: AtmosphereTable.Build(h => new AtmosphereSample(1.225 * Math.Exp(-h / 7200), 250, Math.Sqrt(1.4 * 287.05 * 250), 1.4), 140_000));
        const double mass = 10_000, trueCdA = 20;
        double t0 = 1000;
        var start = new VehicleState(t0, PrefetchBridge.ToPredict(Site * (R + 40_000)), PVec.Zero, mass);
        TrajectoryResult truth = TrajectoryPredictor.Predict(start, body,
            new AeroModel(AeroCoefficientRow.Constant(trueCdA), new HeldAttitude(0)));
        if (truth.Impact is not { } impact) throw new InvalidOperationException("truth path does not land");
        CoreVec impactDir = PrefetchBridge.ToCore(impact.Direction);

        // Observer: 25 km up, 80 km west.
        var (lat, lon) = CubeMap.DirectionToLatLon(Site);
        CoreVec observerDir = CubeMap.LatLonToDirection(lat, lon - 80_000 / (R * Math.Cos(lat * Math.PI / 180)) * 180 / Math.PI);
        CoreVec cameraPos = observerDir * (R + 25_000);
        int face = CubeMap.DirectionToFaceUv(cameraPos, out double cu, out double cv);
        var view = new StreamingView(new CameraView(cameraPos, 70 * Math.PI / 180, 1080), face, cu, cv);

        int ceiling = (int)Math.Round(settings.Prefetch.Share * engine.Residency.StreamingCapacity);
        var selection = new SelectionSettings { MaxLevel = 18 };
        PlannerOptions planner = PrefetchBridge.Planner(ceiling, CubeMap.TexelSize(18, cu, cv));
        CameraModel cameraModel = PrefetchBridge.Camera(70 * Math.PI / 180, 1080, 1.0);
        using var worker = predictor
            ? new PredictionWorker(TimeSpan.Zero, postProcess: (r, token) => PrefetchBridge.BuildSet(r, selection, source, 2 * ceiling, token))
            : null;
        var aero = new AccelerometerAero(fallbackFrontalArea: 17.0); // Cd 1 x 17 m²: 15% low
        var rng = new Random(40);

        const double dt = 1.0 / 30;
        double nextSnapshot = t0, errorFirst = double.NaN, errorAt60 = double.NaN, errorAt10 = double.NaN, rangeAt60 = 0;
        int frames = 0, overCapacity = 0, floorMax = 0;
        var ticks = new List<double>();
        (int, int)[] coverage = new (int, int)[8];
        double cameraResident = 0;
        var wall = Stopwatch.StartNew();
        for (double t = t0; t < impact.Time; t += dt)
        {
            if (worker != null && t >= nextSnapshot)
            {
                nextSnapshot += 0.5;
                (PVec pos, PVec vel) = StateAt(truth, t);
                double rho = body.Atmosphere!.Sample(pos.Length - R).Density;
                double speed = vel.Length;
                PVec drag = speed > 0 ? vel * (-0.5 * rho * speed * trueCdA / mass) : PVec.Zero;
                PVec noisy = drag * (1 + 0.03 * Gaussian(rng)) + new PVec(Gaussian(rng), Gaussian(rng), Gaussian(rng)) * 0.05;
                aero.Offer(new AccelerometerSample(t, pos, vel, mass, noisy, BodyRate: 0.01), body);
                worker.Submit(PrefetchBridge.Snapshot(new VehicleState(t, pos, vel, mass), body, aero.Estimate, cameraModel, planner));
            }

            PrefetchSet? set = worker?.Latest?.Payload as PrefetchSet;
            FrameUpdate update = engine.Tick(view, new PrefetchInput(set, t, 1, t));
            foreach (PageUpload u in update.Uploads) u.Page.Release();
            frames++;
            overCapacity += update.OverCapacity;
            ticks.Add(engine.LastTickMilliseconds);
            floorMax = Math.Max(floorMax, engine.Prefetch.Floor);

            double toGo = impact.Time - t;
            if (set?.ImpactDirection is { } predicted)
            {
                double error = R * CoreVec.AngleBetween(predicted, impactDir);
                if (double.IsNaN(errorFirst)) errorFirst = error;
                if (toGo <= 60 && double.IsNaN(errorAt60)) { errorAt60 = error; rangeAt60 = R * CoreVec.AngleBetween(Site, impactDir) + 40_000; }
                if (toGo <= 10 && double.IsNaN(errorAt10)) errorAt10 = error;
            }
            if (toGo <= 10 && coverage[0] == default)
            {
                for (int level = 11; level <= 18; level++)
                    coverage[level - 11] = PrefetchBridge.ImpactCoverage(engine.Residency.Pool, source, impactDir, level);
                cameraResident = CameraResidency(engine, source, view);
            }
            if (engine.Residency.OutstandingCount > 0 || update.Uploads.Count > 0)
                Thread.Sleep(1);
        }
        ticks.Sort();
        return new Flight(coverage, cameraResident, (double)overCapacity / Math.Max(1, frames), ticks[(int)(0.95 * (ticks.Count - 1))], floorMax,
            errorFirst, errorAt60, errorAt10, rangeAt60, (int)(worker?.RunCount ?? 0), aero.AcceptedCount, aero.Estimate.CdA,
            impact.Time - t0, wall.Elapsed.TotalSeconds);
    }

    /// <summary>Fraction of the camera's own wanted pages (at the engine's last camera budget) that are resident.</summary>
    private static double CameraResidency(StreamingEngine engine, IPageSource source, in StreamingView view)
    {
        var wanted = new WantedSet();
        PageSelector.SelectFromCamera(view.Camera, new SelectionSettings { MaxLevel = 18, MaxPages = engine.LastCameraBudget }, source, wanted);
        int have = 0, total = 0;
        foreach (var (k, _) in wanted)
        {
            if (engine.Residency.IsKnownMissing(k)) continue;
            total++;
            if (engine.Residency.Pool.IsResident(k)) have++;
        }
        return total == 0 ? 1 : (double)have / total;
    }

    private static (PVec Position, PVec Velocity) StateAt(TrajectoryResult path, double t)
    {
        IReadOnlyList<PathSample> s = path.Samples;
        int i = 1;
        while (i < s.Count - 1 && s[i].Time < t) i++;
        PathSample a = s[i - 1], b = s[i];
        double f = b.Time > a.Time ? Math.Clamp((t - a.Time) / (b.Time - a.Time), 0, 1) : 0;
        return (path.PositionAt(t), a.Velocity + (b.Velocity - a.Velocity) * f);
    }

    private static double Gaussian(Random rng) =>
        Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
}

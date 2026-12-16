using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;
using EarthStream.Predict;
using CoreVec = EarthStream.Core.Vec3d;
using PredictVec = EarthStream.Predict.Vec3d;

namespace EarthStream.Prediction;

/// <summary>
/// The game-free glue between <see cref="EarthStream.Predict"/> and the streaming engine (research 07 §2.4, §3): the
/// planner settings from the budget, the worker's post-processor that expands a plan into a <see cref="PrefetchSet"/>,
/// and the snapshot assembled from plain values. Shared by the mod and the ShaderCheck replay, so the offline test
/// runs the same code as the game.
/// </summary>
public static class PrefetchBridge
{
    /// <summary>Planner options for a predictor ceiling of <paramref name="floorCeiling"/> pages (F_max).</summary>
    /// <param name="minTexelMeters">Texel of the finest level that ships (no point asking for finer).</param>
    public static PlannerOptions Planner(int floorCeiling, double minTexelMeters) => new()
    {
        MinTexelSize = double.IsFinite(minTexelMeters) && minTexelMeters > 0 ? minTexelMeters : 0.2,
        MaxPages = Math.Max(64, 2 * floorCeiling),
        MaxPagesPerLevel = 96,
        LandingPagesPerLevel = 40,
        LandingViewDistance = 100,
        MinViewDistance = 30,
    };

    /// <summary>The planner's camera from the main viewport (vertical field of view, height in pixels, SSE threshold).</summary>
    public static CameraModel Camera(double verticalFovRadians, int viewportHeight, double pixelsPerTexel) =>
        new(double.IsFinite(verticalFovRadians) && verticalFovRadians > 0 ? verticalFovRadians : 70 * Math.PI / 180,
            Math.Max(1, viewportHeight), Math.Max(0.25, pixelsPerTexel));

    /// <summary>
    /// The worker's post-processor: the plan's tile requests as page keys with absolute need times. Runs on the worker
    /// thread; <paramref name="source"/> must be safe to query from it (layer stacks are).
    /// </summary>
    public static PrefetchSet BuildSet(PredictionResult result, SelectionSettings selection, IPageSource? source, int maxPages,
        CancellationToken cancellation)
    {
        IReadOnlyList<TileRequest> tiles = result.Plan.Requests;
        var requests = new PrefetchRequest[tiles.Count];
        for (int i = 0; i < tiles.Count; i++)
        {
            TileRequest t = tiles[i];
            requests[i] = new PrefetchRequest(
                new ExternalRequest(ToCore(t.Direction), t.TexelSize, t.TimeUntilNeeded, t.Radius),
                t.Source == RequestSource.Landing ? PrefetchKind.Landing : PrefetchKind.Track);
        }
        PrefetchSet set = PrefetchSet.Build(requests, result.Plan.ReferenceTime, selection, source, maxPages, cancellation, result.Sequence);
        ImpactPoint? impact = result.Nominal.Impact;
        ImpactEllipse? ellipse = result.Dispersion.Ellipse;
        return set.WithTelemetry(
            impact is { } i0 ? ToCore(i0.Direction) : ellipse is { } e0 ? ToCore(e0.CenterDirection) : null,
            impact?.Time ?? ellipse?.Anchor.Time ?? double.NaN,
            ellipse?.SemiMajor ?? 0,
            ellipse?.SemiMinor ?? 0,
            ellipse?.IsLowConfidence ?? impact == null,
            result.Nominal.Outcome.ToString());
    }

    /// <summary>
    /// A snapshot from plain values (everything the game hands over), with the aero from <paramref name="aero"/>. A
    /// guessed (not yet measured) aero widens the drag dispersion so the ellipse says so.
    /// </summary>
    public static PredictionSnapshot Snapshot(VehicleState state, BodyModel body, AeroEstimate aero, CameraModel camera,
        PlannerOptions planner, object? tag = null)
    {
        DispersionOptions dispersion = aero.FromMeasurement
            ? DispersionOptions.Default
            : DispersionOptions.Default with { DragFraction = 0.4 };
        return new PredictionSnapshot(state, body, aero.ToAeroModel(), camera, PredictorOptions.Default with { Horizon = 1800 },
            dispersion, planner, RunDispersion: true) { Tag = tag };
    }

    /// <summary>
    /// The acceptance measure (research 07 §7): pages of <paramref name="level"/> with data that touch the disc of
    /// r_L = 100 m x 2^(18-L) (at most 5 km) around <paramref name="impact"/>, and how many of them are resident.
    /// </summary>
    public static (int Have, int Total) ImpactCoverage(PagePool pool, IPageSource source, CoreVec impact, int level,
        double radius = 6_371_000)
    {
        double reach = Math.Min(100.0 * Math.Pow(2, 18 - level), 5_000) / radius;
        PageKey start = PageKey.FromDirection(impact, level);
        var seen = new HashSet<ulong> { start.Value };
        var queue = new Queue<PageKey>();
        queue.Enqueue(start);
        int have = 0, total = 0;
        while (queue.Count > 0 && seen.Count < 4096)
        {
            PageKey k = queue.Dequeue();
            PageBounds b = PageGeometry.GetBounds(k);
            if (CoreVec.AngleBetween(impact, b.CentreDirection) - b.CapAngle > reach) continue;
            if (source.HasPage(k))
            {
                total++;
                if (pool.IsResident(k)) have++;
            }
            foreach (PageKey nb in PageGeometry.Neighbours8(k))
                if (seen.Add(nb.Value)) queue.Enqueue(nb);
        }
        return (have, total);
    }

    public static CoreVec ToCore(PredictVec v) => new(v.X, v.Y, v.Z);
    public static PredictVec ToPredict(CoreVec v) => new(v.X, v.Y, v.Z);
}

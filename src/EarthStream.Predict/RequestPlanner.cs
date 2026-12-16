namespace EarthStream.Predict;

/// <summary>
/// The view model that turns distance into required ground resolution. A texel must not span more than
/// <see cref="SseThresholdPx"/> screen pixels when seen from distance d, so texel = d x <see cref="TexelPerMetre"/>.
/// </summary>
/// <param name="VerticalFov">Vertical field of view, rad.</param>
/// <param name="ViewportHeightPx">Viewport height, px.</param>
/// <param name="SseThresholdPx">Allowed screen-space error, px (1 = one texel per pixel).</param>
public sealed record CameraModel(double VerticalFov, double ViewportHeightPx, double SseThresholdPx = 1.0)
{
    /// <summary>Texel size needed per metre of view distance.</summary>
    public double TexelPerMetre => 2 * Math.Tan(0.5 * VerticalFov) / ViewportHeightPx * SseThresholdPx;

    public double TexelForDistance(double distance) => distance * TexelPerMetre;

    public double DistanceForTexel(double texel) => texel / TexelPerMetre;
}

public sealed record PlannerOptions
{
    /// <summary>Upper bound on the number of requests returned.</summary>
    public int MaxRequests { get; init; } = 512;

    /// <summary>
    /// Finest texel ever requested, m. The default is the finest level in docs/format.md (L18, about 0.2 m at a face
    /// centre); the mod should set it from the finest level actually shipped (layer.json), since asking for finer than
    /// exists only inflates the page estimates.
    /// </summary>
    public double MinTexelSize { get; init; } = 0.2;

    /// <summary>Coarsest texel worth requesting, m. Anything coarser is pinned resident anyway.</summary>
    public double MaxTexelSize { get; init; } = 2000;

    /// <summary>The camera is assumed never nearer the ground than this, m (floors the finest track requirement).</summary>
    public double MinViewDistance { get; init; } = 30;

    /// <summary>Camera distance from the landing site at touchdown, m. Sets the finest landing-disc level.</summary>
    public double LandingViewDistance { get; init; } = 100;

    /// <summary>Track ground points are spaced this many times the height above ground.</summary>
    public double TrackSpacingFactor { get; init; } = 1.0;

    /// <summary>
    /// Each track point asks for its own level plus this many coarser levels (x2 each), with their own, earlier,
    /// need times, so a coarse version arrives before the fine one.
    /// </summary>
    public int LadderSteps { get; init; } = 2;

    /// <summary>Weights fall off as 1 / (1 + t / this), s: later needs are less certain.</summary>
    public double TimeDecay { get; init; } = 300;

    public double TrackWeight { get; init; } = 0.6;
    public double LandingWeight { get; init; } = 1.0;

    /// <summary>
    /// A landing level needed out to distance d from touchdown covers at most this x d of impact uncertainty
    /// beyond d. Coarse levels (large d) therefore span the whole ellipse, while the finest levels cover only a few
    /// times their own reach around the nominal and sharpen as the ellipse shrinks on later replans. Without the
    /// cap a 200 km wide ellipse would ask for 0.2 m texels over all of it.
    /// </summary>
    public double LandingUncertaintyFactor { get; init; } = 1.0;

    /// <summary>
    /// Under this time to impact, s, the ellipse is ignored and the landing disc centres on the nominal impact alone
    /// (research 02 §1.7: by then the remaining spread is small and replans track the nominal).
    /// </summary>
    public double CollapseTimeToImpact { get; init; } = 60;

    /// <summary>
    /// Ignore the ellipse regardless of time, e.g. when an external guidance plan (AFC) fixes the landing site.
    /// </summary>
    public bool CollapseEllipse { get; init; }

    /// <summary>
    /// Semi-axes of a low-confidence ellipse (some dispersion runs never landed, so the true spread is larger than
    /// the impacts show) are multiplied by this before planning.
    /// </summary>
    public double LowConfidenceGrowth { get; init; } = 1.5;

    /// <summary>Payload texels along one side of a page (docs/format.md: 240), for page estimates.</summary>
    public int PageTexels { get; init; } = 240;

    /// <summary>
    /// Page budget for the landing discs of one level, as estimated by <see cref="RequestPlanner.EstimatePages"/>.
    /// The uncertainty a level covers is reduced until it fits.
    /// </summary>
    public double LandingPagesPerLevel { get; init; } = 192;

    /// <summary>
    /// Page budget for all requests of one level (their estimated union, see <see cref="RequestPlan.EstimatedPages"/>).
    /// The soonest-needed requests keep their place.
    /// </summary>
    public double MaxPagesPerLevel { get; init; } = 256;

    /// <summary>
    /// Page budget for the whole plan, filled coarse level first. With the defaults the per-level budget binds first
    /// (14 levels from 0.2 m to 2 km x 256 pages = 3584), so this is a backstop for callers who raise that one. The
    /// split across pools (research 01: global BC1 levels, 1024-2048 BC7 layers for L12-L18) is the residency
    /// layer's call; this only guarantees the plan never implies unbounded work.
    /// </summary>
    public double MaxPages { get; init; } = 4096;

    public static PlannerOptions Default { get; } = new();
}

public enum RequestSource { Track, Landing }

/// <summary>
/// One prefetch request: make ground within <see cref="Radius"/> of <see cref="Direction"/> resident at
/// <see cref="TexelSize"/> or finer within <see cref="TimeUntilNeeded"/> seconds.
/// </summary>
/// <param name="Direction">Unit CCF direction of the disc centre (convert to face/page with the format.md cube mapping).</param>
/// <param name="TexelSize">Required ground texel size, m.</param>
/// <param name="Radius">Ground radius of the disc that needs it, m.</param>
/// <param name="TimeUntilNeeded">Seconds from the plan's reference time until it is first needed (0 = now).</param>
/// <param name="Weight">Priority weight in (0, 1]; higher is more important.</param>
/// <param name="Source">Which part of the planner made it.</param>
public readonly record struct TileRequest(
    Vec3d Direction, double TexelSize, double Radius, double TimeUntilNeeded, double Weight, RequestSource Source);

/// <summary>A bounded request list, ordered by need time (then coarse before fine).</summary>
/// <param name="Requests">The requests, soonest first.</param>
/// <param name="ReferenceTime">Absolute time the need times count from (the snapshot time), s.</param>
/// <param name="CandidateCount">Requests generated before merging and trimming.</param>
/// <param name="EstimatedPages">
/// Estimated pages the plan implies: the union of each level's discs over the page area, counted as an upper bound
/// (see the planner's trim), never above <see cref="PlannerOptions.MaxPages"/>. Pages of different levels add up.
/// </param>
/// <param name="EllipseCollapsed">True when the landing disc ignored the ellipse (close to impact, or told to).</param>
public sealed record RequestPlan(IReadOnlyList<TileRequest> Requests, double ReferenceTime, int CandidateCount,
    double EstimatedPages = 0, bool EllipseCollapsed = false)
{
    public static RequestPlan Empty(double referenceTime) => new([], referenceTime, 0);
}

/// <summary>
/// Turns a predicted path into prefetch requests. Along the ground track, each ground point needs the resolution of
/// its closest approach and needs it from the first time the path comes that close. Around the impact, a landing
/// disc asks for resolution proportional to distance from the touchdown point, with each level covering as much of
/// the ellipse as its reach and page budget allow. Overlapping requests are merged and the list is cut by level,
/// finest first, against a request count and page budgets, so under load every area keeps its coarse levels and the
/// plan never implies unbounded work.
/// </summary>
public static class RequestPlanner
{
    /// <summary>Builds the request plan for one prediction.</summary>
    /// <param name="path">The nominal path.</param>
    /// <param name="ellipse">The dispersion ellipse, or null.</param>
    /// <param name="body">The body the path was predicted for (radius, terrain).</param>
    /// <param name="camera">View model that turns distance into texel size.</param>
    /// <param name="referenceTime">Absolute time the request need times count from, s.</param>
    /// <param name="options">Planner settings, or null for the defaults.</param>
    /// <param name="cancellation">
    /// Checked between ground points (each one costs terrain lookups); a cancelled plan comes back empty.
    /// </param>
    public static RequestPlan Plan(TrajectoryResult path, ImpactEllipse? ellipse, BodyModel body, CameraModel camera,
        double referenceTime, PlannerOptions? options = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(camera);
        options ??= PlannerOptions.Default;
        if (path.Samples.Count < 2 || !(camera.TexelPerMetre > 0))
            return RequestPlan.Empty(referenceTime);

        var candidates = new List<TileRequest>(256);
        AddTrackRequests(path, body, camera, referenceTime, options, candidates, cancellation);

        // Land around the nominal impact; if the nominal misses but some dispersion runs land, around their ellipse.
        bool collapsed = false;
        ImpactPoint? touchdown = path.Impact ?? ellipse?.Anchor;
        if (touchdown is ImpactPoint impact)
            collapsed = AddLandingRequests(path, impact, ellipse, body, camera, referenceTime, options, candidates, cancellation);
        if (cancellation.IsCancellationRequested)
            return RequestPlan.Empty(referenceTime);

        List<TileRequest> merged = Merge(candidates, body.MeanRadius, options.MinTexelSize);
        List<TileRequest> trimmed = Trim(merged, options, body.MeanRadius, out double pages);
        trimmed.Sort((a, b) =>
        {
            int c = a.TimeUntilNeeded.CompareTo(b.TimeUntilNeeded);
            return c != 0 ? c : b.TexelSize.CompareTo(a.TexelSize);
        });
        return new RequestPlan(trimmed, referenceTime, candidates.Count, pages, collapsed);
    }

    /// <summary>
    /// True when a new impact has moved far enough from the one the current request set was planned for to be worth
    /// replacing the set (research 02 §1.7: more than a fraction of the ellipse size). Avoids churn from jitter.
    /// </summary>
    public static bool ShouldReplan(Vec3d plannedImpactDirection, Vec3d newImpactDirection, ImpactEllipse? ellipse,
        double radius, double fraction = 0.25, double minimumMove = 250)
    {
        double moved = Geo.GroundDistance(plannedImpactDirection, newImpactDirection, radius);
        double size = ellipse?.SemiMajor ?? 0;
        return moved > Math.Max(fraction * size, minimumMove);
    }

    /// <summary>
    /// Pages one request implies on its own: its disc area over one page's ground area, at least 1. Summed over
    /// overlapping requests this overstates their union; the plan's <see cref="RequestPlan.EstimatedPages"/> does not.
    /// </summary>
    public static double EstimatePages(in TileRequest request, int pageTexels = 240)
    {
        double side = pageTexels * request.TexelSize;
        return Math.Max(1, Math.PI * request.Radius * request.Radius / (side * side));
    }

    /// <summary>Disc radius whose <see cref="EstimatePages"/> is <paramref name="pages"/>.</summary>
    private static double RadiusForPages(double pages, double texel, int pageTexels) =>
        pageTexels * texel * Math.Sqrt(Math.Max(pages, 0) / Math.PI);

    private static void AddTrackRequests(TrajectoryResult path, BodyModel body, CameraModel camera, double now,
        PlannerOptions o, List<TileRequest> output, CancellationToken cancellation)
    {
        IReadOnlyList<PathSample> s = path.Samples;
        double k = camera.TexelPerMetre;
        double maxHeightOfInterest = camera.DistanceForTexel(o.MaxTexelSize);

        // Walk the ground track and drop a ground point whenever we have moved one spacing (proportional to height,
        // since that is roughly the footprint over which the required resolution stays the same).
        Vec3d? last = null;
        double lastSpacing = 0;
        for (int i = 0; i < s.Count; i++)
        {
            if (cancellation.IsCancellationRequested)
                return;
            if (s[i].Time < now && i + 1 < s.Count && s[i + 1].Time < now)
                continue; // already flown
            Vec3d nadir = s[i].Position.NormalizedOrZero();
            double ground = body.MeanRadius + body.SurfaceHeight(nadir);
            double height = s[i].Position.Length - ground;
            if (height > maxHeightOfInterest)
            {
                last = null; // too high for anything but the pinned levels; restart spacing when we come down
                continue;
            }
            double spacing = o.TrackSpacingFactor * Math.Max(height, o.MinViewDistance);

            if (last is Vec3d prev)
            {
                double gap = Geo.GroundDistance(prev, nadir, ground);
                if (gap < Math.Min(spacing, lastSpacing))
                    continue;
                // Fill a long gap between samples with interpolated points so the track has no holes.
                int fill = (int)Math.Min(Math.Floor(gap / Math.Max(spacing, 1)) - 1, 64);
                for (int f = 1; f <= fill; f++)
                {
                    Vec3d mid = Slerp(prev, nadir, (double)f / (fill + 1));
                    AddTrackPoint(path, body, camera, now, o, mid, spacing, k, output);
                }
            }
            AddTrackPoint(path, body, camera, now, o, nadir, spacing, k, output);
            last = nadir;
            lastSpacing = spacing;
        }
    }

    private static void AddTrackPoint(TrajectoryResult path, BodyModel body, CameraModel camera, double now,
        PlannerOptions o, Vec3d direction, double spacing, double k, List<TileRequest> output)
    {
        Vec3d ground = direction * (body.MeanRadius + body.SurfaceHeight(direction));
        (double closest, _) = ClosestApproach(path.Samples, ground);
        double dMin = Math.Max(closest, o.MinViewDistance);
        double texel = Math.Max(k * dMin, o.MinTexelSize);
        // Its own level plus LadderSteps coarser ones.
        for (int step = 0; step <= Math.Max(0, o.LadderSteps) && texel <= o.MaxTexelSize; step++, texel *= 2)
        {
            double d = texel / k;
            // The disc of neighbours whose closest approach is within this level's reach, at least half-overlapping
            // the next track point's disc so the swath has no gaps.
            double radius = Math.Max(Math.Sqrt(Math.Max(d * d - dMin * dMin, 0)), 0.75 * spacing);
            double tNeed = Math.Max(FirstTimeWithin(path.Samples, ground, d) - now, 0);
            output.Add(new TileRequest(direction, texel, radius, tNeed, Decay(o.TrackWeight, tNeed, o), RequestSource.Track));
        }
    }

    /// <summary>
    /// The landing disc. Level j (texel t_j) is needed out to d_j = t_j / k from wherever the vehicle lands, so with
    /// the landing point uncertain inside the ellipse it is needed out to d_j beyond every point of the ellipse. Each
    /// level covers min(ellipse, <see cref="PlannerOptions.LandingUncertaintyFactor"/> x d_j) of that uncertainty,
    /// then shrinks until its discs fit <see cref="PlannerOptions.LandingPagesPerLevel"/>. Returns whether the
    /// ellipse was collapsed.
    /// </summary>
    private static bool AddLandingRequests(TrajectoryResult path, ImpactPoint impact, ImpactEllipse? ellipse,
        BodyModel body, CameraModel camera, double now, PlannerOptions o, List<TileRequest> output,
        CancellationToken cancellation)
    {
        double k = camera.TexelPerMetre;
        double groundRadius = body.MeanRadius + impact.SurfaceHeight;
        Vec3d up = impact.Direction;
        double tImpact = Math.Max(impact.Time - now, 0);

        bool collapse = ellipse == null || o.CollapseEllipse || tImpact < o.CollapseTimeToImpact;
        double a = 0, b = 0;
        Vec3d major = Geo.TangentFrame(up).East;
        if (!collapse)
        {
            double grow = ellipse!.IsLowConfidence ? Math.Max(o.LowConfidenceGrowth, 1) : 1;
            a = ellipse.SemiMajor * grow;
            b = ellipse.SemiMinor * grow;
            major = ellipse.MajorAxis;
        }

        double texel = Math.Max(k * Math.Max(o.LandingViewDistance, o.MinViewDistance), o.MinTexelSize);
        for (; texel <= o.MaxTexelSize; texel *= 2)
        {
            if (cancellation.IsCancellationRequested)
                break;
            double d = texel / k;
            LandingLayout layout = FitLandingLayout(d, a, b, o.LandingUncertaintyFactor * d, texel, o);
            for (int m = -layout.PerSide; m <= layout.PerSide; m++)
            {
                double offset = layout.PerSide == 0 ? 0 : layout.CentreReach * m / layout.PerSide;
                double angle = offset / groundRadius;
                Vec3d dir = (up * Math.Cos(angle) + major * Math.Sin(angle)).NormalizedOrZero();
                Vec3d centre = dir * groundRadius;
                double tNeed = Math.Min(Math.Max(FirstTimeWithin(path.Samples, centre, d + layout.Radius) - now, 0), tImpact);
                output.Add(new TileRequest(dir, texel, layout.Radius, tNeed, Decay(o.LandingWeight, tNeed, o), RequestSource.Landing));
            }
        }
        return collapse;
    }

    /// <summary>Discs of one landing level: <see cref="PerSide"/> each side of the centre, out to <see cref="CentreReach"/>.</summary>
    private readonly record struct LandingLayout(double Radius, double CentreReach, int PerSide);

    /// <summary>
    /// Lays out one landing level: discs of radius d + (covered minor-axis uncertainty) strung along the major axis.
    /// If that is over the level's page budget, the major-axis coverage is cut back first (down to the minor), then
    /// both, and as a last resort the bare disc itself shrinks below d.
    /// </summary>
    private static LandingLayout FitLandingLayout(double d, double a, double b, double cover, double texel, PlannerOptions o)
    {
        double across = Math.Min(b, cover);
        double along = Math.Min(a, cover);
        double pageArea = Square(o.PageTexels * texel);
        for (int attempt = 0; attempt < 64; attempt++)
        {
            LandingLayout layout = Layout(d, across, along);
            // The discs' union is inside a stadium: the centre disc plus a band 2R wide out to each end centre.
            double pages = (Math.PI * layout.Radius * layout.Radius + 4 * layout.Radius * layout.CentreReach) / pageArea;
            if (pages <= o.LandingPagesPerLevel)
                return layout;
            if (along > across)
                along = Math.Max(across, along * 0.75);
            else if (across > 0)
            {
                across = across < 1e-3 * d ? 0 : across * 0.75;
                along = across;
            }
            else
                break;
        }
        // Even a bare disc of reach d is over budget (a very narrow field of view): keep the centre, as large as fits.
        return new LandingLayout(RadiusForPages(o.LandingPagesPerLevel, texel, o.PageTexels), 0, 0);

        static LandingLayout Layout(double d, double across, double along)
        {
            double radius = d + across;
            // A centre disc already reaches +/-across along the major axis; further discs carry it to +/-along. Their
            // spacing keeps the band |minor| <= across fully covered between neighbouring discs.
            double centreReach = Math.Max(along - across, 0);
            double spacing = 2 * Math.Sqrt(Math.Max(radius * radius - across * across, 0));
            int perSide = centreReach > 0 && spacing > 0 ? (int)Math.Min(Math.Ceiling(centreReach / spacing), 32) : 0;
            return new LandingLayout(radius, perSide > 0 ? centreReach : 0, perSide);
        }
    }

    private static double Square(double x) => x * x;

    private static double Decay(double weight, double tNeed, PlannerOptions o) =>
        o.TimeDecay > 0 ? weight / (1 + tNeed / o.TimeDecay) : weight;

    /// <summary>
    /// Closest distance from the path to <paramref name="point"/>: the nearest sample, refined on its two adjacent
    /// chords. Samples are dense near the ground (the step is capped by altitude), so chords are accurate enough.
    /// </summary>
    internal static (double Distance, int Index) ClosestApproach(IReadOnlyList<PathSample> s, Vec3d point)
    {
        int best = 0;
        double best2 = double.PositiveInfinity;
        for (int i = 0; i < s.Count; i++)
        {
            double d2 = (s[i].Position - point).LengthSquared;
            if (d2 < best2) { best2 = d2; best = i; }
        }
        double dist = Math.Sqrt(best2);
        if (best > 0) dist = Math.Min(dist, SegmentDistance(s[best - 1].Position, s[best].Position, point));
        if (best + 1 < s.Count) dist = Math.Min(dist, SegmentDistance(s[best].Position, s[best + 1].Position, point));
        return (dist, best);
    }

    /// <summary>
    /// First absolute time the path comes within <paramref name="distance"/> of <paramref name="point"/>, linearly
    /// interpolated between samples; the time of closest approach if it never does.
    /// </summary>
    internal static double FirstTimeWithin(IReadOnlyList<PathSample> s, Vec3d point, double distance)
    {
        double prev = double.PositiveInfinity;
        for (int i = 0; i < s.Count; i++)
        {
            double d = (s[i].Position - point).Length;
            if (d <= distance)
            {
                if (i == 0 || !double.IsFinite(prev))
                    return s[i].Time;
                double f = (prev - distance) / (prev - d);
                return s[i - 1].Time + f * (s[i].Time - s[i - 1].Time);
            }
            prev = d;
        }
        return s[ClosestApproach(s, point).Index].Time;
    }

    private static double SegmentDistance(Vec3d a, Vec3d b, Vec3d p)
    {
        Vec3d ab = b - a;
        double len2 = ab.LengthSquared;
        double f = len2 > 0 ? Math.Clamp(Vec3d.Dot(p - a, ab) / len2, 0, 1) : 0;
        return (a + ab * f - p).Length;
    }

    private static Vec3d Slerp(Vec3d a, Vec3d b, double f)
    {
        double angle = Vec3d.AngleBetween(a, b);
        if (angle < 1e-12)
            return a;
        double s = Math.Sin(angle);
        return (a * (Math.Sin((1 - f) * angle) / s) + b * (Math.Sin(f * angle) / s)).NormalizedOrZero();
    }

    /// <summary>
    /// Merges requests of the same level (power-of-two texel bucket) when one disc already holds the other, keeping
    /// the earlier need time and the higher weight. Processed largest disc first so big discs absorb small ones.
    /// </summary>
    internal static List<TileRequest> Merge(List<TileRequest> candidates, double radius, double minTexel)
    {
        var result = new List<TileRequest>(candidates.Count);
        foreach (IGrouping<int, TileRequest> bucket in candidates.GroupBy(r => Bucket(r.TexelSize, minTexel)))
        {
            var kept = new List<TileRequest>();
            foreach (TileRequest c in bucket.OrderByDescending(r => r.Radius))
            {
                int into = -1;
                for (int i = 0; i < kept.Count; i++)
                {
                    double gap = Geo.GroundDistance(kept[i].Direction, c.Direction, radius);
                    if (gap + c.Radius <= kept[i].Radius * 1.05) { into = i; break; }
                }
                if (into < 0)
                {
                    kept.Add(c);
                    continue;
                }
                TileRequest k = kept[into];
                kept[into] = k with
                {
                    TexelSize = Math.Min(k.TexelSize, c.TexelSize),
                    TimeUntilNeeded = Math.Min(k.TimeUntilNeeded, c.TimeUntilNeeded),
                    Weight = Math.Max(k.Weight, c.Weight),
                    Source = c.Source == RequestSource.Landing ? RequestSource.Landing : k.Source,
                };
            }
            result.AddRange(kept);
        }
        return result;
    }

    /// <summary>
    /// Cuts by level, not area (research 02 §1.6): coarse levels are kept first, then, within a level, the soonest
    /// needed. A request is kept only while the count, its level's page budget and the plan's page budget all have
    /// room for the pages it adds (<see cref="AddedPages"/>). The first request of a level that alone overflows the
    /// room is shrunk to fit rather than dropped, so each level keeps its most urgent area.
    /// </summary>
    private static List<TileRequest> Trim(List<TileRequest> requests, PlannerOptions o, double bodyRadius, out double totalPages)
    {
        var kept = new List<TileRequest>(Math.Min(requests.Count, Math.Max(o.MaxRequests, 0)));
        var inLevel = new List<TileRequest>();
        double levelPages = 0;
        totalPages = 0;
        int level = int.MinValue;
        foreach (TileRequest candidate in requests
                     .OrderByDescending(r => Bucket(r.TexelSize, o.MinTexelSize))
                     .ThenBy(r => r.TimeUntilNeeded)
                     .ThenByDescending(r => r.Weight))
        {
            if (kept.Count >= o.MaxRequests)
                break;
            int bucket = Bucket(candidate.TexelSize, o.MinTexelSize);
            if (bucket != level)
            {
                level = bucket;
                levelPages = 0;
                inLevel.Clear();
            }
            TileRequest r = candidate;
            double room = Math.Min(o.MaxPagesPerLevel - levelPages, o.MaxPages - totalPages);
            double added = AddedPages(r, inLevel, bodyRadius, o.PageTexels);
            if (added > room)
            {
                if (inLevel.Count > 0 || room < 1)
                    continue;
                r = r with { Radius = RadiusForPages(room, r.TexelSize, o.PageTexels) };
                added = AddedPages(r, inLevel, bodyRadius, o.PageTexels);
            }
            kept.Add(r);
            inLevel.Add(r);
            levelPages += added;
            totalPages += added;
        }
        return kept;
    }

    // How many of the level's most recently kept discs a new one is compared with. Track discs are kept roughly in
    // along-track order, so the biggest overlap is almost always with one of the last few.
    private const int OverlapLookback = 16;

    /// <summary>
    /// Pages a request adds to those already kept at its level: its own pages (at least one) less its largest
    /// overlap with one recent kept disc. Track discs overlap their neighbours heavily, so summing whole discs would
    /// overstate a swath several times over; subtracting only the largest single overlap keeps the running total an
    /// upper bound on the true union.
    /// </summary>
    private static double AddedPages(in TileRequest r, List<TileRequest> kept, double bodyRadius, int pageTexels)
    {
        double side = pageTexels * r.TexelSize;
        double own = Math.Max(Math.PI * r.Radius * r.Radius, side * side);
        double overlap = 0;
        for (int i = Math.Max(0, kept.Count - OverlapLookback); i < kept.Count; i++)
        {
            double gap = Geo.GroundDistance(kept[i].Direction, r.Direction, bodyRadius);
            overlap = Math.Max(overlap, LensArea(r.Radius, kept[i].Radius, gap));
        }
        return Math.Max(own - overlap, 0) / (side * side);
    }

    /// <summary>Area shared by two discs of radii r1, r2 whose centres are d apart (flat approximation), m^2.</summary>
    internal static double LensArea(double r1, double r2, double d)
    {
        if (d >= r1 + r2)
            return 0;
        double rMin = Math.Min(r1, r2);
        if (d <= Math.Abs(r1 - r2))
            return Math.PI * rMin * rMin;
        double a1 = Math.Acos(Math.Clamp((d * d + r1 * r1 - r2 * r2) / (2 * d * r1), -1, 1));
        double a2 = Math.Acos(Math.Clamp((d * d + r2 * r2 - r1 * r1) / (2 * d * r2), -1, 1));
        double k = (-d + r1 + r2) * (d + r1 - r2) * (d - r1 + r2) * (d + r1 + r2);
        return r1 * r1 * a1 + r2 * r2 * a2 - 0.5 * Math.Sqrt(Math.Max(k, 0));
    }

    internal static int Bucket(double texel, double minTexel) =>
        (int)Math.Floor(Math.Log2(Math.Max(texel, minTexel) / minTexel) + 1e-9);
}

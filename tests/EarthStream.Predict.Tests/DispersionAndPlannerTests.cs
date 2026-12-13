using EarthStream.Predict;
using static EarthStream.Predict.Tests.Fixtures;

namespace EarthStream.Predict.Tests;

public class DispersionAndPlannerTests
{
    private static readonly CameraModel Camera = new(60 * Deg, 1440);

    private static DispersionResult Entry(double bankDeg = 30) =>
        DispersionAnalysis.Run(EntryState(120_000, 7500, -1.5), AirEarth(rotating: true), CapsuleRow(bankDeg));

    [Fact]
    public void Ellipse_contains_every_variant_impact_and_the_margin()
    {
        DispersionResult d = Entry();
        Assert.Equal(6, d.Variants.Count);
        ImpactEllipse e = d.Ellipse!;
        double ground = EarthRadius;
        foreach (DispersionRun run in d.Variants)
            Assert.True(e.Contains(run.Result.Impact!.Value.Direction, ground), $"{run.Case} outside the ellipse");
        Assert.True(e.SemiMajor >= e.SemiMinor);
        Assert.True(e.Margin >= 1000);
        Assert.Equal(1, e.MajorAxis.Length, 9);
        Assert.Equal(0, Vec3d.Dot(e.MajorAxis, e.MinorAxis), 9);
        Assert.Equal(0, Vec3d.Dot(e.MajorAxis, e.CenterDirection), 9);
    }

    [Fact]
    public void Drag_dispersion_lies_mostly_down_range()
    {
        // Ballistic, equatorial, still body: only drag variants run and they differ only down-range, so the major
        // axis is the local east at the impact.
        DispersionResult d = DispersionAnalysis.Run(EntryState(120_000, 7500, -1.5), AirEarth(false), Ballistic(10),
            options: new DispersionOptions { MinMargin = 0, MarginFraction = 0 });
        Assert.Equal(2, d.Variants.Count);
        ImpactEllipse e = d.Ellipse!;
        Vec3d east = Geo.TangentFrame(e.CenterDirection).East;
        Assert.True(Math.Abs(Vec3d.Dot(e.MajorAxis, east)) > 0.99, $"major axis {e.MajorAxis}, east {east}");
        double high = Geo.GroundDistance(EntryState(0, 0, 0).Position, d.Variants[0].Result.Impact!.Value.Direction, EarthRadius);
        double low = Geo.GroundDistance(EntryState(0, 0, 0).Position, d.Variants[1].Result.Impact!.Value.Direction, EarthRadius);
        Assert.True(high < low, "more drag should land short");
    }

    [Fact]
    public void Planner_is_bounded_and_sorted_by_need_time()
    {
        DispersionResult d = Entry();
        var options = new PlannerOptions { MaxRequests = 64 };
        RequestPlan plan = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime, options);
        Assert.InRange(plan.Requests.Count, 1, 64);
        Assert.True(plan.CandidateCount > plan.Requests.Count);
        for (int i = 1; i < plan.Requests.Count; i++)
            Assert.True(plan.Requests[i].TimeUntilNeeded >= plan.Requests[i - 1].TimeUntilNeeded);
        foreach (TileRequest r in plan.Requests)
        {
            Assert.InRange(r.TexelSize, options.MinTexelSize, options.MaxTexelSize);
            Assert.InRange(r.Weight, 0, 1);
            Assert.InRange(r.TimeUntilNeeded, 0, d.Nominal.Impact!.Value.Time - d.Nominal.StartTime + 1e-9);
            Assert.Equal(1, r.Direction.Length, 9);
        }
    }

    /// <summary>No count or page limits, to test what the planner asks for before the budgets cut it.</summary>
    private static readonly PlannerOptions Unbounded = new()
    {
        MaxRequests = 100_000, MaxPages = 1e12, MaxPagesPerLevel = 1e12, LandingPagesPerLevel = 1e12,
    };

    [Fact]
    public void Planner_resolution_gets_finer_towards_the_impact()
    {
        DispersionResult d = Entry();
        RequestPlan plan = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime, Unbounded);
        Vec3d impact = d.Nominal.Impact!.Value.Direction;

        // The finest texel inside each distance band from the impact must not get finer as the band moves out.
        double[] edges = [0, 1_000, 3_000, 10_000, 30_000, 100_000, 300_000, 1_000_000, 3_000_000];
        double previousFinest = 0;
        int populated = 0;
        for (int b = 0; b + 1 < edges.Length; b++)
        {
            var inBand = plan.Requests
                .Where(r => Geo.GroundDistance(r.Direction, impact, EarthRadius) is var g && g >= edges[b] && g < edges[b + 1])
                .ToList();
            if (inBand.Count == 0)
                continue;
            populated++;
            double finest = inBand.Min(r => r.TexelSize);
            Assert.True(finest >= previousFinest, $"band {edges[b] / 1000}-{edges[b + 1] / 1000} km: finest {finest:F2} m < {previousFinest:F2} m");
            previousFinest = finest;
        }
        Assert.True(populated >= 4, "requests should span several distance bands");
        Assert.Equal(PlannerOptions.Default.MinTexelSize, plan.Requests.Min(r => r.TexelSize), 9);
    }

    [Fact]
    public void Page_budgets_keep_the_soonest_need_of_every_level()
    {
        // The default budgets cut a long entry's plan to a rolling horizon: whatever a level loses, it keeps its
        // most urgent track request, and the finest landing level survives. (Landing discs are compared only for
        // presence: the budget resizes them, which moves their need times.)
        DispersionResult d = Entry();
        RequestPlan all = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime, Unbounded);
        RequestPlan cut = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime);
        Assert.True(cut.EstimatedPages < all.EstimatedPages);
        int compared = 0;
        foreach (IGrouping<int, TileRequest> level in all.Requests.GroupBy(r => RequestPlanner.Bucket(r.TexelSize, 0.2)))
        {
            Assert.Contains(cut.Requests, r => RequestPlanner.Bucket(r.TexelSize, 0.2) == level.Key);
            if (level.MinBy(r => r.TimeUntilNeeded).Source != RequestSource.Track)
                continue;
            compared++;
            double soonest = level.Min(r => r.TimeUntilNeeded);
            Assert.Contains(cut.Requests, r => RequestPlanner.Bucket(r.TexelSize, 0.2) == level.Key && r.TimeUntilNeeded == soonest);
        }
        Assert.True(compared >= 3);
        Assert.Contains(cut.Requests, r => r.Source == RequestSource.Landing && r.TexelSize == PlannerOptions.Default.MinTexelSize);
    }

    [Fact]
    public void Landing_disc_texel_grows_with_ring_size_and_covers_the_ellipse()
    {
        DispersionResult d = Entry();
        RequestPlan plan = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime);
        var landing = plan.Requests.Where(r => r.Source == RequestSource.Landing).ToList();
        Assert.NotEmpty(landing);

        // Bigger discs carry coarser texels, so resolution is proportional to distance from touchdown.
        var byLevel = landing.GroupBy(r => RequestPlanner.Bucket(r.TexelSize, 0.1)).OrderBy(g => g.Key).ToList();
        for (int i = 1; i < byLevel.Count; i++)
            Assert.True(byLevel[i].Max(r => r.Radius) > byLevel[i - 1].Max(r => r.Radius));

        // Some coarse landing level spans the whole ellipse along its major axis.
        ImpactEllipse e = d.Ellipse!;
        Vec3d farEnd = (e.CenterDirection * EarthRadius + e.MajorAxis * (0.9 * e.SemiMajor)).NormalizedOrZero();
        Assert.Contains(landing, r => Geo.GroundDistance(r.Direction, farEnd, EarthRadius) <= r.Radius);
    }

    [Fact]
    public void Track_requests_are_needed_earlier_for_coarser_levels_at_the_same_place()
    {
        DispersionResult d = Entry();
        var options = new PlannerOptions { MaxRequests = 100_000 };
        RequestPlan plan = RequestPlanner.Plan(d.Nominal, null, AirEarth(true), Camera, d.Nominal.StartTime, options);
        Vec3d impact = d.Nominal.Impact!.Value.Direction;
        // Near the impact the coarsest request is needed no later than the finest.
        var near = plan.Requests.Where(r => Geo.GroundDistance(r.Direction, impact, EarthRadius) < 2000).ToList();
        TileRequest finest = near.MinBy(r => r.TexelSize);
        TileRequest coarsest = near.MaxBy(r => r.TexelSize);
        Assert.True(coarsest.TimeUntilNeeded <= finest.TimeUntilNeeded);
    }

    [Fact]
    public void Merge_absorbs_discs_inside_a_larger_disc_of_the_same_level()
    {
        Vec3d a = Geo.Direction(0, 0), b = Geo.Direction(0, 100.0 / EarthRadius);
        var requests = new List<TileRequest>
        {
            new(a, 10, 1000, 50, 0.5, RequestSource.Track),
            new(b, 11, 200, 20, 0.9, RequestSource.Track),   // inside, same level -> merged
            new(b, 3, 200, 10, 0.9, RequestSource.Track),    // finer level -> kept
        };
        List<TileRequest> merged = RequestPlanner.Merge(requests, EarthRadius, 0.1);
        Assert.Equal(2, merged.Count);
        TileRequest big = merged.Single(r => r.Radius == 1000);
        Assert.Equal(20, big.TimeUntilNeeded);
        Assert.Equal(0.9, big.Weight);
        Assert.Equal(10, big.TexelSize);
    }

    [Fact]
    public void Trimming_drops_the_finest_levels_first()
    {
        DispersionResult d = Entry();
        RequestPlan full = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime,
            new PlannerOptions { MaxRequests = 100_000 });
        RequestPlan cut = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime,
            new PlannerOptions { MaxRequests = full.Requests.Count / 2 });
        Assert.Equal(full.Requests.Max(r => r.TexelSize), cut.Requests.Max(r => r.TexelSize));
        Assert.True(cut.Requests.Min(r => r.TexelSize) > full.Requests.Min(r => r.TexelSize));
    }

    [Fact]
    public void A_lift_scaled_to_zero_runs_only_the_drag_variants()
    {
        AeroModel noLift = CapsuleRow(30) with { LiftScale = 0 };
        DispersionResult d = DispersionAnalysis.Run(EntryState(120_000, 7500, -1.5), AirEarth(true), noLift);
        Assert.Equal(2, d.Variants.Count);
    }

    /// <summary>Flight times of the nominal and the two drag variants of a ballistic entry (the order is not assumed).</summary>
    private static (double Nominal, double High, double Low) DragTimes(VehicleState start, BodyModel body, double cdA)
    {
        double Tof(double c) => TrajectoryPredictor.Predict(start, body, Ballistic(c)).Impact!.Value.Time - start.Time;
        double f = DispersionOptions.Default.DragFraction;
        return (Tof(cdA), Tof(cdA * (1 + f)), Tof(cdA * (1 - f)));
    }

    [Fact]
    public void Variants_that_never_land_mark_the_ellipse_low_confidence()
    {
        // Cut the horizon just after the nominal lands, so the variant that lands latest never does.
        VehicleState start = EntryState(120_000, 7500, -1.5);
        BodyModel body = AirEarth(false);
        (double nominal, double high, double low) = DragTimes(start, body, 10);
        DispersionCase latest = high > low ? DispersionCase.DragHigh : DispersionCase.DragLow;
        Assert.True(Math.Max(high, low) > nominal + 1);
        DispersionResult d = DispersionAnalysis.Run(start, body, Ballistic(10), new PredictorOptions { Horizon = nominal + 0.5 });

        Assert.Equal(TrajectoryOutcome.Horizon, d.Variants.Single(v => v.Case == latest).Result.Outcome);
        ImpactEllipse e = d.Ellipse!;
        Assert.Equal(1, e.NonImpactingVariants);
        Assert.True(e.CentredOnNominal);
        Assert.True(e.IsLowConfidence);
    }

    [Fact]
    public void A_nominal_that_misses_still_gets_an_ellipse_and_a_landing_area_from_the_variants_that_land()
    {
        // Cut the horizon between the earliest variant landing and the nominal one.
        VehicleState start = EntryState(120_000, 7500, -1.5);
        BodyModel body = AirEarth(false);
        (double nominal, double high, double low) = DragTimes(start, body, 10);
        DispersionCase earliest = high < low ? DispersionCase.DragHigh : DispersionCase.DragLow;
        Assert.True(Math.Min(high, low) < nominal - 1);
        DispersionResult d = DispersionAnalysis.Run(start, body, Ballistic(10),
            new PredictorOptions { Horizon = 0.5 * (Math.Min(high, low) + nominal) });

        Assert.Null(d.Nominal.Impact);
        ImpactEllipse e = d.Ellipse!;
        Assert.False(e.CentredOnNominal);
        Assert.True(e.IsLowConfidence);
        Assert.Equal(d.Variants.Single(v => v.Case == earliest).Result.Impact!.Value, e.Anchor);

        RequestPlan plan = RequestPlanner.Plan(d.Nominal, e, body, Camera, start.Time);
        Assert.Contains(plan.Requests, r => r.Source == RequestSource.Landing
            && Geo.GroundDistance(r.Direction, e.CenterDirection, EarthRadius) <= r.Radius);
    }

    /// <summary>The coarsest landing disc centred on the touchdown point: its radius is reach + covered uncertainty.</summary>
    private static TileRequest CentreLandingDisc(RequestPlan plan, Vec3d touchdown) => plan.Requests
        .Where(r => r.Source == RequestSource.Landing && Geo.GroundDistance(r.Direction, touchdown, EarthRadius) < 1)
        .MaxBy(r => r.TexelSize);

    [Fact]
    public void Ellipse_collapses_close_to_impact_or_on_request()
    {
        DispersionResult d = Entry();
        ImpactPoint impact = d.Nominal.Impact!.Value;
        ImpactEllipse e = d.Ellipse!;

        RequestPlan early = RequestPlanner.Plan(d.Nominal, e, AirEarth(true), Camera, d.Nominal.StartTime);
        RequestPlan late = RequestPlanner.Plan(d.Nominal, e, AirEarth(true), Camera, impact.Time - 30);
        RequestPlan told = RequestPlanner.Plan(d.Nominal, e, AirEarth(true), Camera, d.Nominal.StartTime,
            new PlannerOptions { CollapseEllipse = true });

        Assert.False(early.EllipseCollapsed);
        Assert.True(late.EllipseCollapsed);
        Assert.True(told.EllipseCollapsed);
        // Collapsed, a landing level reaches exactly its own distance d around the nominal; otherwise further.
        foreach (RequestPlan collapsed in new[] { late, told })
        {
            TileRequest disc = CentreLandingDisc(collapsed, impact.Direction);
            Assert.Equal(1, disc.Radius / Camera.DistanceForTexel(disc.TexelSize), 9);
        }
        TileRequest wide = CentreLandingDisc(early, impact.Direction);
        Assert.True(wide.Radius > Camera.DistanceForTexel(wide.TexelSize) + 0.5 * e.SemiMinor);
    }

    /// <summary>
    /// Union area of discs (Monte Carlo, in each disc's tangent plane), each disc's new area counted in pages of its
    /// own texel: an independent check on the planner's own running estimate.
    /// </summary>
    private static double UnionPages(IReadOnlyList<TileRequest> discs, int pageTexels)
    {
        var rng = new Random(7);
        const int samples = 400;
        double pages = 0;
        for (int i = 0; i < discs.Count; i++)
        {
            (Vec3d east, Vec3d north) = Geo.TangentFrame(discs[i].Direction);
            int fresh = 0;
            for (int k = 0; k < samples; k++)
            {
                double rr = discs[i].Radius * Math.Sqrt(rng.NextDouble()), th = 2 * Math.PI * rng.NextDouble();
                double ang = rr / EarthRadius;
                Vec3d tangent = east * Math.Cos(th) + north * Math.Sin(th);
                Vec3d p = discs[i].Direction * Math.Cos(ang) + tangent * Math.Sin(ang);
                bool seen = false;
                for (int j = 0; j < i && !seen; j++)
                    seen = Geo.GroundDistance(discs[j].Direction, p, EarthRadius) <= discs[j].Radius;
                if (!seen) fresh++;
            }
            double side = pageTexels * discs[i].TexelSize;
            pages += Math.PI * discs[i].Radius * discs[i].Radius * fresh / samples / (side * side);
        }
        return pages;
    }

    [Fact]
    public void A_huge_ellipse_keeps_every_level_inside_its_page_budget()
    {
        // The review case: a lifting entry whose ellipse is ~1500 x 200 km must not ask for 0.2 m texels over the
        // whole ellipse. Every level and the whole plan stay inside their page budgets, and the finest landing
        // level covers only a few times its own reach.
        DispersionResult d = Entry();
        ImpactEllipse huge = d.Ellipse! with { SemiMajor = 1_555_000, SemiMinor = 215_000 };
        var options = new PlannerOptions { MaxRequests = 100_000 };
        RequestPlan plan = RequestPlanner.Plan(d.Nominal, huge, AirEarth(true), Camera, d.Nominal.StartTime, options);

        double total = 0;
        foreach (IGrouping<int, TileRequest> level in plan.Requests.GroupBy(r => RequestPlanner.Bucket(r.TexelSize, options.MinTexelSize)))
        {
            double pages = UnionPages(level.ToList(), options.PageTexels);
            Assert.True(pages <= 1.1 * options.MaxPagesPerLevel, $"level {level.Key}: {pages:F0} pages");
            total += pages;
        }
        Assert.True(total <= options.MaxPages, $"{total:F0} pages in the plan");
        Assert.InRange(plan.EstimatedPages, 0, options.MaxPages);

        double finest = plan.Requests.Where(r => r.Source == RequestSource.Landing).Min(r => r.TexelSize);
        Assert.Equal(options.MinTexelSize, finest, 9);
        double reach = Camera.DistanceForTexel(finest);
        Assert.All(plan.Requests.Where(r => r.TexelSize < 2 * finest),
            r => Assert.True(r.Radius <= (1 + options.LandingUncertaintyFactor) * reach + 1e-6, $"radius {r.Radius:F0} m"));

        // Coarse levels still reach the ends of the ellipse.
        Vec3d farEnd = (huge.CenterDirection * EarthRadius + huge.MajorAxis * (0.9 * huge.SemiMajor)).NormalizedOrZero();
        Assert.Contains(plan.Requests, r => r.Source == RequestSource.Landing
            && Geo.GroundDistance(r.Direction, farEnd, EarthRadius) <= r.Radius);
    }

    [Fact]
    public void A_low_confidence_ellipse_is_planned_wider()
    {
        DispersionResult d = Entry();
        ImpactEllipse sure = d.Ellipse!;
        ImpactEllipse unsure = sure with { NonImpactingVariants = 2 };
        Vec3d touchdown = d.Nominal.Impact!.Value.Direction;
        TileRequest narrow = CentreLandingDisc(RequestPlanner.Plan(d.Nominal, sure, AirEarth(true), Camera, d.Nominal.StartTime), touchdown);
        TileRequest wide = CentreLandingDisc(RequestPlanner.Plan(d.Nominal, unsure, AirEarth(true), Camera, d.Nominal.StartTime), touchdown);
        Assert.Equal(narrow.TexelSize, wide.TexelSize);
        // The coarsest level reaches past the whole minor axis either way, so it grows by the full widening.
        double growth = (PlannerOptions.Default.LowConfidenceGrowth - 1) * sure.SemiMinor;
        Assert.Equal(narrow.Radius + growth, wide.Radius, 3);
    }

    [Fact]
    public void Each_track_point_asks_for_its_level_plus_the_ladder()
    {
        // One short, high, slow pass far from any impact: track points only, and no merging across levels.
        var start = new VehicleState(0, new Vec3d(EarthRadius + 5000, 0, 0), new Vec3d(0, 50, 0), 1000);
        TrajectoryResult path = TrajectoryPredictor.Predict(start, VacuumEarth(false), AeroModel.None, new PredictorOptions { Horizon = 2 });
        foreach (int ladder in new[] { 0, 2, 3 })
        {
            RequestPlan plan = RequestPlanner.Plan(path, null, VacuumEarth(false), Camera, 0,
                new PlannerOptions { LadderSteps = ladder, MaxRequests = 100_000 });
            int levels = plan.Requests.Select(r => RequestPlanner.Bucket(r.TexelSize, 0.2)).Distinct().Count();
            Assert.Equal(ladder + 1, levels);
        }
    }

    [Fact]
    public void Lens_area_matches_the_closed_forms()
    {
        Assert.Equal(0, RequestPlanner.LensArea(1, 1, 2.5));
        Assert.Equal(Math.PI, RequestPlanner.LensArea(1, 3, 0.5), 12);           // small disc inside the big one
        Assert.Equal(2 * Math.PI / 3 - Math.Sqrt(3) / 2, RequestPlanner.LensArea(1, 1, 1), 12);
    }

    [Fact]
    public void A_cancelled_plan_comes_back_empty()
    {
        DispersionResult d = Entry();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        RequestPlan plan = RequestPlanner.Plan(d.Nominal, d.Ellipse, AirEarth(true), Camera, d.Nominal.StartTime,
            cancellation: cts.Token);
        Assert.Empty(plan.Requests);
    }

    [Fact]
    public void Replan_hysteresis_ignores_jitter_inside_the_ellipse()
    {
        ImpactEllipse e = Entry().Ellipse!;
        Vec3d c = e.CenterDirection;
        Vec3d small = (c * EarthRadius + e.MajorAxis * (0.1 * e.SemiMajor)).NormalizedOrZero();
        Vec3d large = (c * EarthRadius + e.MajorAxis * (0.5 * e.SemiMajor)).NormalizedOrZero();
        Assert.False(RequestPlanner.ShouldReplan(c, small, e, EarthRadius));
        Assert.True(RequestPlanner.ShouldReplan(c, large, e, EarthRadius));
    }

    [Fact]
    public void Camera_model_matches_the_research_arithmetic()
    {
        // 60 degree vertical FOV on 1440 px: about 8.0e-4 m of texel per metre of distance (research 02 §1.6).
        Assert.Equal(8.0e-4, Camera.TexelPerMetre, 5);
    }
}

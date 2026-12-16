namespace EarthStream.Predict;

/// <summary>How much to perturb the aero model for the dispersion runs, and the ellipse margin.</summary>
public sealed record DispersionOptions
{
    /// <summary>Drag runs use DragScale x (1 +/- this).</summary>
    public double DragFraction { get; init; } = 0.2;

    /// <summary>Lift runs use LiftScale x (1 +/- this). Skipped for a vehicle with no lift or side force.</summary>
    public double LiftFraction { get; init; } = 0.2;

    /// <summary>Bank runs use bank +/- this, rad. Skipped for a vehicle with no lift or side force.</summary>
    public double BankDelta { get; init; } = 15 * Math.PI / 180;

    /// <summary>The ellipse grows by max(this x remaining ground range, <see cref="MinMargin"/>).</summary>
    public double MarginFraction { get; init; } = 0.02;

    /// <summary>Smallest ellipse margin, m.</summary>
    public double MinMargin { get; init; } = 1000;

    public static DispersionOptions Default { get; } = new();
}

public enum DispersionCase { DragHigh, DragLow, LiftHigh, LiftLow, BankPlus, BankMinus }

public sealed record DispersionRun(DispersionCase Case, TrajectoryResult Result);

/// <summary>
/// An impact ellipse on the surface around <see cref="Anchor"/>, in metres along the ground. The axes are unit
/// tangent vectors in CCF at the centre. <see cref="SemiMajor"/> and <see cref="SemiMinor"/> already include
/// <see cref="Margin"/>.
/// </summary>
/// <param name="Anchor">
/// The impact the ellipse is centred on: the nominal impact, or, when the nominal does not reach the ground but some
/// variants do, the variant impact nearest the middle of those (see <see cref="CentredOnNominal"/>).
/// </param>
/// <param name="MajorAxis">Unit tangent along the long axis at the centre (CCF).</param>
/// <param name="MinorAxis">Unit tangent along the short axis at the centre (CCF).</param>
/// <param name="SemiMajor">Half-length along <paramref name="MajorAxis"/>, m of ground, margin included.</param>
/// <param name="SemiMinor">Half-length along <paramref name="MinorAxis"/>, m of ground, margin included.</param>
/// <param name="Margin">The margin added to both semi-axes, m.</param>
/// <param name="ImpactCount">Impacts the ellipse was fitted to, the anchor included.</param>
/// <param name="NonImpactingVariants">
/// Dispersion runs that did not reach the ground (skip-out, horizon, step limit). Their landing points are unknown,
/// so the true spread can be larger than this ellipse; the planner widens it (see <see cref="IsLowConfidence"/>).
/// </param>
/// <param name="CentredOnNominal">False when the nominal run missed and the ellipse is built from variants only.</param>
public sealed record ImpactEllipse(
    ImpactPoint Anchor, Vec3d MajorAxis, Vec3d MinorAxis,
    double SemiMajor, double SemiMinor, double Margin, int ImpactCount,
    int NonImpactingVariants = 0, bool CentredOnNominal = true)
{
    /// <summary>CCF surface point at the centre, m.</summary>
    public Vec3d Center => Anchor.Position;

    /// <summary>Unit CCF direction of the centre.</summary>
    public Vec3d CenterDirection => Anchor.Direction;

    /// <summary>True when some runs did not land, or the nominal itself missed: the ellipse may be too small.</summary>
    public bool IsLowConfidence => NonImpactingVariants > 0 || !CentredOnNominal;

    /// <summary>
    /// Whether a surface direction lies inside the ellipse (ground offsets measured in the tangent plane at the
    /// centre, which is accurate for ellipses much smaller than the body).
    /// </summary>
    public bool Contains(Vec3d direction, double radius)
    {
        Vec3d d = direction.NormalizedOrZero();
        double x = Vec3d.Dot(d, MajorAxis) * radius / SemiMajor;
        double y = Vec3d.Dot(d, MinorAxis) * radius / SemiMinor;
        return Vec3d.Dot(d, CenterDirection) > 0 && x * x + y * y <= 1;
    }
}

/// <summary>The nominal path plus perturbed runs and the ellipse that holds their impacts.</summary>
public sealed record DispersionResult(TrajectoryResult Nominal, IReadOnlyList<DispersionRun> Variants, ImpactEllipse? Ellipse);

public static class DispersionAnalysis
{
    /// <summary>
    /// Runs the nominal prediction and the perturbed variants (drag +/-, lift +/-, bank +/-), then fits the impact
    /// ellipse. Variants that do not impact (skip-out, horizon) cannot be placed, so they are counted in
    /// <see cref="ImpactEllipse.NonImpactingVariants"/> instead. If the nominal misses but some variants land, the
    /// ellipse is fitted to those alone, so the planner still has a landing area to cover.
    /// </summary>
    public static DispersionResult Run(in VehicleState start, BodyModel body, AeroModel aero,
        PredictorOptions? predictorOptions = null, DispersionOptions? options = null,
        CancellationToken cancellation = default)
    {
        options ??= DispersionOptions.Default;
        TrajectoryResult nominal = TrajectoryPredictor.Predict(start, body, aero, predictorOptions, cancellation);

        var variants = new List<DispersionRun>(6);
        foreach ((DispersionCase c, AeroModel m) in Variants(aero, options))
        {
            if (cancellation.IsCancellationRequested)
                break;
            variants.Add(new DispersionRun(c, TrajectoryPredictor.Predict(start, body, m, predictorOptions, cancellation)));
        }

        var landed = new List<ImpactPoint>(variants.Count);
        foreach (DispersionRun run in variants)
            if (run.Result.Impact is ImpactPoint p)
                landed.Add(p);
        int missed = variants.Count - landed.Count;

        ImpactPoint anchor;
        bool onNominal = nominal.Impact.HasValue;
        if (nominal.Impact is ImpactPoint nominalImpact)
            anchor = nominalImpact;
        else if (landed.Count > 0)
        {
            anchor = MostCentral(landed);
            landed.Remove(anchor);
        }
        else
            return new DispersionResult(nominal, variants, null);

        var points = new List<Vec3d>(landed.Count);
        foreach (ImpactPoint p in landed)
            points.Add(p.Direction);
        double range = Geo.GroundDistance(start.Position.NormalizedOrZero(), anchor.Direction, body.MeanRadius);
        double margin = Math.Max(options.MarginFraction * range, options.MinMargin);
        ImpactEllipse ellipse = FitEllipse(anchor, points, body.MeanRadius + anchor.SurfaceHeight, margin)
            with { NonImpactingVariants = missed, CentredOnNominal = onNominal };
        return new DispersionResult(nominal, variants, ellipse);
    }

    /// <summary>The impact nearest the normalised mean direction of all of them.</summary>
    private static ImpactPoint MostCentral(List<ImpactPoint> impacts)
    {
        Vec3d sum = Vec3d.Zero;
        foreach (ImpactPoint p in impacts)
            sum += p.Direction;
        Vec3d mean = sum.NormalizedOrZero();
        return impacts.MaxBy(p => Vec3d.Dot(p.Direction, mean));
    }

    /// <summary>The perturbed aero models, in a fixed order.</summary>
    public static IEnumerable<(DispersionCase Case, AeroModel Model)> Variants(AeroModel aero, DispersionOptions o)
    {
        yield return (DispersionCase.DragHigh, aero with { DragScale = aero.DragScale * (1 + o.DragFraction) });
        yield return (DispersionCase.DragLow, aero with { DragScale = aero.DragScale * (1 - o.DragFraction) });
        if (!aero.HasLateralForce)
            yield break;
        yield return (DispersionCase.LiftHigh, aero with { LiftScale = aero.LiftScale * (1 + o.LiftFraction) });
        yield return (DispersionCase.LiftLow, aero with { LiftScale = aero.LiftScale * (1 - o.LiftFraction) });
        HeldAttitude att = aero.Attitude;
        yield return (DispersionCase.BankPlus, aero with { Attitude = att with { Bank = att.Bank + o.BankDelta } });
        yield return (DispersionCase.BankMinus, aero with { Attitude = att with { Bank = att.Bank - o.BankDelta } });
    }

    /// <summary>
    /// Fits an ellipse centred on the nominal impact that contains every variant impact: principal axes from the
    /// second moments of the offsets (about the nominal, not the mean, since pages centre on the nominal), extents
    /// from the largest offset along each axis, scaled up until every point is inside, then grown by the margin.
    /// </summary>
    internal static ImpactEllipse FitEllipse(ImpactPoint nominal, IReadOnlyList<Vec3d> impactDirections, double radius, double margin)
    {
        Vec3d up = nominal.Direction;
        (Vec3d east, Vec3d north) = Geo.TangentFrame(up);

        var offsets = new (double X, double Y)[impactDirections.Count];
        double sxx = 0, syy = 0, sxy = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            Vec3d d = impactDirections[i];
            // Tangent-plane offset scaled to keep the great-circle length (fine for ellipses << the radius).
            Vec3d tangent = d - up * Vec3d.Dot(d, up);
            double len = tangent.Length;
            double scale = len > 0 ? radius * Vec3d.AngleBetween(d, up) / len : 0;
            double x = Vec3d.Dot(tangent, east) * scale, y = Vec3d.Dot(tangent, north) * scale;
            offsets[i] = (x, y);
            sxx += x * x; syy += y * y; sxy += x * y;
        }

        double theta = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
        double ca = Math.Cos(theta), sa = Math.Sin(theta);
        const double floor = 1.0; // metres; keeps the containment ratio finite for collinear or empty sets
        double a0 = floor, b0 = floor;
        foreach ((double x, double y) in offsets)
        {
            a0 = Math.Max(a0, Math.Abs(x * ca + y * sa));
            b0 = Math.Max(b0, Math.Abs(-x * sa + y * ca));
        }
        double grow = 1;
        foreach ((double x, double y) in offsets)
        {
            double pa = (x * ca + y * sa) / a0, pb = (-x * sa + y * ca) / b0;
            grow = Math.Max(grow, Math.Sqrt(pa * pa + pb * pb));
        }

        double semiMajor = a0 * grow + margin, semiMinor = b0 * grow + margin;
        Vec3d major = east * ca + north * sa;
        Vec3d minor = -east * sa + north * ca;
        if (semiMinor > semiMajor)
        {
            (semiMajor, semiMinor) = (semiMinor, semiMajor);
            (major, minor) = (minor, -major);
        }
        return new ImpactEllipse(nominal, major, minor, semiMajor, semiMinor, margin, offsets.Length + 1);
    }
}

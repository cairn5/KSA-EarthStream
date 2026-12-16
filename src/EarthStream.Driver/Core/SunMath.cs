namespace EarthStream.Driver.Core;

/// <summary>
/// Directions at a surface site, all in one inertial-ish frame (the game's Ecl frame):
/// local up, local geographic east, the body's north rotation axis, and the direction to the sun.
/// </summary>
public readonly record struct SunGeometry(Vec3 Up, Vec3 East, Vec3 Pole, Vec3 SunDir);

/// <summary>What a sun plan decided.</summary>
public enum SunPlanKind
{
    /// <summary>Right phase and within the tolerance: no warp.</summary>
    AtTarget,

    /// <summary>The sun passed the target a little earlier in the right phase; close enough to keep.</summary>
    OvershootAccepted,

    /// <summary>The target never occurs today and the sun already sits at the fallback (noon or midnight).</summary>
    AtFallback,

    /// <summary>Warp forward to the target crossing.</summary>
    WarpToTarget,

    /// <summary>The target never occurs today: warp to local noon (or midnight) instead.</summary>
    WarpToFallback,

    /// <summary>The target never occurs today and the scenario said to keep the current time.</summary>
    KeepTime,

    /// <summary>At a pole the elevation does not change with time, so no warp can help.</summary>
    Impossible,
}

/// <summary>Result of planning a warp to a sun elevation.</summary>
/// <param name="DayMaxDeg">Highest elevation the sun reaches at the site today (at local noon).</param>
/// <param name="DayMinDeg">Lowest elevation today (at local midnight).</param>
/// <param name="FallbackName">"local noon" or "local midnight" when the target is out of range, else null.</param>
public readonly record struct SunWarpPlan(
    SunPlanKind Kind,
    double WaitSeconds,
    double CurrentElevationDeg,
    double HourAngleDeg,
    double DayMaxDeg,
    double DayMinDeg,
    string? FallbackName,
    string Note)
{
    /// <summary>False when no warp can or should move the sun toward the target.</summary>
    public bool Reachable => Kind is not (SunPlanKind.Impossible or SunPlanKind.KeepTime);

    /// <summary>True when the light is final: no (further) warp is needed.</summary>
    public bool Reached => Kind is SunPlanKind.AtTarget or SunPlanKind.OvershootAccepted or SunPlanKind.AtFallback;

    /// <summary>True when the target is out of range for the date, whatever was done about it.</summary>
    public bool UsesFallback => FallbackName is not null;
}

/// <summary>
/// Textbook spherical astronomy for "how long until the sun stands at elevation h here".
/// sin(h) = sin(lat) sin(dec) + cos(lat) cos(dec) cos(H), with H the local hour angle (negative
/// before local noon). The hour angle advances by 2 pi per solar day; declination is treated as
/// constant over one warp, and the driver re-measures after each warp to absorb that error.
/// </summary>
public static class SunMath
{
    private const double Deg = Math.PI / 180.0;

    /// <summary>
    /// Upper bound on how far past the target (in hour angle, one hour of sun motion) an overshoot may
    /// be accepted at all. The elevation error decides; this only keeps a flat stretch near noon or
    /// midnight from passing for the requested crossing.
    /// </summary>
    private const double OvershootMaxHourAngleRad = Math.PI / 12.0;

    public static double ElevationDeg(in SunGeometry g)
        => Math.Asin(Math.Clamp(Vec3.Dot(g.SunDir.Normalized(), g.Up.Normalized()), -1.0, 1.0)) / Deg;

    public static double LatitudeRad(in SunGeometry g)
        => Math.Asin(Math.Clamp(Vec3.Dot(g.Up.Normalized(), g.Pole.Normalized()), -1.0, 1.0));

    public static double DeclinationRad(in SunGeometry g)
        => Math.Asin(Math.Clamp(Vec3.Dot(g.SunDir.Normalized(), g.Pole.Normalized()), -1.0, 1.0));

    /// <summary>
    /// Local hour angle in radians, in (-pi, pi]: 0 at local noon, negative while the sun is east of
    /// the meridian. Uses the site's east vector rather than a cross product, so it does not depend on
    /// the handedness of the game's frame.
    /// </summary>
    public static double HourAngleRad(in SunGeometry g)
    {
        Vec3 n = g.Pole.Normalized();
        Vec3 meridian = ProjectOnEquator(g.Up, n).Normalized();
        Vec3 east = ProjectOnEquator(g.East, n).Normalized();
        Vec3 sun = ProjectOnEquator(g.SunDir.Normalized(), n);
        return Math.Atan2(-Vec3.Dot(sun, east), Vec3.Dot(sun, meridian));
    }

    /// <summary>How far to warp forward so the sun reaches <paramref name="target"/>'s elevation and phase.</summary>
    public static SunWarpPlan PlanWarp(in SunGeometry g, SunTarget target)
    {
        double elevation = ElevationDeg(g);
        double h = HourAngleRad(g);
        double hDeg = h / Deg;
        double lat = LatitudeRad(g);
        double dec = DeclinationRad(g);
        double highest = 90.0 - Math.Abs(lat - dec) / Deg;
        double lowest = -90.0 + Math.Abs(lat + dec) / Deg;
        bool phaseMatches = target.Phase == SunPhase.Morning ? h <= 0.0 : h >= 0.0;

        SunWarpPlan Plan(SunPlanKind kind, double wait, string note, string? fallback = null)
            => new(kind, wait, elevation, hDeg, highest, lowest, fallback, note);

        if (phaseMatches && Math.Abs(elevation - target.ElevationDeg) <= target.ToleranceDeg)
            return Plan(SunPlanKind.AtTarget, 0.0, "at target");

        double denominator = Math.Cos(lat) * Math.Cos(dec);
        if (Math.Abs(denominator) < 1e-9)
            return Plan(SunPlanKind.Impossible, 0.0, "site at a pole or sun at the zenith of a pole: elevation does not change with time");

        double cosTarget = (Math.Sin(target.ElevationDeg * Deg) - Math.Sin(lat) * Math.Sin(dec)) / denominator;
        if (cosTarget is > 1.0 or < -1.0)
        {
            // Out of range for this date (e.g. 45 deg at 26 N in December peaks near 41 deg). The
            // closest light is local noon for a target that is too high, midnight for one too low.
            bool tooHigh = cosTarget > 1.0;
            string fallback = tooHigh ? "local noon" : "local midnight";
            string range = Invariant($"sun stays between {lowest:F1} and {highest:F1} deg here today, {target.ElevationDeg:F1} deg is not reachable");

            if (target.IfUnreachable == SunFallback.Keep)
                return Plan(SunPlanKind.KeepTime, 0.0, $"{range}; keeping the current time (ifUnreachable = keep)", fallback);

            double extremeH = tooHigh ? 0.0 : Math.PI;
            double toExtreme = WrapPositive(extremeH - h);
            double offBy = Math.Min(toExtreme, 2.0 * Math.PI - toExtreme);
            if (offBy <= Math.Max(target.ToleranceDeg, 1.0) * Deg)
                return Plan(SunPlanKind.AtFallback, 0.0, $"{range}; at {fallback} instead", fallback);
            return Plan(SunPlanKind.WarpToFallback, toExtreme / (2.0 * Math.PI) * target.SolarDaySeconds,
                $"{range}; warping to {fallback} instead", fallback);
        }

        double targetH = Math.Acos(cosTarget);
        if (target.Phase == SunPhase.Morning)
            targetH = -targetH;

        double delta = WrapPositive(targetH - h);
        double passedBy = 2.0 * Math.PI - delta;
        double error = Math.Abs(elevation - target.ElevationDeg);
        // Judge an overshoot by the light it gives (elevation), not by the time since the crossing:
        // an hour past 45 deg can mean 57 deg.
        if (phaseMatches && passedBy < OvershootMaxHourAngleRad && error <= target.OvershootToleranceDeg)
        {
            return Plan(SunPlanKind.OvershootAccepted, 0.0, Invariant(
                $"passed the target {passedBy / (2.0 * Math.PI) * target.SolarDaySeconds / 60.0:F0} min ago, {error:F2} deg off (limit {target.OvershootToleranceDeg:F1}); accepting rather than waiting a day"));
        }

        double wait = delta / (2.0 * Math.PI) * target.SolarDaySeconds;
        string why = phaseMatches && passedBy < OvershootMaxHourAngleRad
            ? Invariant($"passed the target by {error:F2} deg (limit {target.OvershootToleranceDeg:F1}); waiting for the next crossing")
            : "warp needed";
        return Plan(SunPlanKind.WarpToTarget, wait, why);
    }

    private static string Invariant(FormattableString text) => text.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static Vec3 ProjectOnEquator(Vec3 v, Vec3 unitPole) => v - Vec3.Dot(v, unitPole) * unitPole;

    private static double WrapPositive(double angle)
    {
        double twoPi = 2.0 * Math.PI;
        double r = angle % twoPi;
        return r < 0 ? r + twoPi : r;
    }
}

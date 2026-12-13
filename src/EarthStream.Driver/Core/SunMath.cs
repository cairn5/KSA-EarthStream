namespace EarthStream.Driver.Core;

/// <summary>
/// Directions at a surface site, all in one inertial-ish frame (the game's Ecl frame):
/// local up, local geographic east, the body's north rotation axis, and the direction to the sun.
/// </summary>
public readonly record struct SunGeometry(Vec3 Up, Vec3 East, Vec3 Pole, Vec3 SunDir);

/// <summary>Result of planning a warp to a sun elevation.</summary>
public readonly record struct SunWarpPlan(
    bool Reachable,
    bool Reached,
    double WaitSeconds,
    double CurrentElevationDeg,
    double HourAngleDeg,
    string Note,
    bool UsesFallback = false);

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
    /// If the target was passed by less than this much hour angle (one hour of sun motion) we accept
    /// the slight overshoot rather than wait almost a full day for the next crossing.
    /// </summary>
    private const double OvershootAcceptRad = Math.PI / 12.0;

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
        bool phaseMatches = target.Phase == SunPhase.Morning ? h <= 0.0 : h >= 0.0;

        if (phaseMatches && Math.Abs(elevation - target.ElevationDeg) <= target.ToleranceDeg)
            return new SunWarpPlan(true, true, 0.0, elevation, h / Deg, "at target");

        double lat = LatitudeRad(g);
        double dec = DeclinationRad(g);
        double denominator = Math.Cos(lat) * Math.Cos(dec);
        if (Math.Abs(denominator) < 1e-9)
            return new SunWarpPlan(false, false, 0.0, elevation, h / Deg, "site at a pole or sun at the zenith of a pole: elevation does not change with time");

        double cosTarget = (Math.Sin(target.ElevationDeg * Deg) - Math.Sin(lat) * Math.Sin(dec)) / denominator;
        if (cosTarget is > 1.0 or < -1.0)
        {
            // Out of range for this date (e.g. 45 deg at 26 N in December peaks near 41 deg). The
            // closest light is local noon for a target that is too high, midnight for one too low.
            double highest = 90.0 - Math.Abs(lat - dec) / Deg;
            double lowest = -90.0 + Math.Abs(lat + dec) / Deg;
            bool tooHigh = cosTarget > 1.0;
            double extremeH = tooHigh ? 0.0 : Math.PI;
            string range = $"sun stays between {lowest:F1} and {highest:F1} deg here today, {target.ElevationDeg:F1} deg is not reachable";
            string fallback = tooHigh ? "local noon" : "local midnight";

            double toExtreme = WrapPositive(extremeH - h);
            double offBy = Math.Min(toExtreme, 2.0 * Math.PI - toExtreme);
            if (offBy <= Math.Max(target.ToleranceDeg, 1.0) * Deg)
                return new SunWarpPlan(true, true, 0.0, elevation, h / Deg, $"{range}; at {fallback} instead", UsesFallback: true);
            return new SunWarpPlan(true, false, toExtreme / (2.0 * Math.PI) * target.SolarDaySeconds, elevation, h / Deg,
                $"{range}; warping to {fallback} instead", UsesFallback: true);
        }

        double targetH = Math.Acos(cosTarget);
        if (target.Phase == SunPhase.Morning)
            targetH = -targetH;

        double delta = WrapPositive(targetH - h);
        if (phaseMatches && 2.0 * Math.PI - delta < OvershootAcceptRad)
        {
            return new SunWarpPlan(true, true, 0.0, elevation, h / Deg,
                $"passed the target by {(2.0 * Math.PI - delta) / Deg:F1} deg of hour angle; accepting rather than waiting a day");
        }

        double wait = delta / (2.0 * Math.PI) * target.SolarDaySeconds;
        return new SunWarpPlan(true, false, wait, elevation, h / Deg, "warp needed");
    }

    private static Vec3 ProjectOnEquator(Vec3 v, Vec3 unitPole) => v - Vec3.Dot(v, unitPole) * unitPole;

    private static double WrapPositive(double angle)
    {
        double twoPi = 2.0 * Math.PI;
        double r = angle % twoPi;
        return r < 0 ? r + twoPi : r;
    }
}

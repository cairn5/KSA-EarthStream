namespace EarthStream.Predict;

/// <summary>One point on a predicted path. Times are absolute (the snapshot time plus time of flight).</summary>
/// <param name="Time">Absolute time, s.</param>
/// <param name="Position">CCF position, m.</param>
/// <param name="Velocity">CCF (= air-relative) velocity, m/s.</param>
/// <param name="Altitude">Height above mean radius, m.</param>
/// <param name="Mach">Mach number, 0 in vacuum.</param>
/// <param name="DynamicPressure">q = rho v^2 / 2, Pa.</param>
public readonly record struct PathSample(
    double Time, Vec3d Position, Vec3d Velocity, double Altitude, double Mach, double DynamicPressure);

/// <summary>Where and when the path meets the surface (terrain or sea).</summary>
/// <param name="Time">Absolute time of impact, s.</param>
/// <param name="Position">CCF impact point, m (on the surface).</param>
/// <param name="Direction">Unit CCF direction of the impact point.</param>
/// <param name="Velocity">CCF velocity at impact, m/s.</param>
/// <param name="SurfaceHeight">Surface height above mean radius at the impact, m.</param>
public readonly record struct ImpactPoint(double Time, Vec3d Position, Vec3d Direction, Vec3d Velocity, double SurfaceHeight)
{
    /// <summary>Spherical latitude, rad (KSA convention: asin(z / r)).</summary>
    public double Latitude => Geo.Latitude(Direction);

    /// <summary>Longitude, rad, east positive (atan2(y, x)).</summary>
    public double Longitude => Geo.Longitude(Direction);
}

public enum TrajectoryOutcome
{
    /// <summary>The path reached the surface; <see cref="TrajectoryResult.Impact"/> is set.</summary>
    Impact,
    /// <summary>The time horizon ran out before any impact (orbit, skip-out or a long glide).</summary>
    Horizon,
    /// <summary>The step budget ran out (a pathological state); the samples so far are still valid.</summary>
    StepLimit,
    /// <summary>Cancelled by the caller; the samples so far are valid but incomplete.</summary>
    Cancelled,
    /// <summary>The input state was not finite or the vehicle had no mass.</summary>
    InvalidInput,
    /// <summary>
    /// The equations of motion went non-finite even at the smallest step (a NaN in the air table or coefficient row,
    /// typically); the samples so far are valid. Worth logging once on the mod side: every prediction will fail alike.
    /// </summary>
    NonFinite,
}

/// <summary>An immutable predicted path.</summary>
public sealed class TrajectoryResult
{
    internal TrajectoryResult(TrajectoryOutcome outcome, double startTime, PathSample[] samples, ImpactPoint? impact,
        int acceptedSteps, int rejectedSteps)
    {
        Outcome = outcome;
        StartTime = startTime;
        Samples = samples;
        Impact = impact;
        AcceptedSteps = acceptedSteps;
        RejectedSteps = rejectedSteps;
    }

    public TrajectoryOutcome Outcome { get; }

    /// <summary>Absolute time of the first sample (the snapshot).</summary>
    public double StartTime { get; }

    /// <summary>Samples at every accepted integrator step, in time order. The last one is the impact when there is one.</summary>
    public IReadOnlyList<PathSample> Samples { get; }

    public ImpactPoint? Impact { get; }

    public int AcceptedSteps { get; }
    public int RejectedSteps { get; }

    public double EndTime => Samples.Count > 0 ? Samples[^1].Time : StartTime;

    /// <summary>
    /// CCF position at absolute time <paramref name="time"/> by cubic Hermite interpolation between samples (which
    /// carry velocities, so this is accurate to the integrator's own step). Clamped to the path's time span.
    /// </summary>
    public Vec3d PositionAt(double time)
    {
        IReadOnlyList<PathSample> s = Samples;
        if (s.Count == 0)
            return Vec3d.Zero;
        if (time <= s[0].Time)
            return s[0].Position;
        if (time >= s[^1].Time)
            return s[^1].Position;
        int lo = 0, hi = s.Count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (s[mid].Time <= time) lo = mid; else hi = mid;
        }
        PathSample a = s[lo], b = s[hi];
        double h = b.Time - a.Time;
        return h > 0 ? Hermite.Position(a.Position, a.Velocity, b.Position, b.Velocity, h, (time - a.Time) / h) : a.Position;
    }
}

/// <summary>Cubic Hermite interpolation across one step, given the values and derivatives at both ends.</summary>
internal static class Hermite
{
    public static Vec3d Position(Vec3d p0, Vec3d d0, Vec3d p1, Vec3d d1, double h, double s)
    {
        double s2 = s * s, s3 = s2 * s;
        double h00 = 2 * s3 - 3 * s2 + 1;
        double h10 = s3 - 2 * s2 + s;
        double h01 = -2 * s3 + 3 * s2;
        double h11 = s3 - s2;
        return p0 * h00 + d0 * (h10 * h) + p1 * h01 + d1 * (h11 * h);
    }
}

/// <summary>Latitude/longitude helpers in KSA's spherical convention (matches docs/format.md §1).</summary>
public static class Geo
{
    public static double Latitude(Vec3d dir) => Math.Asin(Math.Clamp(dir.Z / dir.Length, -1, 1));

    public static double Longitude(Vec3d dir) => Math.Atan2(dir.Y, dir.X);

    /// <summary>Unit direction for latitude and longitude in radians.</summary>
    public static Vec3d Direction(double latitude, double longitude)
    {
        double c = Math.Cos(latitude);
        return new Vec3d(c * Math.Cos(longitude), c * Math.Sin(longitude), Math.Sin(latitude));
    }

    /// <summary>Great-circle distance on a sphere of <paramref name="radius"/> between two directions.</summary>
    public static double GroundDistance(Vec3d a, Vec3d b, double radius) => radius * Vec3d.AngleBetween(a, b);

    /// <summary>East and north unit vectors at a unit direction (east falls back to any tangent at the poles).</summary>
    public static (Vec3d East, Vec3d North) TangentFrame(Vec3d up)
    {
        Vec3d east = Vec3d.Cross(Vec3d.UnitZ, up);
        east = east.LengthSquared > 1e-18 ? east.NormalizedOrZero() : Vec3d.AnyPerpendicular(up);
        return (east, Vec3d.Cross(up, east));
    }
}

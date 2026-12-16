namespace EarthStream.Bake.Geo;

/// <summary>A reference ellipsoid: semi-major axis (metres) and inverse flattening.</summary>
public sealed class Ellipsoid
{
    /// <summary>WGS 84 (EPSG:7030).</summary>
    public static readonly Ellipsoid Wgs84 = new("WGS 84", 6378137.0, 298.257223563);

    /// <summary>GRS 1980 (EPSG:7019), used by NAD83, NAD83(2011) and ITRF2014.</summary>
    public static readonly Ellipsoid Grs80 = new("GRS 1980", 6378137.0, 298.257222101);

    public Ellipsoid(string name, double a, double inverseFlattening)
    {
        if (!(a > 0) || !(inverseFlattening > 1)) throw new ArgumentOutOfRangeException(nameof(a));
        Name = name;
        A = a;
        InverseFlattening = inverseFlattening;
        F = 1.0 / inverseFlattening;
        E2 = F * (2 - F);
        E = Math.Sqrt(E2);
        N = F / (2 - F);
    }

    public string Name { get; }

    /// <summary>Semi-major axis, metres.</summary>
    public double A { get; }

    public double InverseFlattening { get; }

    /// <summary>Flattening f.</summary>
    public double F { get; }

    /// <summary>First eccentricity squared, f(2 - f).</summary>
    public double E2 { get; }

    /// <summary>First eccentricity.</summary>
    public double E { get; }

    /// <summary>Third flattening n = f / (2 - f).</summary>
    public double N { get; }

    /// <summary>Geodetic (deg, deg, m) to Earth-centred Earth-fixed X, Y, Z (m).</summary>
    public (double X, double Y, double Z) ToGeocentric(double latDeg, double lonDeg, double h)
    {
        double phi = latDeg * GeoMath.DegToRad, lam = lonDeg * GeoMath.DegToRad;
        double sp = Math.Sin(phi), cp = Math.Cos(phi);
        double nu = A / Math.Sqrt(1 - E2 * sp * sp);
        return ((nu + h) * cp * Math.Cos(lam), (nu + h) * cp * Math.Sin(lam), (nu * (1 - E2) + h) * sp);
    }

    /// <summary>Earth-centred Earth-fixed X, Y, Z (m) to geodetic (deg, deg, m). Iterative; exact to far below a micrometre near the surface.</summary>
    public (double LatDeg, double LonDeg, double H) FromGeocentric(double x, double y, double z)
    {
        double p = Math.Sqrt(x * x + y * y);
        double lam = Math.Atan2(y, x);
        double phi = Math.Atan2(z, p * (1 - E2));
        double h = 0;
        for (int i = 0; i < 10; i++)
        {
            double sp = Math.Sin(phi);
            double nu = A / Math.Sqrt(1 - E2 * sp * sp);
            double cp = Math.Cos(phi);
            h = Math.Abs(cp) > 1e-12 ? p / cp - nu : Math.Abs(z) / Math.Abs(sp) - nu * (1 - E2);
            double next = Math.Atan2(z, p * (1 - E2 * nu / (nu + h)));
            if (Math.Abs(next - phi) < 1e-15) { phi = next; break; }
            phi = next;
        }
        return (phi * GeoMath.RadToDeg, lam * GeoMath.RadToDeg, h);
    }

    public override string ToString() => Name;
}

internal static class GeoMath
{
    public const double DegToRad = Math.PI / 180.0;
    public const double RadToDeg = 180.0 / Math.PI;

    /// <summary>Wraps an angle in degrees into [-180, 180).</summary>
    public static double WrapLon(double deg)
    {
        if (deg >= -180.0 && deg < 180.0) return deg;
        double w = deg - 360.0 * Math.Floor((deg + 180.0) / 360.0);
        return w >= 180.0 ? w - 360.0 : w;
    }
}

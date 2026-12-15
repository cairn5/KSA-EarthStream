namespace EarthStream.Bake.Geo;

/// <summary>
/// ITRF2014 to NZGD2000 at an epoch: the displacement NZGD2000 - ITRF2014 from LINZ's deformation model, tabulated by
/// <c>tools/baker/nzgd_table.py</c> (<see cref="NzgdDeformationData"/>: 0.25 degree grid, d(2020.0) and velocity, so
/// exact in time from 2017 on, after the model's last earthquake patch). Bilinear in space; height 0; the ITRF2014 to
/// ITRF96 Helmert (a few mm) is folded into the table. Outside the grid the nearest edge node is used.
/// </summary>
public static class NzgdDeformation
{
    /// <summary>NZGD2000 minus ITRF2014 at (lat, lon), metres (east, north), at the epoch (decimal year).</summary>
    public static (double East, double North) Displacement(double latDeg, double lonDeg, double epoch)
    {
        var d = NzgdDeformationData.Values;
        double fy = (latDeg - NzgdDeformationData.LatMin) / NzgdDeformationData.Step;
        double fx = ((lonDeg < 0 ? lonDeg + 360 : lonDeg) - NzgdDeformationData.LonMin) / NzgdDeformationData.Step;
        int rows = NzgdDeformationData.Rows, cols = NzgdDeformationData.Columns;
        fy = Math.Clamp(fy, 0, rows - 1);
        fx = Math.Clamp(fx, 0, cols - 1);
        int j0 = Math.Min((int)fy, rows - 2), i0 = Math.Min((int)fx, cols - 2);
        double ty = fy - j0, tx = fx - i0;
        double dt = epoch - NzgdDeformationData.Epoch;
        double e = 0, n = 0;
        for (int dj = 0; dj <= 1; dj++)
            for (int di = 0; di <= 1; di++)
            {
                double w = (dj == 0 ? 1 - ty : ty) * (di == 0 ? 1 - tx : tx);
                int o = ((j0 + dj) * cols + i0 + di) * 4;
                e += w * (d[o] + d[o + 2] * dt);
                n += w * (d[o + 1] + d[o + 3] * dt);
            }
        return (e / 1000.0, n / 1000.0);
    }

    /// <summary>ITRF2014 lat/lon to NZGD2000 lat/lon (degrees) at the epoch.</summary>
    public static (double LatDeg, double LonDeg) Forward(double latDeg, double lonDeg, double epoch)
    {
        var (e, n) = Displacement(latDeg, lonDeg, epoch);
        var (dLat, dLon) = ToDegrees(latDeg, e, n);
        return (latDeg + dLat, GeoMath.WrapLon(lonDeg + dLon));
    }

    /// <summary>Inverse of <see cref="Forward"/> by fixed-point iteration (the field changes by mm over a metre).</summary>
    public static (double LatDeg, double LonDeg) Reverse(double latDeg, double lonDeg, double epoch)
    {
        double la = latDeg, lo = lonDeg;
        for (int i = 0; i < 3; i++)
        {
            var (e, n) = Displacement(la, lo, epoch);
            var (dLat, dLon) = ToDegrees(la, e, n);
            la = latDeg - dLat;
            lo = GeoMath.WrapLon(lonDeg - dLon);
        }
        return (la, lo);
    }

    private static (double DLat, double DLon) ToDegrees(double latDeg, double east, double north)
    {
        var g = Ellipsoid.Grs80;
        double s = Math.Sin(latDeg * GeoMath.DegToRad);
        double w = Math.Sqrt(1 - g.E2 * s * s);
        double m = g.A * (1 - g.E2) / (w * w * w), nr = g.A / w;
        return (north / m * GeoMath.RadToDeg, east / (nr * Math.Cos(latDeg * GeoMath.DegToRad)) * GeoMath.RadToDeg);
    }
}

namespace EarthStream.Bake.Geo;

/// <summary>
/// A 14-parameter time-dependent Helmert transformation on geocentric coordinates, computed the way PROJ's
/// <c>+proj=helmert</c> does by default (no <c>+exact</c>): small-angle (linearised) rotation matrix, parameters
/// moved to the coordinate epoch as p(t) = p + dp (t - tEpoch), forward X' = T + (1 + s 1e-6) R X, and the
/// reverse as X = R^T (X' - T) / (1 + s 1e-6).
/// <para>Units as PROJ takes them: translations metres (rates m/yr), rotations arc-seconds (rates "/yr), scale ppm (rate ppm/yr).</para>
/// </summary>
public sealed class TimeDependentHelmert
{
    private const double ArcsecToRad = Math.PI / (180.0 * 3600.0);

    public TimeDependentHelmert(
        double tx, double ty, double tz, double rx, double ry, double rz, double sPpm,
        double dtx, double dty, double dtz, double drx, double dry, double drz, double dsPpm,
        double referenceEpoch, bool coordinateFrame)
    {
        Tx = tx; Ty = ty; Tz = tz; Rx = rx; Ry = ry; Rz = rz; S = sPpm;
        Dtx = dtx; Dty = dty; Dtz = dtz; Drx = drx; Dry = dry; Drz = drz; Ds = dsPpm;
        ReferenceEpoch = referenceEpoch;
        CoordinateFrame = coordinateFrame;
    }

    /// <summary>
    /// EPSG:7807 / PROJ "ITRF2014 to NAD83(2011) (1)", coordinate frame rotation convention, reference epoch 2010.0.
    /// Parameters exactly as PROJ 9.8 prints in the EPSG:9000 -> EPSG:6318 pipeline.
    /// </summary>
    public static readonly TimeDependentHelmert Itrf2014ToNad83_2011 = new(
        1.0053, -1.90921, -0.54157, 0.02678138, -0.00042027, 0.01093206, 0.00036891,
        0.00079, -0.0006, -0.00144, 6.667e-05, -0.00075744, -5.133e-05, -7.201e-05,
        2010.0, coordinateFrame: true);

    public double Tx { get; } public double Ty { get; } public double Tz { get; }
    public double Rx { get; } public double Ry { get; } public double Rz { get; }
    public double S { get; }
    public double Dtx { get; } public double Dty { get; } public double Dtz { get; }
    public double Drx { get; } public double Dry { get; } public double Drz { get; }
    public double Ds { get; }
    public double ReferenceEpoch { get; }

    /// <summary>True: coordinate frame rotation (EPSG 1032, PROJ convention=coordinate_frame); false: position vector.</summary>
    public bool CoordinateFrame { get; }

    /// <summary>Source geocentric to target geocentric at <paramref name="epoch"/> (decimal year).</summary>
    public (double X, double Y, double Z) Forward(double x, double y, double z, double epoch)
    {
        var (t, r, scale) = At(epoch);
        return (t[0] + scale * (r[0, 0] * x + r[0, 1] * y + r[0, 2] * z),
                t[1] + scale * (r[1, 0] * x + r[1, 1] * y + r[1, 2] * z),
                t[2] + scale * (r[2, 0] * x + r[2, 1] * y + r[2, 2] * z));
    }

    /// <summary>Target geocentric back to source geocentric at <paramref name="epoch"/> (PROJ's reverse: transpose, not the exact inverse of the linearised matrix).</summary>
    public (double X, double Y, double Z) Reverse(double x, double y, double z, double epoch)
    {
        var (t, r, scale) = At(epoch);
        double ax = (x - t[0]) / scale, ay = (y - t[1]) / scale, az = (z - t[2]) / scale;
        return (r[0, 0] * ax + r[1, 0] * ay + r[2, 0] * az,
                r[0, 1] * ax + r[1, 1] * ay + r[2, 1] * az,
                r[0, 2] * ax + r[1, 2] * ay + r[2, 2] * az);
    }

    private (double[] T, double[,] R, double Scale) At(double epoch)
    {
        double dt = epoch - ReferenceEpoch;
        double[] t = [Tx + Dtx * dt, Ty + Dty * dt, Tz + Dtz * dt];
        double rx = (Rx + Drx * dt) * ArcsecToRad, ry = (Ry + Dry * dt) * ArcsecToRad, rz = (Rz + Drz * dt) * ArcsecToRad;
        double scale = 1 + (S + Ds * dt) * 1e-6;
        // Coordinate frame (linearised): [[1, rz, -ry], [-rz, 1, rx], [ry, -rx, 1]]; position vector is its transpose.
        var r = new double[3, 3]
        {
            { 1, rz, -ry },
            { -rz, 1, rx },
            { ry, -rx, 1 },
        };
        if (!CoordinateFrame)
        {
            (r[0, 1], r[1, 0]) = (r[1, 0], r[0, 1]);
            (r[0, 2], r[2, 0]) = (r[2, 0], r[0, 2]);
            (r[1, 2], r[2, 1]) = (r[2, 1], r[1, 2]);
        }
        return (t, r, scale);
    }
}

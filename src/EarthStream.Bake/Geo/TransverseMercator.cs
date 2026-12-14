namespace EarthStream.Bake.Geo;

/// <summary>
/// Ellipsoidal Transverse Mercator by the Krüger series to sixth order in the third flattening n
/// (Karney 2011, "Transverse Mercator with an accuracy of a few nanometers", J. Geodesy 85, eqs. 7-9, 35, 36).
/// Good to well under a millimetre within a UTM zone and a few millimetres out to about 4 degrees from the
/// central meridian. No origin latitude (UTM uses the equator).
/// </summary>
public sealed class TransverseMercator
{
    private readonly double _e, _e2, _k0A, _lon0, _x0, _y0;
    private readonly double[] _alpha = new double[7]; // index 1..6
    private readonly double[] _beta = new double[7];

    /// <param name="ellipsoid">Reference ellipsoid.</param>
    /// <param name="centralMeridianDeg">Longitude of the central meridian, degrees.</param>
    /// <param name="k0">Scale on the central meridian.</param>
    /// <param name="falseEasting">Added to x, metres.</param>
    /// <param name="falseNorthing">Added to y, metres.</param>
    public TransverseMercator(Ellipsoid ellipsoid, double centralMeridianDeg, double k0, double falseEasting, double falseNorthing)
    {
        Ellipsoid = ellipsoid;
        CentralMeridianDeg = centralMeridianDeg;
        K0 = k0;
        _lon0 = centralMeridianDeg;
        _x0 = falseEasting;
        _y0 = falseNorthing;
        _e = ellipsoid.E;
        _e2 = ellipsoid.E2;
        double n = ellipsoid.N, n2 = n * n, n3 = n2 * n, n4 = n3 * n, n5 = n4 * n, n6 = n5 * n;
        double rectifyingRadius = ellipsoid.A / (1 + n) * (1 + n2 / 4 + n4 / 64 + n6 / 256);
        _k0A = k0 * rectifyingRadius;

        _alpha[1] = n / 2 - 2.0 / 3 * n2 + 5.0 / 16 * n3 + 41.0 / 180 * n4 - 127.0 / 288 * n5 + 7891.0 / 37800 * n6;
        _alpha[2] = 13.0 / 48 * n2 - 3.0 / 5 * n3 + 557.0 / 1440 * n4 + 281.0 / 630 * n5 - 1983433.0 / 1935360 * n6;
        _alpha[3] = 61.0 / 240 * n3 - 103.0 / 140 * n4 + 15061.0 / 26880 * n5 + 167603.0 / 181440 * n6;
        _alpha[4] = 49561.0 / 161280 * n4 - 179.0 / 168 * n5 + 6601661.0 / 7257600 * n6;
        _alpha[5] = 34729.0 / 80640 * n5 - 3418889.0 / 1995840 * n6;
        _alpha[6] = 212378941.0 / 319334400 * n6;

        _beta[1] = n / 2 - 2.0 / 3 * n2 + 37.0 / 96 * n3 - 1.0 / 360 * n4 - 81.0 / 512 * n5 + 96199.0 / 604800 * n6;
        _beta[2] = 1.0 / 48 * n2 + 1.0 / 15 * n3 - 437.0 / 1440 * n4 + 46.0 / 105 * n5 - 1118711.0 / 3870720 * n6;
        _beta[3] = 17.0 / 480 * n3 - 37.0 / 840 * n4 - 209.0 / 4480 * n5 + 5569.0 / 90720 * n6;
        _beta[4] = 4397.0 / 161280 * n4 - 11.0 / 504 * n5 - 830251.0 / 7257600 * n6;
        _beta[5] = 4583.0 / 161280 * n5 - 108847.0 / 3991680 * n6;
        _beta[6] = 20648693.0 / 638668800 * n6;
    }

    public Ellipsoid Ellipsoid { get; }
    public double CentralMeridianDeg { get; }
    public double K0 { get; }

    /// <summary>Geodetic latitude and longitude (degrees) to easting x and northing y (metres).</summary>
    public (double X, double Y) Forward(double latDeg, double lonDeg)
    {
        double lam = GeoMath.WrapLon(lonDeg - _lon0) * GeoMath.DegToRad;
        double phi = latDeg * GeoMath.DegToRad;
        double tau = Math.Tan(phi);
        double tauP = TauPrime(tau);
        double cl = Math.Cos(lam), sl = Math.Sin(lam);
        double xiP = Math.Atan2(tauP, cl);
        double etaP = Math.Asinh(sl / Math.Sqrt(tauP * tauP + cl * cl));
        // At the pole tan is huge but finite in double; atan2 / asinh above still give xi' = pi/2, eta' = 0.
        double xi = xiP, eta = etaP;
        for (int j = 1; j <= 6; j++)
        {
            double a = 2 * j * xiP, b = 2 * j * etaP;
            xi += _alpha[j] * Math.Sin(a) * Math.Cosh(b);
            eta += _alpha[j] * Math.Cos(a) * Math.Sinh(b);
        }
        return (_x0 + _k0A * eta, _y0 + _k0A * xi);
    }

    /// <summary>Easting x and northing y (metres) to geodetic latitude and longitude (degrees, longitude in [-180, 180)).</summary>
    public (double LatDeg, double LonDeg) Inverse(double x, double y)
    {
        double xi = (y - _y0) / _k0A, eta = (x - _x0) / _k0A;
        double xiP = xi, etaP = eta;
        for (int j = 1; j <= 6; j++)
        {
            double a = 2 * j * xi, b = 2 * j * eta;
            xiP -= _beta[j] * Math.Sin(a) * Math.Cosh(b);
            etaP -= _beta[j] * Math.Cos(a) * Math.Sinh(b);
        }
        double she = Math.Sinh(etaP), cxi = Math.Cos(xiP);
        double lam = Math.Atan2(she, cxi);
        double tauP = Math.Sin(xiP) / Math.Sqrt(she * she + cxi * cxi);
        double tau = TauFromTauPrime(tauP);
        double lat = Math.Atan(tau) * GeoMath.RadToDeg;
        double lon = GeoMath.WrapLon(_lon0 + lam * GeoMath.RadToDeg);
        return (lat, lon);
    }

    /// <summary>tan of the conformal latitude from tan of the geodetic latitude (Karney 2011 eqs. 7-9).</summary>
    private double TauPrime(double tau)
    {
        double sigma = Math.Sinh(_e * Math.Atanh(_e * tau / Math.Sqrt(1 + tau * tau)));
        return tau * Math.Sqrt(1 + sigma * sigma) - sigma * Math.Sqrt(1 + tau * tau);
    }

    /// <summary>Inverse of <see cref="TauPrime"/> by Newton's method (Karney 2011 eqs. 19-21).</summary>
    private double TauFromTauPrime(double tauP)
    {
        double tau = tauP / (1 - _e2);
        for (int i = 0; i < 8; i++)
        {
            double tp = TauPrime(tau);
            double s1 = Math.Sqrt(1 + tau * tau);
            double dtau = (tauP - tp) / Math.Sqrt(1 + tp * tp) * (1 + (1 - _e2) * tau * tau) / ((1 - _e2) * s1);
            tau += dtau;
            if (Math.Abs(dtau) <= 1e-15 * Math.Max(1.0, Math.Abs(tau))) break;
        }
        return tau;
    }
}

using EarthStream.Bake.Geo;

namespace EarthStream.Bake.Tests;

public static class GeoProjectionTests
{
    /// <summary>pyproj forward within 1 mm up to 3 deg from the central meridian, 5 mm out to 3.5 deg.</summary>
    [Test]
    public static void UtmForwardMatchesPyproj()
    {
        double worstIn = 0, worstOut = 0;
        int n = 0;
        foreach (var c in GeoFixtures.Utm)
        {
            var crs = Crs.FromEpsg(c.Epsg);
            var (x, y) = crs.Forward(c.Lat, c.Lon);
            double err = Math.Sqrt((x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y));
            bool inside = Math.Abs(c.Off) <= 3.0 + 1e-9;
            double tol = inside ? 0.001 : 0.005;
            if (!(err <= tol)) Assert.Fail($"EPSG:{c.Epsg} lat {c.Lat} lon {c.Lon}: ({x:R}, {y:R}) vs pyproj ({c.X:R}, {c.Y:R}), {err * 1000:F3} mm");
            if (inside) worstIn = Math.Max(worstIn, err); else worstOut = Math.Max(worstOut, err);
            n++;
        }
        Assert.True(n > 1000, $"only {n} UTM fixture points");
        Console.WriteLine($"      {n} points; worst {worstIn:G3} m within 3 deg, {worstOut:G3} m at 3.5 deg");
    }

    /// <summary>Inverse of pyproj's (x, y) lands on the original lat/lon within the same ground tolerances.</summary>
    [Test]
    public static void UtmInverseMatchesPyproj()
    {
        double worst = 0;
        foreach (var c in GeoFixtures.Utm)
        {
            var crs = Crs.FromEpsg(c.Epsg);
            var (lat, lon) = crs.Inverse(c.X, c.Y);
            double err = GeoFixtures.GroundMetres(lat, lon, c.InvLat, c.InvLon);
            double tol = Math.Abs(c.Off) <= 3.0 + 1e-9 ? 0.001 : 0.005;
            if (!(err <= tol)) Assert.Fail($"EPSG:{c.Epsg} ({c.X}, {c.Y}): ({lat:R}, {lon:R}) vs pyproj ({c.InvLat:R}, {c.InvLon:R}), {err * 1000:F3} mm");
            Assert.True(lon >= -180 && lon < 180, $"lon {lon} out of [-180, 180)");
            worst = Math.Max(worst, err);
        }
        Console.WriteLine($"      worst inverse {worst:G3} m");
    }

    /// <summary>Forward then inverse returns the input within 1e-9 deg, across zones, both hemispheres, out to 3.5 deg off-meridian.</summary>
    [Test]
    public static void UtmRoundTrip()
    {
        double worst = 0;
        foreach (int code in new[] { 32601, 32614, 32631, 32660, 32701, 32733, 32760, 26914, 6343, 6328 })
        {
            var crs = (UtmCrs)Crs.FromEpsg(code);
            double latLo = crs.North ? 0 : -80, latHi = crs.North ? 84 : 0;
            for (double lat = latLo; lat <= latHi; lat += 2.1)
            for (double off = -3.5; off <= 3.5; off += 0.25)
            {
                double lon = crs.CentralMeridianDeg + off;
                var (x, y) = crs.Forward(lat, lon);
                var (lat2, lon2) = crs.Inverse(x, y);
                double e = Math.Max(Math.Abs(lat2 - lat), Math.Abs(GeoFixtures.LonDiff(lon2, lon)));
                worst = Math.Max(worst, e);
                if (!(e < 1e-9)) Assert.Fail($"EPSG:{code} lat {lat} lon {lon}: round trip ({lat2:R}, {lon2:R}), err {e:G3} deg");
            }
        }
        Console.WriteLine($"      worst round trip {worst:G3} deg");
    }

    /// <summary>
    /// Checks the Krüger coefficients themselves: on the central meridian TM northing is k0 times the meridian arc,
    /// so on fat ellipsoids (1/f = 10, 20, 40; rounder ones hit double rounding) the forward and inverse series must reproduce a numerically integrated
    /// arc length with an error that scales as a n^7 (truncation after the n^6 terms). A wrong n^5 or n^6
    /// coefficient would make error / (a n^7) grow as the ellipsoid gets rounder.
    /// </summary>
    [Test]
    public static void KrugerSeriesTruncatesAtSeventhOrder()
    {
        foreach (double invF in new[] { 10.0, 20.0, 40.0 })
        {
            var ell = new Ellipsoid("fat", 6378137.0, invF);
            var tm = new TransverseMercator(ell, 0, 1.0, 0, 0);
            double worstF = 0, worstI = 0;
            for (double latDeg = -85; latDeg <= 85; latDeg += 5)
            {
                double m = MeridianArc(ell, latDeg * Math.PI / 180);
                var (x, y) = tm.Forward(latDeg, 0);
                Assert.Near(0, x, 1e-9);
                worstF = Math.Max(worstF, Math.Abs(y - m));
                var (lat2, _) = tm.Inverse(0, m);
                worstI = Math.Max(worstI, Math.Abs(lat2 - latDeg) * Math.PI / 180 * ell.A);
            }
            double unit = ell.A * Math.Pow(ell.N, 7);
            Console.WriteLine($"      1/f {invF}: forward {worstF / unit:F2}, inverse {worstI / unit:F2} x a n^7");
            Assert.AtMost(10, worstF / unit, $"forward series at 1/f {invF}");
            Assert.AtMost(10, worstI / unit, $"inverse series at 1/f {invF}");
            // Off the meridian the alpha and beta series must stay inverse to each other.
            for (double latDeg = -80; latDeg <= 80; latDeg += 10)
            for (double lon = -4; lon <= 4; lon += 1)
            {
                var (x, y) = tm.Forward(latDeg, lon);
                var (la, lo) = tm.Inverse(x, y);
                Assert.AtMost(100 * Math.Pow(ell.N, 7), Math.Max(Math.Abs(la - latDeg), Math.Abs(lo - lon)) * Math.PI / 180,
                    $"fat round trip at {latDeg}, {lon}, 1/f {invF}");
            }
        }
    }

    /// <summary>Meridian arc from the equator, metres, by composite Simpson on 20000 intervals.</summary>
    private static double MeridianArc(Ellipsoid e, double phi)
    {
        const int n = 20000;
        double h = phi / n, sum = 0;
        for (int i = 0; i <= n; i++)
        {
            double p = i * h, s = Math.Sin(p);
            double f = e.A * (1 - e.E2) / Math.Pow(1 - e.E2 * s * s, 1.5);
            sum += (i == 0 || i == n ? 1 : i % 2 == 1 ? 4 : 2) * f;
        }
        return sum * h / 3;
    }

    /// <summary>Known values: the equator on the central meridian (both hemispheres) and the WGS84 meridian arc to 45 deg.</summary>
    [Test]
    public static void UtmKnownPoints()
    {
        // The equator on the central meridian.
        var z31 = Crs.FromEpsg(32631);
        var (x, y) = z31.Forward(0, 3);
        Assert.Near(500000, x, 1e-6);
        Assert.Near(0, y, 1e-6);
        var z31s = Crs.FromEpsg(32731);
        (x, y) = z31s.Forward(0, 3);
        Assert.Near(10000000, y, 1e-6);
        // WGS84 meridian arc from the equator to 45 deg is 4 984 944.378 m; UTM northing is k0 = 0.9996 times it.
        (x, y) = Crs.FromEpsg(32631).Forward(45, 3);
        Assert.Near(500000, x, 1e-6);
        Assert.Near(4984944.378 * 0.9996, y, 0.001);
    }

    [Test]
    public static void Epsg4326AxisOrderIsLonLat()
    {
        var g = Crs.FromEpsg(4326);
        Assert.True(g.IsGeographic);
        var (x, y) = g.Forward(25.99, -97.15);
        Assert.Equal(-97.15, x);
        Assert.Equal(25.99, y);
        var (lat, lon) = g.Inverse(-97.15, 25.99);
        Assert.Equal(25.99, lat);
        Assert.Equal(-97.15, lon);
    }

    [Test]
    public static void FromEpsgCoversEverySupportedCodeAndRejectsOthers()
    {
        int count = 0;
        foreach (int code in Crs.SupportedCodes())
        {
            var crs = Crs.FromEpsg(code);
            Assert.Equal(code, crs.Epsg);
            Assert.True(Crs.IsSupported(code));
            if (crs is UtmCrs u)
            {
                int expectZone = code switch
                {
                    >= 32701 => code - 32700,
                    >= 32601 => code - 32600,
                    >= 26901 => code - 26900,
                    6328 => 59,
                    6329 => 60,
                    _ => code - 6329,
                };
                Assert.Equal(expectZone, u.Zone, $"zone of EPSG:{code}");
                Assert.Equal(code is < 32701 or > 32760, u.North, $"hemisphere of EPSG:{code}");
                Assert.Equal(code >= 32601 ? GeodeticDatum.Wgs84 : GeodeticDatum.Nad83, u.Datum, $"datum of EPSG:{code}");
                Assert.True(ReferenceEquals(u.Ellipsoid, code >= 32601 ? Ellipsoid.Wgs84 : Ellipsoid.Grs80));
            }
            count++;
        }
        Assert.Equal(1 + 1 + 21 + 23 + 60 + 60, count);
        var nztm = Crs.FromEpsg(2193);
        Assert.True(nztm is TransverseMercatorCrs && nztm.Datum == GeodeticDatum.Nzgd2000 && ReferenceEquals(nztm.Ellipsoid, Ellipsoid.Grs80), "EPSG:2193 is NZTM2000 on GRS80");
        Assert.Equal(14, ((UtmCrs)Crs.FromEpsg(6343)).Zone);
        Assert.Equal(-99.0, ((UtmCrs)Crs.FromEpsg(6343)).CentralMeridianDeg);
        foreach (int bad in new[] { 0, 3857, 4269, 6318, 6349, 6350, 26924, 26929, 32600, 32661, 32700, 32761, 2192, 2154, 28992 })
        {
            Assert.False(Crs.IsSupported(bad), $"EPSG:{bad} should be unsupported");
            Assert.Throws<NotSupportedException>(() => Crs.FromEpsg(bad));
        }
    }
}

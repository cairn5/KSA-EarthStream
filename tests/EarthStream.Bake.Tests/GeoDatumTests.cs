using EarthStream.Bake.Geo;

namespace EarthStream.Bake.Tests;

public static class GeoDatumTests
{
    /// <summary>Georef.ToSource against esbaker.datum.Georef.forward within 1 cm (shifted and unshifted cases).</summary>
    [Test]
    public static void GeorefForwardMatchesDatumPy()
    {
        double worst = 0;
        int n = 0;
        foreach (var c in GeoFixtures.Georef)
        {
            var g = MakeGeoref(c);
            var (x, y) = g.ToSource(c.Lat, c.Lon);
            double err = Math.Sqrt((x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y));
            if (g.Crs.IsGeographic) err = GeoFixtures.GroundMetres(y, x, c.Y, c.X);
            if (!(err <= 0.01)) Assert.Fail($"{g} ({c.Lat}, {c.Lon}): ({x:R}, {y:R}) vs datum.py ({c.X:R}, {c.Y:R}), {err * 1000:F2} mm");
            worst = Math.Max(worst, err);
            n++;
        }
        Assert.True(n >= 80, $"only {n} georef fixture points");
        Console.WriteLine($"      {n} points; worst {worst:G3} m");
    }

    /// <summary>Georef.FromSource against esbaker.datum.Georef.inverse within 1 cm on the ground.</summary>
    [Test]
    public static void GeorefInverseMatchesDatumPy()
    {
        double worst = 0;
        foreach (var c in GeoFixtures.Georef)
        {
            var g = MakeGeoref(c);
            var (lat, lon) = g.FromSource(c.InvX, c.InvY);
            double err = GeoFixtures.GroundMetres(lat, lon, c.InvLat, c.InvLon);
            if (!(err <= 0.01)) Assert.Fail($"{g} ({c.InvX}, {c.InvY}): ({lat:R}, {lon:R}) vs datum.py ({c.InvLat:R}, {c.InvLon:R}), {err * 1000:F2} mm");
            worst = Math.Max(worst, err);
        }
        Console.WriteLine($"      worst {worst:G3} m");
    }

    /// <summary>The shift alone (EPSG:9000 -> 6318 and back, lat/lon only) against pyproj within 1 mm.</summary>
    [Test]
    public static void HelmertShiftMatchesPyproj()
    {
        double worst = 0;
        foreach (var c in GeoFixtures.Georef.Where(c => c.Epoch != null))
        {
            var g = MakeGeoref(c);
            var (la, lo) = g.ShiftForward(c.Lat, c.Lon);
            double e1 = GeoFixtures.GroundMetres(la, lo, c.ShiftLat, c.ShiftLon);
            var (rla, rlo) = g.ShiftReverse(c.Lat, c.Lon);
            double e2 = GeoFixtures.GroundMetres(rla, rlo, c.RShiftLat, c.RShiftLon);
            if (!(Math.Max(e1, e2) <= 0.001)) Assert.Fail($"{g} ({c.Lat}, {c.Lon}): forward {e1 * 1000:F3} mm, reverse {e2 * 1000:F3} mm off pyproj");
            worst = Math.Max(worst, Math.Max(e1, e2));
        }
        Console.WriteLine($"      worst {worst:G3} m");
    }

    /// <summary>
    /// Sanity on magnitude and direction: at Starbase NAD83(2011) coordinates of a fixed point are about 1.1 m from
    /// its ITRF2014 coordinates, mostly east (about +1.05 m east, -0.39 m north at 2023.0), growing slowly with epoch.
    /// </summary>
    [Test]
    public static void ShiftAtStarbaseIsAboutOnePointOneMetresEast()
    {
        var g23 = new Georef(6343, DatumShift.Itrf2014ToNad83_2011, 2023.0);
        var g248 = new Georef(6343, DatumShift.Itrf2014ToNad83_2011, 2024.8);
        var plain = new Georef(6343);
        var (x0, y0) = plain.ToSource(25.99, -97.15);
        var (x1, y1) = g23.ToSource(25.99, -97.15);
        var (x2, y2) = g248.ToSource(25.99, -97.15);
        double d23 = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
        double d248 = Math.Sqrt((x2 - x0) * (x2 - x0) + (y2 - y0) * (y2 - y0));
        Console.WriteLine($"      2023.0: dE {x1 - x0:F3} dN {y1 - y0:F3} |d| {d23:F3} m; 2024.8: dE {x2 - x0:F3} dN {y2 - y0:F3} |d| {d248:F3} m");
        Assert.True(d23 is > 1.0 and < 1.25, $"shift {d23} m");
        Assert.True(x1 - x0 is > 0.9 and < 1.2, $"east {x1 - x0}");   // grid east, near enough true east at 2 deg off-meridian
        Assert.True(y1 - y0 is > -0.6 and < -0.2, $"north {y1 - y0}");
        Assert.True(d248 > d23 && d248 - d23 < 0.05, $"epoch drift {d248 - d23} m over 1.8 yr");
    }

    /// <summary>Forward then inverse through the shift returns the page lat/lon within 1e-9 deg (about 0.1 mm).</summary>
    [Test]
    public static void GeorefRoundTrip()
    {
        double worst = 0;
        foreach (int code in new[] { 6343, 26914, 6339, 32614, 4326 })
        foreach (double epoch in new[] { 2010.0, 2023.0, 2024.8 })
        {
            var g = new Georef(code, DatumShift.Itrf2014ToNad83_2011, epoch);
            for (double lat = 20; lat <= 60; lat += 4.3)
            for (double lon = -125; lon <= -65; lon += 7.7)
            {
                var (x, y) = g.ToSource(lat, lon);
                var (lat2, lon2) = g.FromSource(x, y);
                double e = Math.Max(Math.Abs(lat2 - lat), Math.Abs(GeoFixtures.LonDiff(lon2, lon)));
                worst = Math.Max(worst, e);
            }
        }
        Console.WriteLine($"      worst {worst:G3} deg");
        Assert.AtMost(1e-9, worst);
    }

    [Test]
    public static void GeorefArgumentRules()
    {
        Assert.Throws<ArgumentException>(() => _ = new Georef(6343, DatumShift.Itrf2014ToNad83_2011));
        Assert.Throws<NotSupportedException>(() => _ = new Georef(3857));
        Assert.True(new Georef(4326).IsIdentity);
        Assert.False(new Georef(4326, DatumShift.Itrf2014ToNad83_2011, 2023.0).IsIdentity);
        Assert.False(new Georef(6343).IsIdentity);
        Assert.Equal(null, new Georef(6343, DatumShift.None, 2023.0).Epoch);
        var (x, y) = new Georef(4326).ToSource(25.99, -97.15);
        Assert.Equal(-97.15, x);
        Assert.Equal(25.99, y);
    }

    /// <summary>Geocentric conversion round trip on GRS80 and a known value (equator, prime meridian).</summary>
    [Test]
    public static void GeocentricRoundTrip()
    {
        var g = Ellipsoid.Grs80;
        var (x, y, z) = g.ToGeocentric(0, 0, 0);
        Assert.Near(6378137.0, x, 1e-9);
        Assert.Near(0, y, 1e-9);
        Assert.Near(0, z, 1e-9);
        for (double lat = -89.5; lat <= 89.5; lat += 7.1)
        for (double lon = -179; lon < 180; lon += 23.3)
        foreach (double h in new[] { -100.0, 0.0, 1234.5 })
        {
            var p = g.ToGeocentric(lat, lon, h);
            var (la, lo, hh) = g.FromGeocentric(p.X, p.Y, p.Z);
            Assert.AtMost(1e-11, Math.Abs(la - lat));
            Assert.AtMost(1e-11, Math.Abs(lo - lon));
            Assert.AtMost(1e-6, Math.Abs(hh - h));
        }
    }

    private static Georef MakeGeoref(GeoFixtures.GeorefCase c) => c.Epoch is { } e
        ? new Georef(c.Epsg, DatumShift.Itrf2014ToNad83_2011, e)
        : new Georef(c.Epsg);
}

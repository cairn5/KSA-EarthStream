namespace EarthStream.Bake.Geo;

/// <summary>The geodetic datum a CRS is referenced to (only what the baker distinguishes).</summary>
public enum GeodeticDatum
{
    /// <summary>WGS 84 (EPSG:4326 and the 326xx / 327xx UTM codes).</summary>
    Wgs84,

    /// <summary>NAD83 or NAD83(2011) on GRS80 (EPSG:269xx and 6328-6348).</summary>
    Nad83,

    /// <summary>NZGD2000 on GRS80 (EPSG:2193), a semi-dynamic datum: see <see cref="NzgdDeformation"/>.</summary>
    Nzgd2000,
}

/// <summary>
/// A source coordinate reference system: a map projection on its own geodetic datum.
/// <para>
/// AXIS ORDER: always x = easting or LONGITUDE, y = northing or LATITUDE, whatever EPSG's official axis order is
/// (pyproj's always_xy=True). For EPSG:4326 that means x = lon, y = lat, in degrees. Method arguments are
/// named and ordered (latDeg, lonDeg) for geodetic input and (x, y) for projected input; read the names.
/// </para>
/// <para>
/// These are pure conversions on the CRS's own datum: no datum shift. Use <see cref="Georef"/> to go from page
/// (WGS84) lat/lon into a source CRS with the datum shift that source needs.
/// </para>
/// </summary>
public interface ICrs
{
    int Epsg { get; }
    string Name { get; }
    GeodeticDatum Datum { get; }
    Ellipsoid Ellipsoid { get; }

    /// <summary>True for EPSG:4326, where x = lon and y = lat in degrees.</summary>
    bool IsGeographic { get; }

    /// <summary>Geodetic lat/lon on this CRS's datum (degrees) to (x, y): easting/northing in metres, or (lon, lat) in degrees.</summary>
    (double X, double Y) Forward(double latDeg, double lonDeg);

    /// <summary>(x, y) to geodetic lat/lon on this CRS's datum (degrees, lon in [-180, 180)).</summary>
    (double LatDeg, double LonDeg) Inverse(double x, double y);
}

/// <summary>EPSG:4326, WGS 84 geographic. x = LONGITUDE, y = LATITUDE (degrees).</summary>
public sealed class GeographicCrs : ICrs
{
    public static readonly GeographicCrs Wgs84 = new();

    private GeographicCrs() { }

    public int Epsg => 4326;
    public string Name => "WGS 84";
    public GeodeticDatum Datum => GeodeticDatum.Wgs84;
    public Ellipsoid Ellipsoid => Ellipsoid.Wgs84;
    public bool IsGeographic => true;

    /// <summary>Returns (x = lon, y = lat).</summary>
    public (double X, double Y) Forward(double latDeg, double lonDeg) => (lonDeg, latDeg);

    /// <summary>Takes (x = lon, y = lat).</summary>
    public (double LatDeg, double LonDeg) Inverse(double x, double y) => (y, x);
}

/// <summary>UTM: Transverse Mercator, k0 0.9996, false easting 500 000 m, false northing 0 (north) or 10 000 000 m (south).</summary>
public sealed class UtmCrs : ICrs
{
    private readonly TransverseMercator _tm;

    public UtmCrs(int epsg, string name, GeodeticDatum datum, int zone, bool north)
    {
        if (zone is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(zone));
        Epsg = epsg;
        Name = name;
        Datum = datum;
        Zone = zone;
        North = north;
        Ellipsoid = datum == GeodeticDatum.Wgs84 ? Ellipsoid.Wgs84 : Ellipsoid.Grs80;
        _tm = new TransverseMercator(Ellipsoid, CentralMeridian(zone), 0.9996, 500000.0, north ? 0.0 : 10000000.0);
    }

    public int Epsg { get; }
    public string Name { get; }
    public GeodeticDatum Datum { get; }
    public Ellipsoid Ellipsoid { get; }
    public bool IsGeographic => false;
    public int Zone { get; }
    public bool North { get; }
    public double CentralMeridianDeg => _tm.CentralMeridianDeg;

    /// <summary>Central meridian of UTM zone 1..60, degrees: -183 + 6 zone.</summary>
    public static double CentralMeridian(int zone) => -183.0 + 6.0 * zone;

    public (double X, double Y) Forward(double latDeg, double lonDeg) => _tm.Forward(latDeg, lonDeg);
    public (double LatDeg, double LonDeg) Inverse(double x, double y) => _tm.Inverse(x, y);

    public override string ToString() => $"EPSG:{Epsg} {Name}";
}

/// <summary>A national Transverse Mercator grid (no latitude of origin): NZTM2000 (EPSG:2193).</summary>
public sealed class TransverseMercatorCrs : ICrs
{
    private readonly TransverseMercator _tm;

    public TransverseMercatorCrs(int epsg, string name, GeodeticDatum datum, Ellipsoid ellipsoid, double centralMeridianDeg, double k0, double falseEasting, double falseNorthing)
    {
        Epsg = epsg;
        Name = name;
        Datum = datum;
        Ellipsoid = ellipsoid;
        _tm = new TransverseMercator(ellipsoid, centralMeridianDeg, k0, falseEasting, falseNorthing);
    }

    public int Epsg { get; }
    public string Name { get; }
    public GeodeticDatum Datum { get; }
    public Ellipsoid Ellipsoid { get; }
    public bool IsGeographic => false;

    public (double X, double Y) Forward(double latDeg, double lonDeg) => _tm.Forward(latDeg, lonDeg);
    public (double LatDeg, double LonDeg) Inverse(double x, double y) => _tm.Inverse(x, y);

    public override string ToString() => $"EPSG:{Epsg} {Name}";
}

/// <summary>Factory for the CRSs the baker supports.</summary>
public static class Crs
{
    /// <summary>
    /// Supported codes:
    /// 4326 (WGS 84 geographic, x = lon, y = lat);
    /// 32601-32660 and 32701-32760 (WGS 84 / UTM zone 1-60 N and S);
    /// 26901-26923 (NAD83 / UTM zone 1N-23N);
    /// 6330-6348 (NAD83(2011) / UTM zone 1N-19N) and 6328, 6329 (NAD83(2011) / UTM zone 59N, 60N);
    /// 2193 (NZGD2000 / New Zealand Transverse Mercator 2000: central meridian 173, k0 0.9996, 1 600 000 E, 10 000 000 N).
    /// NAD83 codes are projected on GRS80; the datum shift, if any, is <see cref="Georef"/>'s job.
    /// </summary>
    /// <exception cref="NotSupportedException">Any other code.</exception>
    public static ICrs FromEpsg(int epsg) =>
        TryFromEpsg(epsg) ?? throw new NotSupportedException($"EPSG:{epsg} is not a supported source CRS");

    public static bool IsSupported(int epsg) => TryFromEpsg(epsg) != null;

    /// <summary>Every supported code, ascending.</summary>
    public static IEnumerable<int> SupportedCodes()
    {
        yield return 2193;
        yield return 4326;
        for (int c = 6328; c <= 6348; c++) yield return c;
        for (int c = 26901; c <= 26923; c++) yield return c;
        for (int c = 32601; c <= 32660; c++) yield return c;
        for (int c = 32701; c <= 32760; c++) yield return c;
    }

    private static readonly TransverseMercatorCrs Nztm =
        new(2193, "NZGD2000 / New Zealand Transverse Mercator 2000", GeodeticDatum.Nzgd2000, Ellipsoid.Grs80, 173.0, 0.9996, 1600000.0, 10000000.0);

    private static ICrs? TryFromEpsg(int epsg)
    {
        if (epsg == 4326) return GeographicCrs.Wgs84;
        if (epsg == 2193) return Nztm;
        if (epsg is >= 32601 and <= 32660)
            return new UtmCrs(epsg, $"WGS 84 / UTM zone {epsg - 32600}N", GeodeticDatum.Wgs84, epsg - 32600, true);
        if (epsg is >= 32701 and <= 32760)
            return new UtmCrs(epsg, $"WGS 84 / UTM zone {epsg - 32700}S", GeodeticDatum.Wgs84, epsg - 32700, false);
        if (epsg is >= 26901 and <= 26923)
            return new UtmCrs(epsg, $"NAD83 / UTM zone {epsg - 26900}N", GeodeticDatum.Nad83, epsg - 26900, true);
        if (epsg is >= 6330 and <= 6348)
            return new UtmCrs(epsg, $"NAD83(2011) / UTM zone {epsg - 6329}N", GeodeticDatum.Nad83, epsg - 6329, true);
        if (epsg is 6328 or 6329)
            return new UtmCrs(epsg, $"NAD83(2011) / UTM zone {epsg - 6269}N", GeodeticDatum.Nad83, epsg - 6269, true);
        return null;
    }
}

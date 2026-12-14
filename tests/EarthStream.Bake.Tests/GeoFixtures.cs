using System.Text.Json;

namespace EarthStream.Bake.Tests;

/// <summary>Loads Fixtures/geo/geo_fixtures.json (made by Fixtures/geo/make_geo_fixtures.py from pyproj and esbaker.datum).</summary>
internal static class GeoFixtures
{
    internal sealed record UtmCase(int Epsg, double Lat, double Lon, double Off, double X, double Y, double InvLat, double InvLon);

    internal sealed record GeorefCase(int Epsg, double? Epoch, double Lat, double Lon, double X, double Y,
        double InvX, double InvY, double InvLat, double InvLon,
        double ShiftLat, double ShiftLon, double RShiftLat, double RShiftLon);

    private static readonly Lazy<(List<UtmCase> Utm, List<GeorefCase> Georef)> Data = new(Load);

    public static List<UtmCase> Utm => Data.Value.Utm;
    public static List<GeorefCase> Georef => Data.Value.Georef;

    private static (List<UtmCase>, List<GeorefCase>) Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "geo", "geo_fixtures.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;
        var utm = root.GetProperty("utm").EnumerateArray().Select(e => new UtmCase(
            e.GetProperty("epsg").GetInt32(), D(e, "lat"), D(e, "lon"), D(e, "off"), D(e, "x"), D(e, "y"),
            D(e, "inv_lat"), D(e, "inv_lon"))).ToList();
        var geo = root.GetProperty("georef").EnumerateArray().Select(e => new GeorefCase(
            e.GetProperty("epsg").GetInt32(),
            e.GetProperty("epoch").ValueKind == JsonValueKind.Null ? null : D(e, "epoch"),
            D(e, "lat"), D(e, "lon"), D(e, "x"), D(e, "y"), D(e, "inv_x"), D(e, "inv_y"), D(e, "inv_lat"), D(e, "inv_lon"),
            D(e, "shift_lat"), D(e, "shift_lon"), D(e, "rshift_lat"), D(e, "rshift_lon"))).ToList();
        return (utm, geo);
    }

    private static double D(JsonElement e, string name) => e.GetProperty(name).GetDouble();

    /// <summary>Approximate ground distance in metres between two lat/lon points a few metres apart or less.</summary>
    public static double GroundMetres(double lat1, double lon1, double lat2, double lon2)
    {
        double dLon = lon1 - lon2;
        if (dLon > 180) dLon -= 360;
        if (dLon < -180) dLon += 360;
        double dn = (lat1 - lat2) * 111_320.0;
        double de = dLon * 111_320.0 * Math.Cos(lat1 * Math.PI / 180.0);
        return Math.Sqrt(dn * dn + de * de);
    }

    /// <summary>Wrap-aware difference of two longitudes, degrees.</summary>
    public static double LonDiff(double a, double b)
    {
        double d = a - b;
        if (d > 180) d -= 360;
        if (d < -180) d += 360;
        return d;
    }
}

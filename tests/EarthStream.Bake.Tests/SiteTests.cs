using EarthStream.Bake.Maps;
using EarthStream.Core.Props;

namespace EarthStream.Bake.Tests;

/// <summary>Car parks and landmarks out of map features, as Overture's base theme writes them (release 2026-11-18.0).</summary>
public static class SiteTests
{
    private const int X = 2262, Y = 3411; // about LC-39A at zoom 13

    private static MapFeature Feature(string kind, MapGeometry type, string tags, params (int X, int Y)[][] parts) =>
        new(type, parts, new Dictionary<string, string> { ["id"] = kind + parts[0][0], ["class"] = kind, ["source_tags"] = tags });

    private static MapFeature Point(string kind, int x, int y, string tags = "{}") => Feature(kind, MapGeometry.Point, tags, [(x, y)]);

    private static SiteTile Make(params MapFeature[] features) => SiteTiles.Make(new MapTile(13, X, Y, 4096, features));

    [Test]
    public static void PylonsFollowTheirLineAndItsVoltage()
    {
        var line = Feature("power_line", MapGeometry.Line, """{"power":"line","voltage":"138000;345000"}""", [(100, 1000), (1100, 2000)]);
        var t = Make(line, Point("power_tower", 600, 1500), Point("power_tower", 3000, 300), Point("power_pole", 300, 1200), Point("power_pole", 2000, 2000));
        Assert.Equal(3, t.Landmarks.Count, "the pole of a street is left out");
        var on = t.Landmarks.Single(l => l is { Kind: LandmarkKind.Pylon, HeightM: 45 });
        Assert.Near(-Math.PI / 4, on.Heading, 1e-6); // y runs down
        Assert.True(t.Landmarks.Any(l => l is { Kind: LandmarkKind.Pylon, HeightM: 30 }), "one without a line");
        Assert.True(t.Landmarks.Any(l => l.Kind == LandmarkKind.PowerPole));
    }

    [Test]
    public static void TurbinesTakeTheirSizeFromTheMap()
    {
        const string wind = "\"generator:source\":\"wind\",\"generator:method\":\"wind_turbine\"";
        var t = Make(Point("generator", 100, 100, $$"""{{{wind}},"rotor:diameter":"102 m","height:hub":"80"}"""), Point("generator", 900, 100, $$"""{{{wind}},"generator:output:electricity":"2.3 MW"}"""),
            Point("generator", 1700, 100, $$"""{{{wind}},"generator:output:electricity":"5 kW"}"""), Point("generator", 2500, 100, """{"generator:source":"solar"}"""));
        Assert.Equal(2, t.Landmarks.Count, "neither a farmyard's nor a solar panel");
        Assert.True(t.Landmarks.Any(l => l is { WidthM: 102, HeightM: 80 }));
        Assert.True(t.Landmarks.Any(l => l.WidthM is > 88 and < 100 && l.HeightM > l.WidthM / 2 + 15));
        Assert.Near(0.3048 * 335, SiteTiles.Metres("335 ft"), 1e-9);
        Assert.Near(0.85, SiteTiles.Megawatts("850 kW"), 1e-9);
        Assert.True(double.IsNaN(SiteTiles.Megawatts("yes")));
    }

    [Test]
    public static void OddMappingsNeitherThrowNorDouble()
    {
        var t = Make(Point("lighting", 100, 100, """{"height":"0.2"}"""), Point("water_tower", 800, 800, "not json"), Point("water_tower", 802, 801), Point("lighting", -20, 50), Point("bench", 5, 5));
        Assert.Equal(2, t.Landmarks.Count, "one of a pair, and none in the margin");
        Assert.True(t.Landmarks.All(l => l.HeightM > 20), "no lamp of 20 cm");
    }

    [Test]
    public static void OnlyCarParksInTheOpenAndCutAtTheTile()
    {
        (int, int)[] Box(int x, int y, int s) => [(x, y), (x + s, y), (x + s, y + s), (x, y + s)];
        var t = Make(Feature("parking", MapGeometry.Polygon, """{"amenity":"parking"}""", Box(4000, 1000, 160)), Feature("parking", MapGeometry.Polygon, """{"parking":"multi-storey"}""", Box(100, 100, 60)),
            Feature("parking", MapGeometry.Polygon, """{"parking":"surface"}""", Box(500, 500, 4)));
        Assert.Equal(1, t.Parks.Count, "not the one with storeys, not the one for a single car");
        double edge = (X + 1) / 8192.0 * 360 - 180;
        Assert.True(t.Parks[0].Rings[0].All(p => p.Lon <= edge + 1e-9) && t.Parks[0].Rings[0].Any(p => Math.Abs(p.Lon - edge) < 1e-9));
    }
}

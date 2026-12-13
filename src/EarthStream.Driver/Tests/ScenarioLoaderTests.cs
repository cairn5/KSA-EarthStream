using System.Runtime.CompilerServices;
using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

public class ScenarioLoaderTests
{
    private static string RepoFile(string relative, [CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", relative));

    private static string ShippedJson => File.ReadAllText(RepoFile(Path.Combine("scripts", "scenarios.json")));

    [Fact]
    public void ShippedScenarioFileHasTheRequiredScenarios()
    {
        IReadOnlyList<Scenario> all = ScenarioLoader.LoadAll(ShippedJson);
        Assert.Contains(all, s => s.Name == "starbase-checker");
        Assert.Contains(all, s => s.Name == "starbase-descent");
        Assert.Contains(all, s => s.Name == "gulf-overview");
    }

    [Fact]
    public void StarbaseCheckerCoversNadirAndObliqueAtOlmA()
    {
        Scenario s = ScenarioLoader.Find(ShippedJson, "starbase-checker");

        Assert.Equal("Earth", s.Body);
        Assert.All(s.Poses, p =>
        {
            Assert.Equal(25.9967, p.Latitude, 6);
            Assert.Equal(-97.1544, p.Longitude, 6);
            Assert.Equal(AltitudeReference.Terrain, p.AltitudeReference);
        });
        Assert.Contains(s.Poses, p => p.Altitude == 1500 && p.Pitch == -90);
        Assert.Contains(s.Poses, p => p.Altitude == 300);
        Assert.Contains(s.Poses, p => p.Altitude == 30 && p.Pitch > -90);
        Assert.NotNull(s.Sun);
        Assert.Equal(25.9967, s.Sun!.Latitude, 6); // defaults to the first pose
    }

    [Fact]
    public void StarbaseDescentGoesFrom100KmTo50M()
    {
        Scenario s = ScenarioLoader.Find(ShippedJson, "starbase-descent");
        Assert.Equal(new double[] { 100000, 20000, 5000, 1500, 300, 50 }, s.Poses.Select(p => p.Altitude));
    }

    [Fact]
    public void GulfOverviewHas400And50KmViewsAndOverridesOneTimingValue()
    {
        Scenario s = ScenarioLoader.Find(ShippedJson, "gulf-overview");
        Assert.Contains(s.Poses, p => p.Altitude == 400000);
        Assert.Contains(s.Poses, p => p.Altitude == 50000);
        Assert.Equal(180, s.Timing.SettleFrames);
        Assert.Equal(120, s.Timing.WarmFrames); // inherited from defaults
    }

    [Fact]
    public void LookupIsCaseInsensitiveAndUnknownNamesListTheKnownOnes()
    {
        Assert.Equal("starbase-descent", ScenarioLoader.Find(ShippedJson, "Starbase-Descent").Name);
        var ex = Assert.Throws<ScenarioException>(() => ScenarioLoader.Find(ShippedJson, "nope"));
        Assert.Contains("starbase-checker", ex.Message);
    }

    private const string Minimal = """
        { "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 1, "lon": 2, "alt": 10 } ] } ] }
        """;

    [Fact]
    public void DefaultsApplyWhenOmitted()
    {
        Scenario s = ScenarioLoader.Find(Minimal, "s");
        Pose p = Assert.Single(s.Poses);
        Assert.Equal("Earth", s.Body);
        Assert.Equal(-90, p.Pitch);
        Assert.Equal(0, p.Heading);
        Assert.Equal(AltitudeReference.Terrain, p.AltitudeReference);
        Assert.Equal(DriverTiming.Default, s.Timing);
        Assert.Null(s.Sun);
        Assert.False(s.MoveVehicle);
    }

    [Theory]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [] } ] }""", "at least one pose")]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 91, "lon": 0, "alt": 1 } ] } ] }""", "lat")]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1, "pitch": -95 } ] } ] }""", "pitch")]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 0, "lon": 0 } ] } ] }""", "alt: required")]
    [InlineData("""{ "scenarios": [ { "name": "bad name", "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] } ] }""", "letters, digits")]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 }, { "name": "P", "lat": 0, "lon": 0, "alt": 1 } ] } ] }""", "duplicate pose")]
    [InlineData("""{ "scenarios": [ { "name": "s", "timing": { "warmFrames": 900 }, "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] } ] }""", "warmFrames")]
    [InlineData("""{ "scenarios": [ { "name": "s", "timing": { "screenshotFlags": "warm=5" }, "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] } ] }""", "screenshotFlags")]
    [InlineData("""{ "scenarios": [ { "name": "s", "sun": { "elevationDeg": 45, "phase": "noon" }, "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] } ] }""", "phase")]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": "north", "lon": 0, "alt": 1 } ] } ] }""", "expected a number")]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] }, ] }""", "not valid JSON")]
    public void InvalidFilesFailWithThePath(string json, string expectedFragment)
    {
        var ex = Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(json));
        Assert.Contains(expectedFragment, ex.Message);
    }
}

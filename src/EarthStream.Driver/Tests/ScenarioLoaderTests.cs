using System.Runtime.CompilerServices;
using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

public class ScenarioLoaderTests
{
    internal static string RepoFile(string relative, [CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", relative));

    private static string ShippedJson => File.ReadAllText(RepoFile(Path.Combine("scripts", "scenarios.json")));

    [Fact]
    public void ShippedScenarioFileHasTheRequiredScenarios()
    {
        IReadOnlyList<Scenario> all = ScenarioLoader.LoadAll(ShippedJson);
        Assert.Contains(all, s => s.Name == "starbase-checker");
        Assert.Contains(all, s => s.Name == "starbase-descent");
        Assert.Contains(all, s => s.Name == "gulf-overview");
        Assert.Contains(all, s => s.Name == "smoke");
    }

    [Fact]
    public void HeroShotsAreLargeAndWaitForTheGround()
    {
        IReadOnlyList<Scenario> all = ScenarioLoader.LoadAll(File.ReadAllText(RepoFile(Path.Combine("scripts", "scenarios-hero.json"))));
        Assert.All(all, s => Assert.Equal(2, s.Timing.ScreenshotScale));
        Assert.All(all.SelectMany(s => s.Poses), p => Assert.True(p.WaitOnDemandIdleSeconds > 0));
        // hero-shots.ps1 collects every picture in one folder, by pose name.
        Assert.Equal(all.Sum(s => s.Poses.Count), all.SelectMany(s => s.Poses).Select(p => p.Name).Distinct().Count());
    }

    [Fact]
    public void OnDemandScenariosWaitForBakingAndDeleteThroughTheHook()
    {
        IReadOnlyList<Scenario> all = ScenarioLoader.LoadAll(ShippedJson);
        Scenario starbase = all.Single(s => s.Name == "ondemand-starbase");
        Assert.True(starbase.LogOnDemand);
        Assert.Contains(starbase.Poses, p => p.Altitude == 50000);
        Assert.Contains(starbase.Poses, p => p.Altitude == 1000);
        Assert.All(starbase.Poses, p => Assert.True(p.WaitOnDemandIdleSeconds > 0));
        Assert.Contains(all.Single(s => s.Name == "ondemand-europe").Poses, p => p.Latitude == 46.5 && p.Longitude == 6.7);

        Scenario delete = all.Single(s => s.Name == "ondemand-delete-cache");
        Assert.Equal([null, "delete:all", null], delete.Poses.Select(p => p.EarthStreamCommand));
        Assert.True(delete.Poses[^1].WaitOnDemandIdleSeconds > 0);
    }

    [Fact]
    public void OnDemandPoseKeysAreChecked()
    {
        const string Template = """{ "scenarios": [ { "name": "x", "poses": [ { "name": "p", "lat": 1, "lon": 2, "alt": 100, "heading": 0, "pitch": -90 EXTRA } ] } ] }""";
        Pose p = ScenarioLoader.LoadAll(Template.Replace("EXTRA", "")).Single().Poses.Single();
        Assert.Null(p.EarthStreamCommand);
        Assert.Equal(0, p.WaitOnDemandIdleSeconds);
        p = ScenarioLoader.LoadAll(Template.Replace("EXTRA", """, "earthStream": " delete:aerials ", "waitOnDemandIdleSeconds": 30""")).Single().Poses.Single();
        Assert.Equal("delete:aerials", p.EarthStreamCommand);
        Assert.Equal(30, p.WaitOnDemandIdleSeconds);
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Template.Replace("EXTRA", """, "waitOnDemandIdleSeconds": -1""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Template.Replace("EXTRA", ", \"earthStream\": \" \"")));
    }

    [Fact]
    public void SmokeIsTheShortestPossibleRun()
    {
        IReadOnlyList<Scenario> all = ScenarioLoader.LoadAll(ShippedJson);
        Scenario smoke = all.Single(s => s.Name == "smoke");

        Pose p = Assert.Single(smoke.Poses);
        Assert.Equal(25.9967, p.Latitude, 6);
        Assert.Equal(-97.1544, p.Longitude, 6);
        Assert.Equal(1500, p.Altitude);
        Assert.Equal(-90, p.Pitch);
        Assert.Null(smoke.Sun);          // no time warp
        Assert.Null(smoke.Save);         // the sandbox the profile boots into
        Assert.False(smoke.MoveVehicle);

        // Nothing else waits fewer frames in total.
        static int Frames(Scenario s) => s.Timing.BootFrames
            + (s.Poses.Count + (s.Flight?.Shots.Count ?? 0)) * (s.Timing.HoldFrames + s.Timing.SettleFrames + s.Timing.WarmFrames);
        Assert.All(all.Where(s => s.Name != "smoke"), s => Assert.True(Frames(smoke) < Frames(s), s.Name));
    }

    [Fact]
    public void ShippedSunTargetsAreReachableInDecemberAndFallBackToNoonExplicitly()
    {
        const double solsticeDeclination = -23.44;
        foreach (Scenario s in ScenarioLoader.LoadAll(ShippedJson).Where(s => s.Sun is not null))
        {
            SunTarget sun = s.Sun!;
            double peak = 90 - Math.Abs(sun.Latitude - solsticeDeclination);
            Assert.True(sun.ElevationDeg <= peak - 2, $"{s.Name}: {sun.ElevationDeg} deg vs a December peak of {peak:F1}");
            // 30..35 deg up to 30 N; further north the December peak forces less (Vandenberg 29, ondemand-europe 15).
            Assert.InRange(sun.ElevationDeg, sun.Latitude > 30 ? 15 : 30, 35);
            Assert.Equal(SunFallback.Noon, sun.IfUnreachable);
        }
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
        Assert.Equal(35, s.Sun.ElevationDeg);
        Assert.Equal(2.0, s.Sun.OvershootToleranceDeg);
    }

    [Fact]
    public void StarbaseDescentGoesFrom100KmTo50M()
    {
        Scenario s = ScenarioLoader.Find(ShippedJson, "starbase-descent");
        Assert.Equal(new double[] { 100000, 20000, 5000, 1500, 300, 50 }, s.Poses.Select(p => p.Altitude));
    }

    [Fact]
    public void StarbaseBuildingsHasObliquesAndAStreetLevelView()
    {
        Scenario s = ScenarioLoader.Find(ShippedJson, "starbase-buildings");
        Assert.Equal(4, s.Poses.Count);
        Assert.All(s.Poses.Take(3), p => Assert.InRange(p.Altitude, 150, 800));
        Assert.All(s.Poses.Take(3), p => Assert.InRange(p.Pitch, -45, -15));
        Assert.Equal(30, s.Poses[3].Altitude);
        Assert.All(s.Poses, p => Assert.Equal(AltitudeReference.Terrain, p.AltitudeReference));
        Assert.Equal(35, s.Sun!.ElevationDeg);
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
    [InlineData("""{ "scenarios": [ { "name": "s", "sun": { "elevationDeg": 35, "ifUnreachable": "never" }, "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] } ] }""", "ifUnreachable")]
    [InlineData("""{ "scenarios": [ { "name": "s", "sun": { "elevationDeg": 35, "overshootToleranceDeg": 30 }, "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] } ] }""", "overshootToleranceDeg")]
    [InlineData("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 0, "lon": 0, "alt": 1 } ] }, ] }""", "not valid JSON")]
    public void InvalidFilesFailWithThePath(string json, string expectedFragment)
    {
        var ex = Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(json));
        Assert.Contains(expectedFragment, ex.Message);
    }
}

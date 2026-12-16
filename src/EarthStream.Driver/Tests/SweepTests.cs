using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

public class SweepTests
{
    private static Scenario Load(string sweep) => ScenarioLoader.LoadAll($$"""
        { "scenarios": [ { "name": "s", "timing": { "bootFrames": 2, "holdFrames": 2, "settleFrames": 1 },
          "poses": [ { "name": "p", "lat": 10, "lon": 170, "alt": 1000, "altitudeReference": "datum", "sweep": {{sweep}} } ] } ] }
        """)[0];

    private static FakeGameHost Run(Scenario scenario, string? probe)
    {
        var host = new FakeGameHost();
        host.EarthStreamAnswers["probe:begin"] = new Queue<string>([probe != null ? "ok" : "hook not found"]);
        if (probe != null) host.EarthStreamAnswers["probe:end"] = new Queue<string>([probe]);
        var runner = new ScenarioRunner(scenario, host, @"D:\out", keepOpen: false);
        for (int i = 0; i < 5000 && !runner.IsDone; i++)
        {
            host.Step();
            runner.Tick();
        }
        Assert.True(runner.IsDone);
        return host;
    }

    [Fact]
    public void AltitudeIsGeometricAndLongitudeWraps()
    {
        Pose start = Load("""{ "seconds": 1 }""").Poses[0];
        Pose to = start with { Longitude = 190, Altitude = 100_000 };
        (Pose mid, double datum) = PoseMath.Along(start, 1000, to, 100_000, 0.5);
        Assert.Equal(-180, mid.Longitude, 9);
        Assert.Equal(10_000, datum, 6);
        (Pose end, _) = PoseMath.Along(start, 1000, to, 100_000, 2);
        Assert.Equal(-170, end.Longitude, 9);
    }

    [Fact]
    public void OrbitingCameraKeepsItsDistanceAndLooksAtThePoint()
    {
        const double r = 6_371_000;
        Pose point = Load("""{ "seconds": 1 }""").Poses[0] with { Latitude = 30, Longitude = -95, Pitch = -30, OrbitM = 1000 };
        foreach (double heading in new[] { 0.0, 90, 225, 700 })
        {
            (Pose at, double alt) = PoseMath.Orbit(point with { Heading = heading }, 50, r);
            double north = (30 - at.Latitude) * Math.PI / 180 * r, east = (-95 - at.Longitude) * Math.PI / 180 * r * Math.Cos(30 * Math.PI / 180);
            Assert.Equal(550, alt, 6);
            Assert.Equal(1000, Math.Sqrt(north * north + east * east + 500 * 500), 3);
            Assert.Equal(0, Math.IEEERemainder(Math.Atan2(east, north) * 180 / Math.PI - heading, 360), 6);
        }
    }

    [Fact]
    public void MapAndOrbitAreRead()
    {
        Pose p = ScenarioLoader.LoadAll("""{ "scenarios": [ { "name": "s", "poses": [ { "name": "p", "lat": 1, "lon": 2, "alt": 3, "map": true, "orbit": 4, "sweep": { "orbit": 8, "seconds": 1 } } ] } ] }""")[0].Poses[0];
        Assert.True(p.Map);
        Assert.Equal(4, p.OrbitM);
        Assert.Equal(8, p.Sweep!.To.OrbitM);
    }

    [Fact]
    public void SweepIsTimedAndMeasured()
    {
        FakeGameHost host = Run(Load("""{ "lon": 200, "seconds": 1, "budget": { "p50Ms": 1, "p99Ms": 2, "maxMs": 3 } }"""),
            """{ "frames": 60, "ownP50Ms": 0.5, "ownP99Ms": 1.5, "ownMaxMs": 2.5 }""");
        SweepReport sweep = host.Written!.Shots[0].Sweep!;
        Assert.Equal("ok", host.Written.Status);
        Assert.InRange(sweep.Frames, 58, 62);
        Assert.Equal(1000.0 / 60, sweep.FrameP50Ms, 3);
        Assert.Equal(0, sweep.Hitches);
        Assert.Empty(sweep.OverBudget!);
    }

    [Fact]
    public void OverBudgetFailsTheRun()
    {
        FakeGameHost host = Run(Load("""{ "seconds": 1, "budget": { "p50Ms": 1, "p99Ms": 2, "maxMs": 3 } }"""),
            """{ "frames": 60, "ownP50Ms": 0.5, "ownP99Ms": 4.5, "ownMaxMs": 5 }""");
        Assert.Equal("failed", host.Written!.Status);
        Assert.Equal(1, host.ExitCode);
        Assert.Contains("ownP99Ms 4.50 > 2", host.Written.Error);
    }

    [Fact]
    public void BudgetWithoutAMeasurementFails()
    {
        Assert.Equal("failed", Run(Load("""{ "seconds": 1, "budget": { "p50Ms": 1, "p99Ms": 2, "maxMs": 3 } }"""), null).Written!.Status);
        Assert.Equal("ok", Run(Load("""{ "seconds": 1 }"""), null).Written!.Status);
    }

    [Theory]
    [InlineData("""{ }""")]
    [InlineData("""{ "seconds": 0 }""")]
    [InlineData("""{ "seconds": 1, "lat": 91 }""")]
    [InlineData("""{ "seconds": 1, "budget": { "p50Ms": 2, "p99Ms": 1, "maxMs": 3 } }""")]
    public void BadSweepsAreRejected(string sweep) => Assert.Throws<ScenarioException>(() => Load(sweep));
}

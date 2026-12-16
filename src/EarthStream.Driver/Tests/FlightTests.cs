using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

/// <summary>The flight block (research 07 §7.2): loading, launching, tracking, in-flight and after-impact shots.</summary>
public class FlightTests
{
    private const string OutDir = @"D:\out\flight";

    private static readonly DriverTiming FastTiming = DriverTiming.Default with
    {
        BootFrames = 5,
        HoldFrames = 3,
        SettleFrames = 2,
        WarmFrames = 7,
        BootTimeoutSeconds = 2,
        StepTimeoutSeconds = 1,
        FileTimeoutSeconds = 1,
        WarpTimeoutSeconds = 1,
    };

    private static FlightSpec Spec(FlightCameraMode mode = FlightCameraMode.Pose, double timeout = 60, params FlightShot[] shots) => new(
        new FlightStart(25.99, -97.16, 40_000, 0, 0, 0),
        new FlightCamera(mode, mode == FlightCameraMode.Pose ? new Pose("observer", 26.2, -97.9, 25_000, 110, -15, AltitudeReference.Datum) : null),
        TrackHz: 2, EndAglBelowM: 3, EndOnVehicleLost: true, TimeoutSeconds: timeout, shots);

    private static Scenario Make(FlightSpec flight, int poses = 0) => new("flight", "", "Earth", null, null, false, FastTiming,
        Enumerable.Range(0, poses).Select(i => new Pose($"p{i}", 25.99, -97.16, 300, 0, -35, AltitudeReference.Terrain)).ToList(), flight);

    private static void Run(ScenarioRunner runner, FakeGameHost host, int maxFrames = 20000)
    {
        for (int i = 0; i < maxFrames && !runner.IsDone; i++)
        {
            host.Step();
            runner.Tick();
        }
        Assert.True(runner.IsDone, "runner did not finish");
    }

    [Fact]
    public void DropTracksTakesShotsAndEndsAtImpact()
    {
        var host = new FakeGameHost();
        FlightSpec spec = Spec(FlightCameraMode.Pose, 60,
            new FlightShot("agl-10km", 10_000, false, 0, 0, 0, null),
            new FlightShot("impact-first-frame", null, true, 120, 270, -35, 1),
            new FlightShot("impact-warm", null, true, 120, 270, -35, 120));
        var runner = new ScenarioRunner(Make(spec, poses: 1), host, OutDir, keepOpen: false);

        Run(runner, host);

        DriverResult r = host.Written!;
        Assert.Equal("ok", r.Status);
        Assert.Equal(4, r.ShotsPlanned);
        Assert.Equal(["p0", "agl-10km", "impact-first-frame", "impact-warm"], r.Shots.Select(s => s.Pose));
        Assert.Single(host.Launches);
        Assert.Equal("impact", r.Flight!.Outcome);
        Assert.Equal("agl", r.Flight.Impact!.How);
        Assert.Equal(25.99, r.Flight.Impact.Latitude, 6);
        Assert.True(r.Flight.Track.Count >= 20, $"track has {r.Flight.Track.Count} points");
        Assert.True(r.Flight.Track.Last().AglM < 200);
        // The in-flight shot came due below 10 km; warm frames per shot reach the command.
        Assert.True(r.Shots[1].RequestedAltitudeM < 10_000);
        Assert.Equal("screenshot 1 warm=1", host.Commands[2]);
        Assert.Equal("screenshot 1 warm=120", host.Commands[3]);
        // The observer pose is held every flight frame; the impact shots are placed at the impact point.
        Assert.True(host.Applies.Count(a => a.Pose == "observer") > 100);
        Assert.Contains(host.Applies, a => a.Pose == "impact-warm" && a.First);
        Assert.Equal(0, host.ExitCode);
    }

    [Fact]
    public void FollowCameraAndVehicleLossEndTheFlight()
    {
        var host = new FakeGameHost { LoseVehicleBelowAgl = 500 };
        var runner = new ScenarioRunner(Make(Spec(FlightCameraMode.Follow, 60,
            new FlightShot("after", null, true, 120, 0, -35, null))), host, OutDir, keepOpen: false);

        Run(runner, host);

        DriverResult r = host.Written!;
        Assert.Equal("ok", r.Status);
        Assert.Equal(1, host.Follows);
        Assert.Equal("vehicle-lost", r.Flight!.Impact!.How);
        Assert.DoesNotContain(host.Applies, a => a.Pose == "observer");
    }

    [Fact]
    public void RefusedLaunchAndTimeoutFail()
    {
        var refused = new FakeGameHost { RefuseLaunch = true };
        var r1 = new ScenarioRunner(Make(Spec()), refused, OutDir, keepOpen: false);
        Run(r1, refused);
        Assert.Equal("failed", refused.Written!.Status);
        Assert.Equal("launch-failed", refused.Written.Flight!.Outcome);
        Assert.Equal(1, refused.ExitCode);

        var slow = new FakeGameHost { FallSpeed = 1 };
        var r2 = new ScenarioRunner(Make(Spec(timeout: 2)), slow, OutDir, keepOpen: false);
        Run(r2, slow);
        Assert.Equal("failed", slow.Written!.Status);
        Assert.Equal("timeout", slow.Written.Flight!.Outcome);
        Assert.Contains("no impact", slow.Written.Error);
    }

    [Fact]
    public void ShotThatNeverComesDueIsNoted()
    {
        var host = new FakeGameHost { LoseVehicleBelowAgl = 20_000 };
        var runner = new ScenarioRunner(Make(Spec(FlightCameraMode.Pose, 60, new FlightShot("low", 1_000, false, 0, 0, 0, null))),
            host, OutDir, keepOpen: false);
        Run(runner, host);
        Assert.Equal("failed", host.Written!.Status); // one planned shot missing
        Assert.Contains(host.Written.Notes, n => n.Contains("'low'"));
    }

    [Fact]
    public void ShippedPrefetchDropAndControlFlyTheSameFlightFromFarAway()
    {
        string json = File.ReadAllText(ScenarioLoaderTests.RepoFile(Path.Combine("scripts", "scenarios.json")));
        Scenario gate = ScenarioLoader.Find(json, "prefetch-drop");
        Scenario control = ScenarioLoader.Find(json, "prefetch-drop-control");
        Assert.Equal(gate.Flight!.Start, control.Flight!.Start);
        Assert.Equal(gate.Flight.Camera.Pose, control.Flight.Camera.Pose);
        Assert.Equal(gate.Flight.Shots.Select(s => s.Name), control.Flight.Shots.Select(s => s.Name));
        // The observer is about 80 km from the site, so its own wanted level there stays well below L11.
        Pose observer = gate.Flight.Camera.Pose!;
        double km = 111.32 * Math.Cos(observer.Latitude * Math.PI / 180) * Math.Abs(observer.Longitude - gate.Flight.Start.Longitude);
        Assert.InRange(km, 70, 90);
        Assert.Equal(FlightCameraMode.Follow, ScenarioLoader.Find(json, "prefetch-entry-chase").Flight!.Camera.Mode);
    }

    [Fact]
    public void LoaderReadsAndValidatesTheFlightBlock()
    {
        const string ok = """
        { "defaults": {}, "scenarios": [ { "name": "drop", "poses": [],
          "sun": { "elevationDeg": 40 },
          "flight": { "start": { "lat": 25.99, "lon": -97.16, "altM": 40000 },
                      "attitude": "keep",
                      "camera": { "mode": "pose", "pose": { "lat": 26.2, "lon": -97.9, "alt": 25000, "heading": 110, "pitch": -15, "altitudeReference": "datum" } },
                      "trackHz": 2, "endWhen": { "aglBelowM": 3, "vehicleLost": true }, "timeoutSeconds": 420,
                      "shots": [ { "name": "agl-10km", "aglBelowM": 10000 },
                                 { "name": "impact-warm", "afterImpact": true, "relativePose": { "alt": 120, "heading": 270, "pitch": -35 }, "warmFrames": 120 } ] } } ] }
        """;
        Scenario s = ScenarioLoader.Find(ok, "drop");
        Assert.NotNull(s.Flight);
        Assert.Equal(40_000, s.Flight!.Start.AltitudeM);
        Assert.Equal(FlightCameraMode.Pose, s.Flight.Camera.Mode);
        Assert.Equal("observer", s.Flight.Camera.Pose!.Name);
        Assert.Equal(AltitudeReference.Datum, s.Flight.Camera.Pose.AltitudeReference);
        Assert.Equal(2, s.Flight.Shots.Count);
        Assert.Equal(120, s.Flight.Shots[1].WarmFrames);
        Assert.Equal(25.99, s.Sun!.Latitude);

        string Bad(string flight) => $$"""{ "defaults": {}, "scenarios": [ { "name": "x", "poses": [], "flight": {{flight}} } ] }""";
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Bad("""{ "camera": { "mode": "follow" } }""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Bad("""{ "start": { "lat": 1, "lon": 2, "altM": 4 } }""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Bad("""{ "start": { "lat": 1, "lon": 2, "altM": 5000 }, "shots": [ { "name": "a", "aglBelowM": 5, "afterImpact": true, "relativePose": {} } ] }""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Bad("""{ "start": { "lat": 1, "lon": 2, "altM": 5000 }, "camera": { "mode": "pose" } }""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll("""{ "defaults": {}, "scenarios": [ { "name": "x", "poses": [] } ] }"""));
    }
}

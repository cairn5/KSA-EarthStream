using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

public class ScenarioRunnerTests
{
    private const string OutDir = @"D:\out\run";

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

    private static Scenario MakeScenario(SunTarget? sun = null, string? save = null, bool moveVehicle = false, int poses = 2)
        => new(
            "test",
            "",
            "Earth",
            save,
            sun,
            moveVehicle,
            FastTiming,
            Enumerable.Range(0, poses)
                .Select(i => new Pose($"p{i}", 25.9967, -97.1544, 300 * (i + 1), 270, -35, AltitudeReference.Terrain))
                .ToList());

    private static void Run(ScenarioRunner runner, FakeGameHost host, int maxFrames = 5000)
    {
        for (int i = 0; i < maxFrames && !runner.IsDone; i++)
        {
            host.Step();
            runner.Tick();
        }
        Assert.True(runner.IsDone, "runner did not finish");
    }

    [Fact]
    public void HappyPathTakesEveryShotAndExits()
    {
        var host = new FakeGameHost();
        var runner = new ScenarioRunner(MakeScenario(), host, OutDir, keepOpen: false);

        Run(runner, host);

        Assert.Equal("ok", host.Written!.Status);
        Assert.Equal(0, host.ExitCode);
        Assert.Equal(
            [(@"C:\shots\ksa_001.png", Path.Combine(OutDir, "01-p0.png")), (@"C:\shots\ksa_002.png", Path.Combine(OutDir, "02-p1.png"))],
            host.Moves);
        Assert.DoesNotContain(host.Moves, m => m.From.EndsWith("old.png"));
        Assert.All(host.Written.Shots, s => Assert.True(s.Ok));
        Assert.Equal(["screenshot 1 warm=7", "screenshot 1 warm=7"], host.Commands);
        Assert.Empty(host.Warps);
    }

    [Fact]
    public void EachPoseIsSwitchedToFreeCameraOnceThenHeld()
    {
        var host = new FakeGameHost();
        Run(new ScenarioRunner(MakeScenario(), host, OutDir, keepOpen: false), host);

        foreach (string pose in new[] { "p0", "p1" })
        {
            var applies = host.Applies.Where(a => a.Pose == pose).ToList();
            Assert.Equal(FastTiming.HoldFrames, applies.Count);
            Assert.True(applies[0].First);
            Assert.All(applies.Skip(1), a => Assert.False(a.First));
        }
        Assert.All(host.Applies, a => Assert.False(a.MoveVehicle));
    }

    [Fact]
    public void MoveVehicleOnlyOnTheFirstApplyOfAPose()
    {
        var host = new FakeGameHost();
        Run(new ScenarioRunner(MakeScenario(moveVehicle: true, poses: 1), host, OutDir, keepOpen: false), host);

        Assert.Single(host.Applies, a => a.MoveVehicle);
        Assert.True(host.Applies[0].MoveVehicle);
    }

    [Fact]
    public void TerrainAltitudeIsResolvedIntoTheShotRecord()
    {
        var host = new FakeGameHost();
        Run(new ScenarioRunner(MakeScenario(poses: 1), host, OutDir, keepOpen: false), host);

        ShotRecord shot = Assert.Single(host.Written!.Shots);
        Assert.Equal(300 + 65, shot.DatumAltitudeM, 9);
        Assert.Equal("terrain", shot.AltitudeReference);
    }

    [Fact]
    public void SunWarpReachesTheTargetBeforeTheFirstPose()
    {
        var host = new FakeGameHost { StartHourAngleDeg = -150 };
        var sun = new SunTarget(45, SunPhase.Morning, 25.9967, -97.1544, 0.5, 86400, 3);
        var runner = new ScenarioRunner(MakeScenario(sun), host, OutDir, keepOpen: false);

        Run(runner, host);

        Assert.Equal("ok", host.Written!.Status);
        Assert.NotEmpty(host.Warps);
        Assert.InRange(host.Written.SunElevationAfterWarpDeg!.Value, 44.5, 45.5);
        Assert.InRange(host.Written.Shots[0].SunElevationDeg!.Value, 44.0, 46.0);
    }

    [Fact]
    public void UnreachableSunFallsBackToNoonWithANote()
    {
        // Declination 10 at 26 N peaks at 74 deg; ask for 89 and get local noon instead.
        var host = new FakeGameHost { StartHourAngleDeg = -150 };
        var sun = new SunTarget(89, SunPhase.Morning, 25.9967, -97.1544, 0.5, 86400, 3);
        Run(new ScenarioRunner(MakeScenario(sun), host, OutDir, keepOpen: false), host);

        Assert.Equal("ok", host.Written!.Status);
        Assert.NotEmpty(host.Warps);
        Assert.Contains(host.Written.Notes, n => n.Contains("local noon"));
        Assert.InRange(host.Written.SunElevationAfterWarpDeg!.Value, 73.5, 74.1);
    }

    [Fact]
    public void GameThatNeverLoadsFailsAndStillExits()
    {
        var host = new FakeGameHost { NeverReady = true };
        Run(new ScenarioRunner(MakeScenario(), host, OutDir, keepOpen: false), host);

        Assert.Equal("failed", host.Written!.Status);
        Assert.Contains("not ready", host.Written.Error);
        Assert.Equal(1, host.ExitCode);
        Assert.Empty(host.Applies);
    }

    [Fact]
    public void RejectedScreenshotFailsThatShotButTheRunContinues()
    {
        var host = new FakeGameHost { RejectScreenshots = true };
        Run(new ScenarioRunner(MakeScenario(), host, OutDir, keepOpen: false), host);

        Assert.Equal("failed", host.Written!.Status);
        Assert.Equal(2, host.Written.Shots.Count);
        Assert.All(host.Written.Shots, s => Assert.Contains("rejected", s.Error));
        Assert.Equal(6, host.Commands.Count); // three attempts per pose
        Assert.Equal(1, host.ExitCode);
    }

    [Fact]
    public void MissingScreenshotFileTimesOut()
    {
        var host = new FakeGameHost { NeverSaveFiles = true };
        Run(new ScenarioRunner(MakeScenario(poses: 1), host, OutDir, keepOpen: false), host);

        ShotRecord shot = Assert.Single(host.Written!.Shots);
        Assert.False(shot.Ok);
        Assert.Contains("no new screenshot file", shot.Error);
    }

    [Fact]
    public void SaveIsLoadedBeforeThePoses()
    {
        var host = new FakeGameHost();
        Run(new ScenarioRunner(MakeScenario(save: "Starbase test"), host, OutDir, keepOpen: false), host);

        Assert.Equal(["Starbase test"], host.Saves);
        Assert.Equal("ok", host.Written!.Status);
    }

    [Fact]
    public void KeepOpenWritesTheResultButDoesNotExit()
    {
        var host = new FakeGameHost();
        Run(new ScenarioRunner(MakeScenario(poses: 1), host, OutDir, keepOpen: true), host);

        Assert.Equal("ok", host.Written!.Status);
        Assert.Null(host.ExitCode);
    }

    [Fact]
    public void AbortFinishesOnceAsFailed()
    {
        var host = new FakeGameHost();
        var runner = new ScenarioRunner(MakeScenario(), host, OutDir, keepOpen: false);
        host.Step();
        runner.Tick();

        runner.Abort("boom");
        runner.Abort("again");

        Assert.True(runner.IsDone);
        Assert.Equal("failed", host.Written!.Status);
        Assert.Equal("boom", host.Written.Error);
    }

    [Fact]
    public void ResultSerialisesWithCamelCaseAndNaN()
    {
        var result = new DriverResult { Scenario = "s", Status = "ok" };
        result.Shots.Add(new ShotRecord { Pose = "p", Index = 0, CameraOffsetM = double.NaN });

        string json = result.ToJson();

        Assert.Contains("\"status\": \"ok\"", json);
        Assert.Contains("\"cameraOffsetM\": \"NaN\"", json);
    }
}

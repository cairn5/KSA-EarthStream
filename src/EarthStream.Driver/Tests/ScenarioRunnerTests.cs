using System.Text.Json;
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
    public void OnDemandCommandRunsAtThePoseAndTheShotWaitsForIdle()
    {
        var host = new FakeGameHost();
        host.EarthStreamAnswers["idle"] = new Queue<string>(["false", "false", "true"]);
        var poses = new List<Pose>
        {
            new("del", 25.9967, -97.1544, 5000, 0, -90, AltitudeReference.Terrain, "delete:all"),
            new("wait", 25.9967, -97.1544, 5000, 0, -90, AltitudeReference.Terrain, null, 600),
        };
        var scenario = MakeScenario() with { Poses = poses, LogOnDemand = true };
        Run(new ScenarioRunner(scenario, host, OutDir, keepOpen: false), host);

        Assert.Equal("ok", host.Written!.Status);
        Assert.Equal("delete:all", host.EarthStreamCommands[0]);
        Assert.Equal("delete:all -> started", host.Written.Shots[0].EarthStreamCommand);
        Assert.Null(host.Written.Shots[0].OnDemandIdle);          // no wait asked
        Assert.True(host.Written.Shots[1].OnDemandIdle);
        Assert.True(host.EarthStreamCommands.Count(c => c == "idle") >= 5); // two busy answers, then three idle in a row
        Assert.All(host.Written.Shots, s => Assert.Equal("on-demand on (fake)", s.OnDemandStatus));
    }

    [Fact]
    public void OnDemandWaitGivesUpAfterItsTimeAndStillShoots()
    {
        var host = new FakeGameHost();
        host.EarthStreamAnswers["idle"] = new Queue<string>(["false"]);
        var poses = new List<Pose> { new("wait", 25.9967, -97.1544, 5000, 0, -90, AltitudeReference.Terrain, null, 0.5) };
        Run(new ScenarioRunner(MakeScenario() with { Poses = poses }, host, OutDir, keepOpen: false), host, 20000);

        Assert.Equal("ok", host.Written!.Status);
        Assert.False(host.Written.Shots[0].OnDemandIdle);
        Assert.Contains(host.Messages, m => m.Contains("still busy"));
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

        SunReport report = host.Written.Sun!;
        Assert.Equal("fallback-noon", report.Outcome);
        Assert.Equal("local noon", report.Fallback);
        Assert.InRange(report.DayMaxDeg!.Value, 73.9, 74.1);
        Assert.InRange(report.AchievedDeg!.Value, 73.5, 74.1);
        Assert.Contains(host.Written.Notes, n => n.StartsWith("sun: target 89.0") && n.Contains("fallback local noon"));
    }

    [Fact]
    public void SunReportRecordsTheMeasuredElevation()
    {
        var host = new FakeGameHost { StartHourAngleDeg = -150 };
        var sun = new SunTarget(35, SunPhase.Morning, 25.9967, -97.1544, 0.5, 86400, 3);
        Run(new ScenarioRunner(MakeScenario(sun, poses: 1), host, OutDir, keepOpen: false), host);

        SunReport report = host.Written!.Sun!;
        Assert.Equal("reached", report.Outcome);
        Assert.Equal(35, report.TargetDeg);
        Assert.Equal("morning", report.Phase);
        Assert.Equal("noon", report.IfUnreachable);
        Assert.InRange(report.AchievedDeg!.Value, 34.5, 35.5);
        Assert.InRange(report.ErrorDeg!.Value, -0.5, 0.5);
        Assert.True(report.StartDeg < 0); // it started before sunrise
        Assert.True(report.HourAngleDeg < 0);
        Assert.Null(report.Fallback);
        Assert.Equal(host.Warps.Count, report.Warps);
        Assert.Contains(host.Written.Notes, n => n.StartsWith("sun: target 35.0 deg morning") && n.Contains("outcome reached"));
    }

    [Fact]
    public void WarpThatStopsALittleLateIsAcceptedAsOvershoot()
    {
        // Five minutes late is about 1.2 deg of elevation: beyond the 0.5 deg tolerance, inside the 2 deg overshoot limit.
        var host = new FakeGameHost { StartHourAngleDeg = -150, WarpOvershootSeconds = 300 };
        var sun = new SunTarget(45, SunPhase.Morning, 25.9967, -97.1544, 0.5, 86400, 3);
        Run(new ScenarioRunner(MakeScenario(sun, poses: 1), host, OutDir, keepOpen: false), host);

        SunReport report = host.Written!.Sun!;
        Assert.Equal("overshoot-accepted", report.Outcome);
        Assert.Single(host.Warps);
        Assert.InRange(report.ErrorDeg!.Value, 0.5, 2.0);
        Assert.Equal("ok", host.Written.Status);
    }

    [Fact]
    public void WarpThatAlwaysStopsLateEndsAsNotConvergedWithTheMeasuredElevation()
    {
        // Thirty minutes late is about 7 deg too high: re-warp a day, land late again, give up after 3.
        var host = new FakeGameHost { StartHourAngleDeg = -150, WarpOvershootSeconds = 1800 };
        var sun = new SunTarget(45, SunPhase.Morning, 25.9967, -97.1544, 0.5, 86400, 3);
        Run(new ScenarioRunner(MakeScenario(sun, poses: 1), host, OutDir, keepOpen: false), host);

        SunReport report = host.Written!.Sun!;
        Assert.Equal("not-converged", report.Outcome);
        Assert.Equal(3, host.Warps.Count);
        Assert.True(report.AchievedDeg > 49);
        Assert.Contains(host.Written.Notes, n => n.Contains("did not converge"));
        Assert.Contains(host.Written.Notes, n => n.Contains("outcome not-converged"));
        Assert.InRange(host.Written.Shots[0].SunElevationDeg!.Value, 49, 60);
    }

    [Fact]
    public void KeepTimeSkipsTheWarpAndSaysSo()
    {
        var host = new FakeGameHost { StartHourAngleDeg = -150 };
        var sun = new SunTarget(89, SunPhase.Morning, 25.9967, -97.1544, 0.5, 86400, 3, IfUnreachable: SunFallback.Keep);
        Run(new ScenarioRunner(MakeScenario(sun, poses: 1), host, OutDir, keepOpen: false), host);

        Assert.Empty(host.Warps);
        Assert.Equal("kept-time", host.Written!.Sun!.Outcome);
        Assert.Equal("ok", host.Written.Status);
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
    public void ResultIsRewrittenAfterEveryShotSoATimeoutKeepsThePartialData()
    {
        var host = new FakeGameHost();
        Run(new ScenarioRunner(MakeScenario(poses: 3), host, OutDir, keepOpen: false), host);

        // For each shot there is a write, made while the run was still going, that already has it.
        for (int shot = 0; shot < 3; shot++)
        {
            int count = shot + 1;
            Assert.Contains(host.Writes, json =>
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                JsonElement shots = root.GetProperty("shots");
                return root.GetProperty("status").GetString() == "running"
                    && shots.GetArrayLength() == count
                    && shots[count - 1].GetProperty("ok").GetBoolean()
                    && root.GetProperty("shotsPlanned").GetInt32() == 3;
            });
        }

        using JsonDocument last = JsonDocument.Parse(host.Writes[^1]);
        Assert.Equal("ok", last.RootElement.GetProperty("status").GetString());
        Assert.Equal("done", last.RootElement.GetProperty("step").GetString());
    }

    [Fact]
    public void FirstWriteHappensBeforeTheGameIsReady()
    {
        var host = new FakeGameHost { NeverReady = true };
        _ = new ScenarioRunner(MakeScenario(), host, OutDir, keepOpen: false);

        string json = Assert.Single(host.Writes);
        Assert.Contains("\"step\": \"wait for game\"", json);
        Assert.Contains("\"status\": \"running\"", json);
    }

    [Fact]
    public void EveryStepIsLoggedInOrder()
    {
        var host = new FakeGameHost();
        Run(new ScenarioRunner(MakeScenario(poses: 1), host, OutDir, keepOpen: false), host);

        string[] expected =
        [
            "step: wait for game",
            "in flight:",
            "step: sun: measure",
            "step: pose 1/1 'p0': place camera",
            "step: pose 1/1 'p0': settle",
            "step: pose 1/1 'p0': request screenshot",
            "step: pose 1/1 'p0': capture",
            "step: pose 1/1 'p0': wait for file",
            "shot 1/1 saved",
            "finished: ok",
        ];
        int at = 0;
        foreach (string fragment in expected)
        {
            int found = host.Messages.FindIndex(at, m => m.Contains(fragment));
            Assert.True(found >= 0, $"'{fragment}' missing after message {at}: {string.Join(" | ", host.Messages)}");
            at = found + 1;
        }
    }

    [Fact]
    public void AStuckStepLogsHeartbeatsWithTheGameStateAndNamesTheStepOnFailure()
    {
        var host = new FakeGameHost { NeverReady = true };
        var scenario = MakeScenario() with { Timing = FastTiming with { BootTimeoutSeconds = 35 } };
        Run(new ScenarioRunner(scenario, host, OutDir, keepOpen: false), host, maxFrames: 5000);

        var beats = host.Messages.Where(m => m.Contains("still in 'wait for game'")).ToList();
        Assert.InRange(beats.Count, 3, 4);
        Assert.All(beats, b => Assert.Contains("game: fake frame=", b));
        Assert.Equal("done (failed in 'wait for game')", host.Written!.Step);
        Assert.NotNull(host.Written.GameState);
        Assert.True(host.Writes.Count >= beats.Count + 2);
    }

    [Fact]
    public void PausedGameIsNotedButTheRunGoesOn()
    {
        var host = new FakeGameHost { Paused = true };
        Run(new ScenarioRunner(MakeScenario(poses: 1), host, OutDir, keepOpen: false), host);

        Assert.Contains(host.Written!.Notes, n => n.Contains("did not advance"));
        Assert.Equal("ok", host.Written.Status);
    }

    [Fact]
    public void AbortOnUnloadWritesAFailedResultWithoutAskingToExit()
    {
        var host = new FakeGameHost();
        var runner = new ScenarioRunner(MakeScenario(), host, OutDir, keepOpen: false);
        for (int i = 0; i < 12; i++) // ready at frame 10, so still waiting for the game
        {
            host.Step();
            runner.Tick();
        }

        runner.Abort("the game unloaded", requestExit: false);

        Assert.Equal("failed", host.Written!.Status);
        Assert.Null(host.ExitCode);
        Assert.Equal("done (failed in 'wait for game')", host.Written.Step);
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

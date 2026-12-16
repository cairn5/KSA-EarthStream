using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

/// <summary>The flight's own vehicle: spawn in an empty sandbox, candidate fallback, the launch check and the predictor digest.</summary>
public class SpawnTests
{
    private const string OutDir = @"D:\out\spawn";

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

    private static Scenario Make(VehicleSpawn? spawn, params FlightShot[] shots) => new("drop", "", "Earth", null, null, false, FastTiming, [],
        new FlightSpec(new FlightStart(25.9967, -97.1574, 40_000, 0, 0, 0),
            new FlightCamera(FlightCameraMode.Pose, new Pose("observer", 25.9967, -97.9544, 25_000, 90, -15, AltitudeReference.Datum)),
            TrackHz: 2, EndAglBelowM: 3, EndOnVehicleLost: true, TimeoutSeconds: 60,
            shots.Length > 0 ? shots : [new FlightShot("impact-warm", null, true, 120, 270, -35, 3)], spawn));

    private static DriverResult Run(Scenario scenario, FakeGameHost host)
    {
        var runner = new ScenarioRunner(scenario, host, OutDir, keepOpen: false);
        for (int i = 0; i < 40_000 && !runner.IsDone; i++)
        {
            host.Step();
            runner.Tick();
        }
        Assert.True(runner.IsDone, "runner did not finish");
        return host.Written!;
    }

    [Fact]
    public void EmptySandboxSpawnsTheCapsuleThenLaunchesAndLands()
    {
        var host = new FakeGameHost { ControlledVehicleId = null };
        DriverResult r = Run(Make(null), host);

        Assert.Equal("ok", r.Status);
        Assert.Equal([new SpawnCandidate("Gemini7", SpawnTrim.Capsule)], host.Spawns);
        SpawnReport spawn = r.Flight!.Spawn!;
        Assert.Equal("ifNone", spawn.Policy);
        Assert.Null(spawn.ExistingVehicle);
        Assert.Equal(SpawnMath.VehicleIdBase, spawn.Vehicle);
        Assert.Equal("controlled", Assert.Single(spawn.Attempts).Outcome);
        Assert.Equal(SpawnMath.VehicleIdBase, r.Flight.VehicleId);
        Assert.Equal("ok", r.Flight.Launch!.Outcome);
        Assert.Equal(1, r.Flight.Launch.Attempts);
        Assert.Equal("impact", r.Flight.Outcome);
        Assert.Single(host.Launches);
        // Every step is in the log: the spawn request, control, the teleport check.
        Assert.Contains(r.Log, l => l.Contains("spawn 1/3 'Gemini7:capsule' queued as 'EarthStreamDrop'"));
        Assert.Contains(r.Log, l => l.Contains("exists and is controlled after"));
        Assert.Contains(r.Log, l => l.Contains("frame(s) after teleport 1"));
    }

    [Fact]
    public void ExistingVehicleIsFlownWithoutSpawning()
    {
        var host = new FakeGameHost();
        DriverResult r = Run(Make(null), host);
        Assert.Equal("ok", r.Status);
        Assert.Empty(host.Spawns);
        Assert.Equal("fake-vehicle", r.Flight!.Spawn!.ExistingVehicle);
        Assert.Equal("fake-vehicle", r.Flight.VehicleId);
    }

    [Fact]
    public void AlwaysSpawnsEvenWithAVehicle()
    {
        var host = new FakeGameHost();
        DriverResult r = Run(Make(VehicleSpawn.Default with { When = SpawnWhen.Always }), host);
        Assert.Equal("ok", r.Status);
        Assert.Single(host.Spawns);
        Assert.Equal(SpawnMath.VehicleIdBase, r.Flight!.VehicleId);
    }

    [Fact]
    public void RefusedAndVanishedCandidatesFallThroughToTheNext()
    {
        var host = new FakeGameHost { ControlledVehicleId = null };
        host.NeverAppear.Add("Gemini7");
        DriverResult r = Run(Make(VehicleSpawn.Default with { TimeoutSeconds = 0.5 }), host);

        Assert.Equal("ok", r.Status);
        Assert.Equal(["Gemini7:capsule", "Gemini7", "Rocket"], host.Spawns.Select(c => c.ToString()));
        Assert.Equal(["timeout", "timeout", "controlled"], r.Flight!.Spawn!.Attempts.Select(a => a.Outcome));
        Assert.Equal("Rocket", r.Flight.Spawn.Attempts[2].Candidate);

        var refusing = new FakeGameHost { ControlledVehicleId = null };
        refusing.RefuseSaves.Add("Gemini7");
        DriverResult r2 = Run(Make(null), refusing);
        Assert.Equal("ok", r2.Status);
        Assert.Equal(["refused", "refused", "controlled"], r2.Flight!.Spawn!.Attempts.Select(a => a.Outcome));
    }

    [Fact]
    public void NoBuildableVehicleFailsWithEveryAttemptListed()
    {
        var host = new FakeGameHost { ControlledVehicleId = null };
        host.RefuseSaves.UnionWith(["Gemini7", "Rocket"]);
        DriverResult r = Run(Make(null), host);
        Assert.Equal("failed", r.Status);
        Assert.Equal("spawn-failed", r.Flight!.Outcome);
        Assert.Contains("Gemini7:capsule: refused", r.Error);
        Assert.Contains("Rocket: refused", r.Error);
        Assert.StartsWith("done (failed in 'flight: spawn 3/3", r.Step);
        Assert.Equal(1, host.ExitCode);
        Assert.Empty(host.Launches);
    }

    [Fact]
    public void NeverSpawnWithoutAVehicleFails()
    {
        var host = new FakeGameHost { ControlledVehicleId = null };
        DriverResult r = Run(Make(VehicleSpawn.Default with { When = SpawnWhen.Never }), host);
        Assert.Equal("failed", r.Status);
        Assert.Equal("launch-failed", r.Flight!.Outcome);
        Assert.Contains("no controlled vehicle", r.Error);
        Assert.Empty(host.Spawns);
    }

    [Fact]
    public void TeleportThatDoesNotTakeIsQueuedAgain()
    {
        var host = new FakeGameHost { IgnoreTeleports = 1 };
        DriverResult r = Run(Make(null), host);
        Assert.Equal("ok", r.Status);
        Assert.Equal(2, host.Launches.Count);
        Assert.Equal("ok", r.Flight!.Launch!.Outcome);
        Assert.Equal(2, r.Flight.Launch.Attempts);
        Assert.Contains(r.Log, l => l.Contains("the teleport did not take"));

        var stuck = new FakeGameHost { IgnoreTeleports = 10 };
        DriverResult r2 = Run(Make(null), stuck);
        Assert.Equal(3, stuck.Launches.Count);
        Assert.Equal("off-target", r2.Flight!.Launch!.Outcome);
        Assert.Contains(r2.Notes, n => n.Contains("from the requested start altitude"));
    }

    [Fact]
    public void LossHighAboveTheGroundIsNoted()
    {
        var host = new FakeGameHost { LoseVehicleBelowAgl = 20_000 };
        DriverResult r = Run(Make(null), host);
        Assert.Equal("vehicle-lost", r.Flight!.Impact!.How);
        Assert.True(r.Flight.Impact.LastAglM > 1000);
        Assert.Contains(r.Notes, n => n.Contains("was lost") && n.Contains("above the ground"));
    }

    [Fact]
    public void PredictorTelemetryIsDigestedIntoTheLogAndResult()
    {
        var host = new FakeGameHost { FallSpeed = 1000, PredictorStatus = "predicting" };
        host.PendingTelemetry.AddRange(
        [
            """{"event":"session","wall":"2026-12-13T08:31:00Z"}""",
            """{"event":"snap","sim":1.0,"wall":2.0,"vehicle":"fake-vehicle","pos":[1,2,3],"vel":[0,0,0],"mass":3500,"accel":[0,0,0],"q":0,"verdict":"LowQ","cda":3.1,"cla":0,"bank":0,"measured":false,"sim_speed":1}""",
            """{"event":"snap","sim":1.5,"wall":2.5,"vehicle":"fake-vehicle","mass":3500,"q":900,"verdict":"Accepted","cda":2.9,"measured":true,"sim_speed":1}""",
            """{"event":"plan","sim":1.5,"ref":1.5,"seq":1,"outcome":"impact","impact_lat":25.9967,"impact_lon":-97.1580,"impact_time":140.0,"ellipse_a":900,"ellipse_b":300,"low_conf":true,"pages":220,"landing_pages":40,"landing_resident":10,"compute_ms":4.2,"build_ms":1.0,"cda":2.9,"lift_to_drag":0,"measured":true,"accepted":1,"verdict":"Accepted","alt":39990,"speed":5}""",
            """{"event":"frame","sim":1.5,"wall":2.5,"wanted":700,"over_capacity":0,"deferred":3,"outstanding":12,"prefetch_outstanding":8,"camera_budget":600,"floor":32,"tick_ms":0.8,"nadir_level":10,"face":4}""",
            """{"event":"res","sim":1.6,"wall":2.6,"face":4,"level":14,"x":1,"y":2,"ev":"up","planned":true}""",
            "not json",
        ]);
        DriverResult r = Run(Make(null), host);

        Assert.Equal("ok", r.Status);
        Assert.Contains(r.Log, l => l.Contains("predictor: first plan: #1 impact"));
        Assert.Contains(r.Log, l => l.Contains("accelerometer verdict LowQ -> Accepted"));
        Assert.Contains(r.Log, l => l.Contains("unreadable line"));
        Assert.Contains(r.Log, l => l.Contains("predictor status: predicting"));
        Assert.Contains(r.Log, l => l.Contains("telemetry: 2 snap, 1 plan, 1 frame, res up 1 (1 planned) / ev 0"));
        PredictorReport p = r.Flight!.Predictor!;
        Assert.Equal(7, p.TelemetryLines);
        Assert.Equal(2, p.Counts["snap"]);
        Assert.NotNull(p.LastPlanErrorKm);
        // The fake lands at the start point, 0.0006 deg of longitude from the plan: about 60 m.
        Assert.InRange(p.LastPlanErrorKm!.Value, 0.03, 0.09);
    }

    [Fact]
    public void FlightStatusIsLoggedPeriodically()
    {
        var host = new FakeGameHost { FallSpeed = 1000 };
        DriverResult r = Run(Make(null), host);
        // 40 s of fall at 60 frames per wall second: a status line about every 5 s, with the predictor digest under it.
        int status = r.Log.Count(l => l.Contains("flight: +") && l.Contains("AGL"));
        Assert.InRange(status, 7, 10);
        Assert.Contains(r.Log, l => l.Contains("no telemetry lines yet"));
        Assert.Contains(r.Notes, n => n.Contains("no predictor telemetry was read"));
    }
}

public class SpawnMathTests
{
    [Fact]
    public void CandidatesParse()
    {
        Assert.Equal(new SpawnCandidate("Gemini7", SpawnTrim.Capsule), SpawnMath.ParseCandidate("Gemini7:capsule", "p"));
        Assert.Equal(new SpawnCandidate("Rocket", SpawnTrim.Full), SpawnMath.ParseCandidate("Rocket", "p"));
        Assert.Equal(new SpawnCandidate("Rocket", SpawnTrim.Full), SpawnMath.ParseCandidate("Rocket:FULL", "p"));
        Assert.Equal("Gemini7:capsule", new SpawnCandidate("Gemini7", SpawnTrim.Capsule).ToString());
        Assert.Throws<ScenarioException>(() => SpawnMath.ParseCandidate("Gemini7:wings", "p"));
        Assert.Throws<ScenarioException>(() => SpawnMath.ParseCandidate("..\\x", "p"));
        Assert.Throws<ScenarioException>(() => SpawnMath.ParseCandidate(":capsule", "p"));
    }

    [Fact]
    public void CapsuleTrimKeepsTheSmallAttachmentsOfTheStockGemini7()
    {
        // Root children of the stock Gemini7: IVA (1 part), service module + launcher (157), nose tank + chute + port (3).
        Assert.Equal([true, false, true], SpawnMath.KeepForCapsule([1, 157, 3]));
        Assert.Equal([true], SpawnMath.KeepForCapsule([SpawnMath.MaxCapsuleChildParts]));
    }

    [Fact]
    public void IdsAreUniqueAndToleranceScales()
    {
        Assert.Equal("EarthStreamDrop", SpawnMath.UniqueId(_ => false));
        var taken = new HashSet<string> { "EarthStreamDrop", "EarthStreamDrop_1" };
        Assert.Equal("EarthStreamDrop_2", SpawnMath.UniqueId(taken.Contains));
        Assert.Equal(2000, SpawnMath.LaunchToleranceM(40_000));
        Assert.Equal(1000, SpawnMath.LaunchToleranceM(5_000));
        Assert.Equal(111.19, SpawnMath.GreatCircleKm(0, 0, 1, 0), 2);
        Assert.True(double.IsNaN(SpawnMath.GreatCircleKm(double.NaN, 0, 1, 0)));
    }

    [Fact]
    public void LoaderReadsTheSpawnBlock()
    {
        static string Doc(string spawn) => $$"""
            { "defaults": {}, "scenarios": [ { "name": "drop", "poses": [],
              "flight": { "start": { "lat": 25.99, "lon": -97.16, "altM": 40000 }{{spawn}} } } ] }
            """;
        Assert.Equal(VehicleSpawn.Default, ScenarioLoader.Find(Doc(""), "drop").Flight!.Spawn);

        VehicleSpawn s = ScenarioLoader.Find(Doc(""", "spawn": { "when": "always", "vehicles": ["Rocket", "Gemini7:capsule"], "timeoutSeconds": 45 }"""), "drop").Flight!.Spawn!;
        Assert.Equal(SpawnWhen.Always, s.When);
        Assert.Equal([new SpawnCandidate("Rocket", SpawnTrim.Full), new SpawnCandidate("Gemini7", SpawnTrim.Capsule)], s.Vehicles);
        Assert.Equal(45, s.TimeoutSeconds);

        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Doc(""", "spawn": { "when": "sometimes" }""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Doc(""", "spawn": { "vehicles": [] }""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Doc(""", "spawn": { "vehicles": ["Gemini7:wings"] }""")));
        Assert.Throws<ScenarioException>(() => ScenarioLoader.LoadAll(Doc(""", "spawn": { "timeoutSeconds": 0 }""")));
    }

    [Fact]
    public void ShippedFlightScenariosSpawnTheCapsuleInAnEmptySandbox()
    {
        string json = File.ReadAllText(ScenarioLoaderTests.RepoFile(Path.Combine("scripts", "scenarios.json")));
        foreach (string name in new[] { "prefetch-drop", "prefetch-drop-control", "prefetch-entry-chase" })
        {
            VehicleSpawn spawn = ScenarioLoader.Find(json, name).Flight!.Spawn!;
            Assert.Equal(SpawnWhen.Always, spawn.When);
            Assert.Equal(new SpawnCandidate("Gemini7", SpawnTrim.Capsule), spawn.Vehicles[0]);
            Assert.True(spawn.Vehicles.Count >= 2, $"{name} needs a fallback vehicle");
        }
    }
}

public class PredictorDigestTests
{
    [Fact]
    public void KeepsTheLatestRecordsAndLogsOnlyChanges()
    {
        var d = new PredictorDigest();
        List<string> first = d.Add(
        [
            """{"event":"snap","sim":1,"vehicle":"v","mass":100,"q":0,"verdict":"LowQ","cda":1,"measured":false,"sim_speed":1}""",
            """{"event":"snap","sim":2,"vehicle":"v","mass":100,"q":0,"verdict":"LowQ","cda":1,"measured":false,"sim_speed":1}""",
            """{"event":"plan","sim":2,"seq":1,"outcome":"impact","impact_lat":10,"impact_lon":20,"impact_time":50,"ellipse_a":null}""",
            """{"event":"plan","sim":3,"seq":2,"outcome":"impact","impact_lat":10.001,"impact_lon":20,"impact_time":50}""",
            """{"event":"plan","sim":4,"seq":3,"outcome":"orbit","impact_lat":null,"impact_lon":null,"impact_time":null}""",
            """{"event":"impact","how":"contact","sim":50,"lat":10,"lon":20,"plan_error_m":12,"coverage":{"L11":[3,4]}}""",
        ]);
        Assert.Equal(4, first.Count); // first snap, first plan, outcome change, impact
        Assert.Contains(first, l => l.StartsWith("predictor: plan outcome impact -> orbit"));
        Assert.Contains(first, l => l.Contains("\"coverage\""));
        Assert.Equal(3, d.LastPlan!.Seq);
        Assert.Equal(1, d.FirstPlan!.Seq);
        Assert.True(double.IsNaN(d.LastPlanErrorKm(10, 20)));
        Assert.Equal(2, d.Counts["snap"]);
        Assert.Contains("plan 0.0 s ago: #3 orbit", d.Summary(4));
        Assert.Equal("no telemetry lines yet", new PredictorDigest().Summary(0));
    }

    [Fact]
    public void VerdictFlappingIsCapped()
    {
        var d = new PredictorDigest();
        var lines = Enumerable.Range(0, 200).Select(i =>
            $$"""{"event":"snap","sim":{{i}},"vehicle":"v","verdict":"{{(i % 2 == 0 ? "A" : "B")}}"}""");
        List<string> logged = d.Add(lines);
        Assert.Equal(1 + PredictorDigest.MaxVerdictLines + 1, logged.Count); // first, the capped changes, the "not logged" line
    }
}

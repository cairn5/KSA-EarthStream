using System.Globalization;
using System.Text.Json;

namespace EarthStream.Driver.Core;

/// <summary>
/// The per-frame state machine of a scripted run:
/// wait for the game, optionally load a save, optionally warp to a sun elevation, then for each pose
/// place the camera, hold it, let terrain settle, take a screenshot and claim the file, and finally
/// write the result and ask the game to exit.
///
/// Frames pace the run (terrain streaming and the camera settle per frame, not per second); wall-clock
/// budgets only catch hangs. Any failure still ends in <see cref="Phase.Done"/> with a result file and
/// an exit request, so the outer runner never has to wait for its kill timeout to learn what happened.
///
/// Every step change is logged and rewrites driver-result.json, and a step that waits longer than
/// <see cref="HeartbeatSeconds"/> logs a heartbeat with the game's state, so a run that hangs shows
/// in both the game log and the result file exactly where it stopped.
/// </summary>
public sealed class ScenarioRunner
{
    private enum Phase
    {
        WaitForGame,
        WaitAfterSave,
        SunPlan,
        SunWarping,
        PlacePose,
        Settle,
        Sweep,
        RequestShot,
        WaitCapture,
        WaitFile,
        FlightSpawn,
        FlightLaunch,
        FlightFly,
        Done,
    }

    /// <summary>Seconds between heartbeat log lines (and result rewrites) while one step waits.</summary>
    public const double HeartbeatSeconds = 10.0;

    /// <summary>The in-file log is capped so a long hang cannot grow the result without bound.</summary>
    private const int MaxLogLines = 2000;

    private const int MaxRequestAttempts = 3;

    /// <summary>Frames a spawned vehicle must stay controlled before the launch teleport (lets the game finish creating it).</summary>
    private const int SpawnSettleFrames = 10;

    /// <summary>Teleports queued before the driver accepts a start that is still off target.</summary>
    private const int MaxLaunchAttempts = 3;

    /// <summary>Wall seconds between flight status lines (position, speed, predictor digest) in the log.</summary>
    public const double FlightStatusSeconds = 5.0;

    /// <summary>Wall seconds between reads of the predictor telemetry file.</summary>
    private const double TelemetryReadSeconds = 0.5;

    // A warp flag can lag the request by a frame; give it a few before trusting "not warping".
    private const int WarpStartFrames = 3;

    private readonly Scenario _scenario;
    private readonly IGameHost _host;
    private readonly string _outputDir;
    private readonly bool _keepOpen;
    private readonly DriverResult _result;

    private Phase _phase = Phase.WaitForGame;
    private int _phaseFrames;
    private double _phaseStartWall;
    private double _nextHeartbeatWall;
    private long _totalFrames;
    private int _readyFrames;
    private double _readySimStart;
    private int _sunIterations;
    private SunWarpPlan? _lastSunPlan;
    private int _poseIndex = -1;
    private PoseAltitude _altitude;
    private ShotRecord? _shot;
    private HashSet<string> _screenshotsBefore = new(StringComparer.OrdinalIgnoreCase);
    private int _requestAttempts;

    // Flight (research 07 §7.2). Poses run first; flight shots are appended to _poses as they come due.
    private readonly List<Pose> _poses;
    private bool _flown;
    private string? _vehicleId;
    private double _nextTrackWall;
    private double _flightStartWall;
    private VehicleSample? _lastSample;
    private readonly HashSet<string> _flightShotsTaken = new(StringComparer.OrdinalIgnoreCase);
    private bool _inFlightShot;
    private int? _shotWarmFrames;
    private int _idleStreak;          // consecutive on-demand "idle" answers while waiting before a shot
    private int _nextIdleCheckFrame;
    private readonly List<double> _sweepFrames = [];
    private readonly List<string> _overBudget = [];
    private PoseAltitude _sweepEnd;
    private double _sweepLastWall;
    private bool _sweepProbed;
    private const int IdleCheckFrames = 30;
    private const int IdleChecksNeeded = 3;
    private readonly Queue<FlightShot> _impactShots = new();
    private VehicleSpawn _spawn = VehicleSpawn.Default;
    private int _spawnIndex = -1;
    private SpawnAttempt? _spawnAttempt;
    private int _spawnControlledFrame = -1;
    private int _launchAttempts;
    private readonly PredictorDigest _digest = new();
    private double _nextStatusWall;
    private double _nextTelemetryWall;
    private string? _lastPredictorStatus;
    private VehicleSample? _lastStatusSample;

    public ScenarioRunner(Scenario scenario, IGameHost host, string outputDir, bool keepOpen)
    {
        _scenario = scenario;
        _host = host;
        _outputDir = outputDir;
        _keepOpen = keepOpen;
        _poses = [.. scenario.Poses];
        _result = new DriverResult { Scenario = scenario.Name, ShotsPlanned = scenario.Poses.Count + (scenario.Flight?.Shots.Count ?? 0) };
        if (scenario.Flight != null)
            _result.Flight = new FlightReport();
        Log(DriverLogLevel.Info, $"scenario '{scenario.Name}': {scenario.Poses.Count} pose(s), output {outputDir}");
        Enter(Phase.WaitForGame);
    }

    public bool IsDone => _phase == Phase.Done;

    public DriverResult Result => _result;

    private Pose CurrentPose => _poses[_poseIndex];

    private DriverTiming Timing => _scenario.Timing;

    private double PhaseSeconds => _host.WallSeconds - _phaseStartWall;

    /// <summary>Advances the run by one game frame.</summary>
    public void Tick()
    {
        if (_phase == Phase.Done)
            return;

        if (_totalFrames++ == 0)
            Log(DriverLogLevel.Info, $"first frame; game: {_host.DescribeState(_scenario.Body)}");

        _phaseFrames++;
        switch (_phase)
        {
            case Phase.WaitForGame: TickWaitForGame(); break;
            case Phase.WaitAfterSave: TickWaitAfterSave(); break;
            case Phase.SunPlan: TickSunPlan(); break;
            case Phase.SunWarping: TickSunWarping(); break;
            case Phase.PlacePose: TickPlacePose(); break;
            case Phase.Settle: TickSettle(); break;
            case Phase.Sweep: TickSweep(); break;
            case Phase.RequestShot: TickRequestShot(); break;
            case Phase.WaitCapture: TickWaitCapture(); break;
            case Phase.WaitFile: TickWaitFile(); break;
            case Phase.FlightSpawn: TickFlightSpawn(); break;
            case Phase.FlightLaunch: TickFlightLaunch(); break;
            case Phase.FlightFly: TickFlightFly(); break;
        }

        if (_phase != Phase.Done && _host.WallSeconds >= _nextHeartbeatWall)
            Heartbeat();
    }

    /// <summary>Ends the run as failed (used when the game throws inside a tick, or unloads mid-run).</summary>
    public void Abort(string reason, bool requestExit = true)
    {
        if (_phase != Phase.Done)
            Fail(reason, requestExit);
    }

    private void Heartbeat()
    {
        string state = _host.DescribeState(_scenario.Body);
        _result.GameState = state;
        Log(DriverLogLevel.Info, Invariant($"still in '{_result.Step}' after {PhaseSeconds:F0} s ({_phaseFrames} frames); game: {state}"));
        _nextHeartbeatWall = _host.WallSeconds + HeartbeatSeconds;
        WriteProgress();
    }

    private void TickWaitForGame()
    {
        if (!_host.IsGameReady(_scenario.Body))
        {
            _readyFrames = 0;
            if (PhaseSeconds > Timing.BootTimeoutSeconds)
                Fail($"game not ready after {Timing.BootTimeoutSeconds:F0} s (is '{_scenario.Body}' in the current system?); game: {_host.DescribeState(_scenario.Body)}");
            return;
        }

        // Count frames since the game became ready, so terrain and the default camera can settle.
        if (_readyFrames++ == 0)
        {
            _readySimStart = _host.SimTimeSeconds;
            Log(DriverLogLevel.Info, $"game reports ready; holding {Timing.BootFrames} frame(s) before the first step");
        }
        if (_readyFrames < Timing.BootFrames)
            return;

        // "In flight": loaded, the body exists, and the simulation clock is running.
        double simAdvance = _host.SimTimeSeconds - _readySimStart;
        string state = _host.DescribeState(_scenario.Body);
        _result.GameState = state;
        Log(DriverLogLevel.Info, Invariant($"in flight: ready for {_readyFrames} frame(s), sim time advanced {simAdvance:F2} s; game: {state}"));
        if (!(simAdvance > 0.0))
            Note("simulation time did not advance while waiting for the game; it may be paused (shots are still taken)");

        if (_host.AnyPopupOpen)
            Note("a popup or the changelog is open over the scene; screenshots hide UI, but check the shots");

        if (!string.IsNullOrEmpty(_scenario.Save))
        {
            Log(DriverLogLevel.Info, $"loading save '{_scenario.Save}'");
            _host.LoadSave(_scenario.Save);
            Enter(Phase.WaitAfterSave);
            return;
        }
        Enter(Phase.SunPlan);
    }

    private void TickWaitAfterSave()
    {
        if (PhaseSeconds > Timing.BootTimeoutSeconds)
        {
            Fail($"save '{_scenario.Save}' not ready after {Timing.BootTimeoutSeconds:F0} s; game: {_host.DescribeState(_scenario.Body)}");
            return;
        }
        if (_phaseFrames >= Timing.BootFrames && _host.IsGameReady(_scenario.Body))
            Enter(Phase.SunPlan);
    }

    private void TickSunPlan()
    {
        SunTarget? sun = _scenario.Sun;
        if (sun is null)
        {
            StartPose(0);
            return;
        }

        _result.Sun ??= new SunReport
        {
            TargetDeg = sun.ElevationDeg,
            Phase = sun.Phase.ToString().ToLowerInvariant(),
            Latitude = sun.Latitude,
            Longitude = sun.Longitude,
            IfUnreachable = sun.IfUnreachable.ToString().ToLowerInvariant(),
        };

        SunGeometry? geometry = _host.GetSunGeometry(_scenario.Body, sun.Latitude, sun.Longitude);
        if (geometry is null)
        {
            ConcludeSun("no-sun", "no sun or body for the sun target; keeping the current time of day");
            return;
        }

        SunWarpPlan plan = SunMath.PlanWarp(geometry.Value, sun);
        _lastSunPlan = plan;
        _result.SunElevationStartDeg ??= plan.CurrentElevationDeg;
        _result.Sun.StartDeg ??= plan.CurrentElevationDeg;

        // An out-of-range target is a fallback, not a failure; say so once, the moment it is known.
        if (plan.UsesFallback && !_result.Notes.Contains(plan.Note))
            Note(plan.Note);

        switch (plan.Kind)
        {
            case SunPlanKind.AtTarget:
                ConcludeSun("reached");
                return;
            case SunPlanKind.OvershootAccepted:
                ConcludeSun("overshoot-accepted", plan.Note);
                return;
            case SunPlanKind.AtFallback:
                ConcludeSun(plan.FallbackName == "local midnight" ? "fallback-midnight" : "fallback-noon");
                return;
            case SunPlanKind.KeepTime:
                ConcludeSun("kept-time");
                return;
            case SunPlanKind.Impossible:
                ConcludeSun("impossible", $"sun target skipped: {plan.Note}");
                return;
        }

        if (_sunIterations >= sun.MaxIterations)
        {
            ConcludeSun("not-converged", Invariant($"sun warp did not converge after {_sunIterations} warp(s)"));
            return;
        }

        _sunIterations++;
        _result.WarpedSeconds += plan.WaitSeconds;
        _result.Sun.Warps = _sunIterations;
        _result.Sun.WarpedSeconds = _result.WarpedSeconds;
        Log(DriverLogLevel.Info, Invariant(
            $"sun at {plan.CurrentElevationDeg:F2} deg (hour angle {plan.HourAngleDeg:F1}, today {plan.DayMinDeg:F1}..{plan.DayMaxDeg:F1}); warping {plan.WaitSeconds:F0} s toward {(plan.FallbackName ?? Invariant($"{sun.ElevationDeg:F1} deg {sun.Phase}"))} ({plan.Note})"));
        _host.WarpForward(plan.WaitSeconds);
        Enter(Phase.SunWarping);
    }

    private void TickSunWarping()
    {
        if (_phaseFrames < WarpStartFrames)
            return;
        if (_host.IsWarping)
        {
            if (PhaseSeconds > Timing.WarpTimeoutSeconds)
                ConcludeSun("warp-timeout", Invariant($"time warp still running after {Timing.WarpTimeoutSeconds:F0} s; continuing with the light as it is"));
            return;
        }
        // Re-measure: declination drift and the solar/sidereal day difference leave a small error.
        Enter(Phase.SunPlan);
    }

    /// <summary>
    /// Ends the sun step: measures the elevation the game actually shows at the sun site, records it
    /// next to the target, and notes the outcome in plain words before the first pose.
    /// </summary>
    private void ConcludeSun(string outcome, string? reason = null)
    {
        SunTarget sun = _scenario.Sun!;
        SunReport report = _result.Sun!;
        report.Outcome = outcome;

        if (_host.GetSunGeometry(_scenario.Body, sun.Latitude, sun.Longitude) is { } g)
        {
            // A fresh plan gives the achieved elevation, hour angle and the day's range in one go.
            SunWarpPlan now = SunMath.PlanWarp(g, sun);
            report.AchievedDeg = now.CurrentElevationDeg;
            report.ErrorDeg = now.CurrentElevationDeg - sun.ElevationDeg;
            report.HourAngleDeg = now.HourAngleDeg;
            report.DayMaxDeg = now.DayMaxDeg;
            report.DayMinDeg = now.DayMinDeg;
            report.Fallback = now.FallbackName ?? _lastSunPlan?.FallbackName;
            _result.SunElevationAfterWarpDeg = now.CurrentElevationDeg;
        }

        if (reason is not null && !_result.Notes.Contains(reason))
            Note(reason);

        string achieved = report.AchievedDeg is { } a ? Invariant($"{a:F2} deg (error {report.ErrorDeg:+0.00;-0.00} deg)") : "not measurable";
        string range = report.DayMaxDeg is { } max ? Invariant($", today {report.DayMinDeg:F1}..{max:F1} deg") : "";
        string fallback = report.Fallback is { } f ? $", fallback {f}" : "";
        string summary = Invariant(
            $"sun: target {sun.ElevationDeg:F1} deg {report.Phase} at {sun.Latitude:F4},{sun.Longitude:F4}; achieved {achieved}; outcome {outcome}{fallback}; {report.Warps} warp(s), {report.WarpedSeconds:F0} s{range}");
        bool offTarget = outcome is not ("reached" or "overshoot-accepted");
        Note(summary, offTarget ? DriverLogLevel.Warning : DriverLogLevel.Info);
        StartPose(0);
    }

    private void StartPose(int index)
    {
        if (index >= _poses.Count)
        {
            if (_scenario.Flight != null && !_flown)
            {
                StartFlight();
                return;
            }
            if (_impactShots.Count > 0)
            {
                StartImpactShot(_impactShots.Dequeue());
                return;
            }
            Finish();
            return;
        }

        _poseIndex = index;
        Pose pose = CurrentPose;
        _altitude = _host.ResolveAltitude(_scenario.Body, pose);
        _requestAttempts = 0;
        _shot = new ShotRecord
        {
            Pose = pose.Name,
            Index = index,
            Latitude = pose.Latitude,
            Longitude = pose.Longitude,
            RequestedAltitudeM = pose.Altitude,
            AltitudeReference = pose.AltitudeReference.ToString().ToLowerInvariant(),
            DatumAltitudeM = _altitude.DatumAltitudeM,
            TerrainHeightM = _altitude.TerrainHeightM,
        };
        _result.Shots.Add(_shot);
        Log(DriverLogLevel.Info, Invariant(
            $"pose {index + 1}/{_poses.Count} '{pose.Name}': {pose.Latitude:F5},{pose.Longitude:F5} alt {pose.Altitude:F1} m {_shot.AltitudeReference} (terrain {_altitude.TerrainHeightM:F1} m, camera datum alt {_altitude.DatumAltitudeM:F1} m), heading {pose.Heading:F0}, pitch {pose.Pitch:F1}"));
        if (pose.EarthStreamCommand is { } command)
        {
            string answer = _host.EarthStreamCommand(command);
            _shot.EarthStreamCommand = $"{command} -> {answer}";
            Note($"pose '{pose.Name}': EarthStream '{command}' -> {answer}", DriverLogLevel.Info);
        }
        Enter(Phase.PlacePose);
    }

    private void TickPlacePose()
    {
        // The first apply switches to the free camera; the following ones re-assert the pose so the
        // camera controller cannot drift it while the scene settles after the jump.
        bool first = _phaseFrames == 1;
        _host.ApplyPose(_scenario.Body, CurrentPose, _altitude.DatumAltitudeM, first, first && _scenario.MoveVehicle && !_flown);
        if (first)
            Log(DriverLogLevel.Info, $"free camera placed; holding it for {Timing.HoldFrames} frame(s)");
        if (_phaseFrames >= Timing.HoldFrames)
            Enter(Phase.Settle);
    }

    private void TickSettle()
    {
        if (_phaseFrames < Timing.SettleFrames)
            return;
        double wait = _inFlightShot ? 0 : CurrentPose.WaitOnDemandIdleSeconds;
        if (wait <= 0)
        {
            AfterSettle();
            return;
        }

        // Wait for EarthStream's on-demand baking to go quiet: idle on several checks in a row, since each baked page
        // lets the camera ask for the next finer one a frame later.
        if (_phaseFrames == Timing.SettleFrames)
        {
            _idleStreak = 0;
            _nextIdleCheckFrame = _phaseFrames;
            Log(DriverLogLevel.Info, Invariant($"waiting up to {wait:F0} s for the on-demand baking to go idle"));
        }
        if (_phaseFrames < _nextIdleCheckFrame)
            return;
        _nextIdleCheckFrame = _phaseFrames + IdleCheckFrames;
        string answer = _host.EarthStreamCommand("idle");
        _idleStreak = answer == "true" ? _idleStreak + 1 : 0;
        bool idle = _idleStreak >= IdleChecksNeeded;
        if (!idle && PhaseSeconds < wait)
            return;
        ShotRecord shot = _shot!;
        shot.OnDemandWaitSeconds = Math.Round(PhaseSeconds, 1);
        shot.OnDemandIdle = idle;
        if (idle)
            Log(DriverLogLevel.Info, Invariant($"on-demand baking idle after {PhaseSeconds:F0} s"));
        else
            Note(Invariant($"pose '{CurrentPose.Name}': on-demand baking still busy after {wait:F0} s (last answer '{answer}'); {_host.EarthStreamCommand("status")}"));
        AfterSettle();
    }

    private void AfterSettle() => Enter(!_inFlightShot && CurrentPose.Sweep != null ? Phase.Sweep : Phase.RequestShot);

    private void TickSweep()
    {
        Pose start = CurrentPose;
        Sweep sweep = start.Sweep!;
        if (_phaseFrames == 1)
        {
            _sweepEnd = _host.ResolveAltitude(_scenario.Body, sweep.To);
            _sweepFrames.Clear();
            _sweepLastWall = _host.WallSeconds;
            _sweepProbed = _host.EarthStreamCommand("probe:begin") == "ok";
            return;
        }
        double now = _host.WallSeconds;
        _sweepFrames.Add((now - _sweepLastWall) * 1000.0);
        _sweepLastWall = now;
        (Pose at, double datum) = PoseMath.Along(start, _altitude.DatumAltitudeM, sweep.To, _sweepEnd.DatumAltitudeM, PhaseSeconds / sweep.Seconds);
        _host.ApplyPose(_scenario.Body, at, datum, first: false, moveVehicle: false);
        if (PhaseSeconds < sweep.Seconds)
            return;

        string? probe = _sweepProbed ? _host.EarthStreamCommand("probe:end") : null;
        SweepReport report = SweepSummary.Build(_sweepFrames, PhaseSeconds, probe, sweep.Budget);
        _shot!.Sweep = report;
        Log(DriverLogLevel.Info, Invariant(
            $"sweep '{start.Name}': {report.Frames} frames in {report.Seconds:F1} s, frame p50 {report.FrameP50Ms:F1} p99 {report.FrameP99Ms:F1} max {report.FrameMaxMs:F1} ms, {report.Hitches} hitch(es); EarthStream {probe ?? "not measured"}"));
        if (report.OverBudget is { Count: > 0 } over)
        {
            string text = $"sweep '{start.Name}' is over budget: {string.Join(", ", over)}";
            _overBudget.Add(text);
            Note(text, DriverLogLevel.Error);
        }
        _poses[_poseIndex] = at;
        _altitude = _sweepEnd with { DatumAltitudeM = datum };
        Enter(Phase.RequestShot);
    }

    private void TickRequestShot()
    {
        if (_host.IsCaptureActive)
        {
            if (PhaseSeconds > Timing.StepTimeoutSeconds)
                FailShot("another screenshot capture never finished");
            return;
        }

        ShotRecord shot = _shot!;
        _screenshotsBefore = new HashSet<string>(_host.ListScreenshots(), StringComparer.OrdinalIgnoreCase);
        shot.CameraOffsetM = _inFlightShot ? double.NaN : _host.CameraOffsetM(_scenario.Body, CurrentPose, _altitude.DatumAltitudeM);
        shot.SimTimeSeconds = _host.SimTimeSeconds;
        shot.WallSeconds = _host.WallSeconds;
        if (!_inFlightShot && (CurrentPose.EarthStreamCommand != null || CurrentPose.WaitOnDemandIdleSeconds > 0 || _scenario.LogOnDemand))
        {
            shot.OnDemandStatus = _host.EarthStreamCommand("status");
            Log(DriverLogLevel.Info, $"on-demand at '{CurrentPose.Name}': {shot.OnDemandStatus}");
        }
        if (_host.GetSunGeometry(_scenario.Body, CurrentPose.Latitude, CurrentPose.Longitude) is { } g)
            shot.SunElevationDeg = SunMath.ElevationDeg(g);

        int warm = _shotWarmFrames ?? Timing.WarmFrames;
        string command = PoseMath.ScreenshotCommand(Timing.ScreenshotScale, PoseMath.BuildScreenshotFlags(Timing.ScreenshotFlags, warm));
        bool accepted = _host.RequestScreenshot(command);
        // ScreenshotCapture.Request flips to active synchronously, so "not active" means it refused.
        if (!accepted || !_host.IsCaptureActive)
        {
            Log(DriverLogLevel.Warning, $"'{command}' was not accepted (attempt {_requestAttempts + 1}/{MaxRequestAttempts})");
            if (++_requestAttempts >= MaxRequestAttempts)
                FailShot($"'{command}' was rejected {MaxRequestAttempts} times (see the game log)");
            return;
        }

        if (double.IsFinite(shot.CameraOffsetM) && shot.CameraOffsetM > 1.0)
            Note(Invariant($"pose '{CurrentPose.Name}': camera is {shot.CameraOffsetM:F1} m from the requested position at capture"));
        string sunText = shot.SunElevationDeg is { } e ? Invariant($", sun {e:F2} deg") : "";
        Log(DriverLogLevel.Info, Invariant($"requested '{command}' (camera offset {shot.CameraOffsetM:F2} m{sunText})"));
        Enter(Phase.WaitCapture);
    }

    private void TickWaitCapture()
    {
        if (!_host.IsCaptureActive)
        {
            Enter(Phase.WaitFile);
            return;
        }
        if (PhaseSeconds > Timing.StepTimeoutSeconds)
            FailShot($"capture still active after {Timing.StepTimeoutSeconds:F0} s");
    }

    private void TickWaitFile()
    {
        string destination = Path.Combine(_outputDir, PoseMath.ShotFileName(_poseIndex, CurrentPose.Name));
        string? fresh = _host.ListScreenshots()
            .Where(p => !_screenshotsBefore.Contains(p))
            .Order(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        // The PNG is written on a background task after the capture ends: retry until it is complete.
        if (fresh is not null && _host.TryMoveFinishedScreenshot(fresh, destination))
        {
            _shot!.File = destination;
            _shot.Ok = true;
            Log(DriverLogLevel.Info, $"shot {_poseIndex + 1}/{_result.ShotsPlanned} saved: {destination}");
            WriteProgress();
            NextAfterShot();
            return;
        }

        if (PhaseSeconds > Timing.FileTimeoutSeconds)
        {
            FailShot(fresh is null
                ? $"no new screenshot file within {Timing.FileTimeoutSeconds:F0} s"
                : $"screenshot {fresh} still not complete after {Timing.FileTimeoutSeconds:F0} s");
        }
    }

    private void FailShot(string reason)
    {
        _shot!.Ok = false;
        _shot.Error = reason;
        Log(DriverLogLevel.Error, $"pose '{CurrentPose.Name}': {reason}");
        WriteProgress();
        NextAfterShot();
    }

    /// <summary>After a shot: back to the flight for an in-flight shot, else the next pose.</summary>
    private void NextAfterShot()
    {
        _shotWarmFrames = null;
        if (_inFlightShot)
        {
            _inFlightShot = false;
            Enter(Phase.FlightFly);
            return;
        }
        StartPose(_poseIndex + 1);
    }

    // ---- flight ----

    private void StartFlight()
    {
        FlightSpec flight = _scenario.Flight!;
        FlightReport report = _result.Flight!;
        _flown = true;
        _poseIndex = _poses.Count - 1;
        _spawn = flight.Spawn ?? VehicleSpawn.Default;
        FlightStart s = flight.Start;
        string? controlled = _host.ControlledVehicleId;
        string policy = PolicyName(_spawn.When);
        report.Spawn = new SpawnReport { Policy = policy, ExistingVehicle = controlled };

        Log(DriverLogLevel.Info, Invariant(
            $"flight: start {s.Latitude:F5},{s.Longitude:F5} alt {s.AltitudeM:F0} m above the datum, ENU velocity ({s.East:F1}, {s.North:F1}, {s.Up:F1}) m/s; camera {flight.Camera.Mode.ToString().ToLowerInvariant()}; ends below {flight.EndAglBelowM:F1} m AGL{(flight.EndOnVehicleLost ? " or when the vehicle is lost" : "")}; timeout {flight.TimeoutSeconds:F0} s; {flight.Shots.Count} shot(s)"));
        Log(DriverLogLevel.Info, $"flight: controlled vehicle now: {controlled ?? "none"}; spawn policy '{policy}', candidates [{string.Join(", ", _spawn.Vehicles)}], {_spawn.TimeoutSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s each; game: {_host.DescribeState(_scenario.Body)}");
        Log(DriverLogLevel.Info, $"flight: predictor before launch: {_host.PredictorStatus}");

        bool spawn = _spawn.When == SpawnWhen.Always || (_spawn.When == SpawnWhen.IfNone && controlled == null);
        if (spawn)
        {
            report.Outcome = "spawning";
            NextSpawnCandidate();
            return;
        }
        if (controlled == null)
        {
            Enter(Phase.FlightLaunch);
            report.Outcome = "launch-failed";
            Fail("flight: no controlled vehicle to launch and spawn.when is 'never'");
            return;
        }
        Log(DriverLogLevel.Info, $"flight: flying the existing vehicle '{controlled}' (spawn policy '{policy}'): {_host.DescribeVehicle(_scenario.Body)}");
        report.Spawn.Vehicle = controlled;
        BeginLaunch();
    }

    private static string PolicyName(SpawnWhen when) => when switch
    {
        SpawnWhen.IfNone => "ifNone",
        SpawnWhen.Always => "always",
        _ => "never",
    };

    /// <summary>Asks the host for the next candidate vehicle; fails the run when every candidate has been tried.</summary>
    private void NextSpawnCandidate()
    {
        FlightReport report = _result.Flight!;
        SpawnReport spawnReport = report.Spawn!;
        _spawnIndex++;
        if (_spawnIndex >= _spawn.Vehicles.Count)
        {
            report.Outcome = "spawn-failed";
            string tried = spawnReport.Attempts.Count == 0
                ? "no candidates"
                : string.Join("; ", spawnReport.Attempts.Select(a => $"{a.Candidate}: {a.Outcome}"));
            Fail($"flight: no vehicle could be spawned ({tried}); each attempt's detail is in flight.spawn.attempts and the log");
            return;
        }

        SpawnCandidate candidate = _spawn.Vehicles[_spawnIndex];
        _spawnControlledFrame = -1;
        Enter(Phase.FlightSpawn);
        SpawnResult r = _host.SpawnVehicle(_scenario.Body, _scenario.Flight!.Start, candidate);
        _spawnAttempt = new SpawnAttempt
        {
            Candidate = candidate.ToString(),
            VehicleId = r.VehicleId,
            Detail = r.Detail,
            WallSeconds = _host.WallSeconds,
            Outcome = r.Queued && r.VehicleId != null ? "queued" : "refused",
        };
        spawnReport.Attempts.Add(_spawnAttempt);
        if (_spawnAttempt.Outcome == "queued")
        {
            Log(DriverLogLevel.Info, $"flight: spawn {_spawnIndex + 1}/{_spawn.Vehicles.Count} '{candidate}' queued as '{r.VehicleId}': {r.Detail}");
            WriteProgress();
            return;
        }
        Log(DriverLogLevel.Warning, $"flight: spawn {_spawnIndex + 1}/{_spawn.Vehicles.Count} '{candidate}' refused: {r.Detail}");
        WriteProgress();
        NextSpawnCandidate();
    }

    private void TickFlightSpawn()
    {
        SpawnAttempt attempt = _spawnAttempt!;
        string? now = _host.ControlledVehicleId;
        if (now != null && now == attempt.VehicleId)
        {
            if (_spawnControlledFrame < 0)
            {
                _spawnControlledFrame = _phaseFrames;
                attempt.FramesToControl = _phaseFrames;
                Log(DriverLogLevel.Info, Invariant(
                    $"flight: '{now}' exists and is controlled after {_phaseFrames} frame(s) ({PhaseSeconds:F2} s): {_host.DescribeVehicle(_scenario.Body)}"));
            }
            if (_phaseFrames - _spawnControlledFrame >= SpawnSettleFrames)
            {
                attempt.Outcome = "controlled";
                _result.Flight!.Spawn!.Vehicle = now;
                Log(DriverLogLevel.Info, $"flight: '{now}' held control for {SpawnSettleFrames} frame(s): {_host.DescribeVehicle(_scenario.Body)}");
                BeginLaunch();
            }
            return;
        }

        if (_spawnControlledFrame >= 0)
        {
            attempt.Outcome = "lost-control";
            Log(DriverLogLevel.Warning,
                $"flight: control moved from '{attempt.VehicleId}' to '{now ?? "none"}' {_phaseFrames - _spawnControlledFrame} frame(s) after it appeared; game: {_host.DescribeState(_scenario.Body)}");
            NextSpawnCandidate();
            return;
        }

        if (PhaseSeconds > _spawn.TimeoutSeconds)
        {
            attempt.Outcome = "timeout";
            Log(DriverLogLevel.Warning, Invariant(
                $"flight: '{attempt.VehicleId}' did not become the controlled vehicle within {_spawn.TimeoutSeconds:0.#} s ({_phaseFrames} frames; controlled: {now ?? "none"}); game: {_host.DescribeState(_scenario.Body)}"));
            NextSpawnCandidate();
        }
    }

    private void BeginLaunch()
    {
        FlightSpec flight = _scenario.Flight!;
        _launchAttempts = 0;
        _result.Flight!.Launch = new LaunchCheck();
        if (flight.Camera.Mode == FlightCameraMode.Pose)
        {
            _altitude = _host.ResolveAltitude(_scenario.Body, flight.Camera.Pose!);
            Pose cam = flight.Camera.Pose!;
            Log(DriverLogLevel.Info, Invariant(
                $"flight: observer camera {cam.Latitude:F4},{cam.Longitude:F4} alt {cam.Altitude:F0} m {cam.AltitudeReference.ToString().ToLowerInvariant()} (datum {_altitude.DatumAltitudeM:F0} m), heading {cam.Heading:F0}, pitch {cam.Pitch:F1}"));
        }
        Launch();
    }

    /// <summary>Queues the launch teleport (again, on a retry) and holds the camera while it takes effect.</summary>
    private void Launch()
    {
        FlightReport report = _result.Flight!;
        FlightStart s = _scenario.Flight!.Start;
        _launchAttempts++;
        report.Launch!.Attempts = _launchAttempts;
        Enter(Phase.FlightLaunch);
        Log(DriverLogLevel.Info, Invariant(
            $"flight: launch attempt {_launchAttempts}/{MaxLaunchAttempts}: teleporting '{_host.ControlledVehicleId ?? "none"}' to {s.Latitude:F5},{s.Longitude:F5} alt {s.AltitudeM:F0} m"));
        _vehicleId = _host.LaunchVehicle(_scenario.Body, s);
        if (_vehicleId == null)
        {
            report.Outcome = "launch-failed";
            Fail($"flight: the vehicle could not be launched (controlled: {_host.ControlledVehicleId ?? "none"}; see the game log)");
            return;
        }
        report.VehicleId = _vehicleId;
        report.LaunchSimTime = _host.SimTimeSeconds;
        report.Outcome = "flying";
    }

    private void TickFlightLaunch()
    {
        FlightSpec flight = _scenario.Flight!;
        FlightReport report = _result.Flight!;
        if (flight.Camera.Mode == FlightCameraMode.Pose)
            _host.ApplyPose(_scenario.Body, flight.Camera.Pose!, _altitude.DatumAltitudeM, first: _phaseFrames == 1, moveVehicle: false);
        else if (_phaseFrames == 1)
            _host.FollowVehicle();
        if (_phaseFrames < Timing.HoldFrames)
            return;

        // The teleport goes through the game's input buffer: check that it took before timing the fall.
        FlightStart s = flight.Start;
        LaunchCheck check = report.Launch!;
        VehicleSample v = _host.SampleVehicle(_scenario.Body, _vehicleId!);
        if (v.Lost)
        {
            check.Outcome = "lost";
            report.Outcome = "launch-failed";
            Fail($"flight: '{_vehicleId}' is gone {Timing.HoldFrames} frame(s) after the launch teleport (controlled now: {_host.ControlledVehicleId ?? "none"}); game: {_host.DescribeState(_scenario.Body)}");
            return;
        }
        double error = v.AltitudeM - s.AltitudeM;
        double tolerance = SpawnMath.LaunchToleranceM(s.AltitudeM);
        check.AltitudeM = v.AltitudeM;
        check.ErrorM = error;
        check.SpeedMps = v.SpeedMps;
        Log(DriverLogLevel.Info, Invariant(
            $"flight: {Timing.HoldFrames} frame(s) after teleport {_launchAttempts}: {v.Latitude:F5},{v.Longitude:F5} alt {v.AltitudeM:F0} m (requested {s.AltitudeM:F0}, error {error:+0;-0} m, tolerance {tolerance:F0}), AGL {v.AglM:F0} m, speed {v.SpeedMps:F1} m/s, accel {v.AccelerationMps2:F2} m/s2; {_host.DescribeVehicle(_scenario.Body)}"));
        if (!(Math.Abs(error) <= tolerance))
        {
            if (_launchAttempts < MaxLaunchAttempts)
            {
                Log(DriverLogLevel.Warning, Invariant($"flight: the teleport did not take (altitude off by {error:F0} m); queueing it again"));
                Launch();
                return;
            }
            check.Outcome = "off-target";
            Note(Invariant($"flight: the vehicle is {error:F0} m from the requested start altitude after {_launchAttempts} teleport(s); flying from where it is"));
        }
        else
        {
            check.Outcome = "ok";
        }

        _flightStartWall = _host.WallSeconds;
        _nextTrackWall = _flightStartWall;
        _nextStatusWall = _flightStartWall;
        _nextTelemetryWall = _flightStartWall;
        _lastStatusSample = null;
        Enter(Phase.FlightFly);
    }

    private void TickFlightFly()
    {
        FlightSpec flight = _scenario.Flight!;
        FlightReport report = _result.Flight!;
        if (flight.Camera.Mode == FlightCameraMode.Pose)
            _host.ApplyPose(_scenario.Body, flight.Camera.Pose!, _altitude.DatumAltitudeM, first: false, moveVehicle: false);

        VehicleSample sample = _host.SampleVehicle(_scenario.Body, _vehicleId!);
        double wall = _host.WallSeconds;
        if (wall >= _nextTelemetryWall)
        {
            _nextTelemetryWall = wall + TelemetryReadSeconds;
            PumpPredictor();
        }
        if (!sample.Lost)
        {
            if (wall >= _nextTrackWall)
            {
                _nextTrackWall = wall + 1.0 / flight.TrackHz;
                report.Track.Add(new TrackPoint(sample.SimTime, wall, sample.Latitude, sample.Longitude, sample.AltitudeM, sample.AglM,
                    sample.SpeedMps, sample.AccelerationMps2));
            }
            if (wall >= _nextStatusWall)
            {
                _nextStatusWall = wall + FlightStatusSeconds;
                LogFlightStatus(sample, wall);
            }
            _lastSample = sample;
        }

        bool ended = sample.Lost ? flight.EndOnVehicleLost : sample.AglM < flight.EndAglBelowM;
        if (ended)
        {
            VehicleSample at = sample.Lost && _lastSample is { } last ? last : sample;
            report.Impact = new ImpactReport
            {
                SimTime = sample.Lost ? _host.SimTimeSeconds : sample.SimTime,
                Latitude = at.Latitude,
                Longitude = at.Longitude,
                How = sample.Lost ? "vehicle-lost" : "agl",
                LastAglM = at.AglM,
                LastSpeedMps = at.SpeedMps,
            };
            report.Outcome = "impact";
            Log(DriverLogLevel.Info, Invariant(
                $"flight: impact ({report.Impact.How}) at {at.Latitude:F5},{at.Longitude:F5}, last AGL {at.AglM:F0} m at {at.SpeedMps:F0} m/s, after {wall - _flightStartWall:F0} s wall / {report.Impact.SimTime - report.LaunchSimTime:F0} s sim, {report.Track.Count} track points; controlled now: {_host.ControlledVehicleId ?? "none"}"));
            if (sample.Lost && at.AglM > 1000)
                Note(Invariant($"flight: '{_vehicleId}' was lost {at.AglM:F0} m above the ground at {at.SpeedMps:F0} m/s: destroyed in flight or control moved (the impact shots show that spot, not a landing)"));
            ConcludePredictor(at.Latitude, at.Longitude);
            foreach (FlightShot pending in flight.Shots)
            {
                if (pending.AfterImpact)
                    _impactShots.Enqueue(pending);
                else if (!_flightShotsTaken.Contains(pending.Name))
                    Note($"flight shot '{pending.Name}' (below {pending.AglBelowM:F0} m) never came due");
            }
            StartPose(_poses.Count);
            return;
        }

        if (wall - _flightStartWall > flight.TimeoutSeconds)
        {
            report.Outcome = "timeout";
            Log(DriverLogLevel.Error, $"flight: timeout; vehicle: {_host.DescribeVehicle(_scenario.Body)}");
            ConcludePredictor(double.NaN, double.NaN);
            Fail(Invariant($"flight: no impact after {flight.TimeoutSeconds:F0} s (last AGL {_lastSample?.AglM ?? double.NaN:F0} m, speed {_lastSample?.SpeedMps ?? double.NaN:F0} m/s)"));
            return;
        }

        if (sample.Lost || _host.IsCaptureActive)
            return;
        foreach (FlightShot shot in flight.Shots)
        {
            if (shot.AfterImpact || _flightShotsTaken.Contains(shot.Name) || !(sample.AglM < shot.AglBelowM))
                continue;
            _flightShotsTaken.Add(shot.Name);
            StartFlightShot(shot, sample);
            return;
        }
    }

    /// <summary>Reads new predictor telemetry and logs what is notable, plus any change of the predictor's status line.</summary>
    private void PumpPredictor()
    {
        foreach (string line in _digest.Add(_host.ReadPredictorTelemetry()))
            Log(DriverLogLevel.Info, line);
        string status = _host.PredictorStatus;
        if (status != _lastPredictorStatus)
        {
            Log(DriverLogLevel.Info, $"predictor status: {status}");
            _lastPredictorStatus = status;
        }
    }

    private void LogFlightStatus(VehicleSample sample, double wall)
    {
        string vertical = "";
        if (_lastStatusSample is { } prev && sample.SimTime > prev.SimTime)
            vertical = Invariant($" (vertical {(sample.AltitudeM - prev.AltitudeM) / (sample.SimTime - prev.SimTime):F0} m/s)");
        _lastStatusSample = sample;
        Log(DriverLogLevel.Info, Invariant(
            $"flight: +{wall - _flightStartWall:F0} s wall, sim +{sample.SimTime - _result.Flight!.LaunchSimTime:F1} s: {sample.Latitude:F5},{sample.Longitude:F5} alt {sample.AltitudeM:F0} m, AGL {sample.AglM:F0} m, speed {sample.SpeedMps:F0} m/s{vertical}, accel {sample.AccelerationMps2:F1} m/s2"));
        Log(DriverLogLevel.Info, $"flight: predictor '{_host.PredictorStatus}'; telemetry: {_digest.Summary(sample.SimTime)}");
    }

    /// <summary>Final read of the telemetry; records the predictor's view of the flight in the result and the log.</summary>
    private void ConcludePredictor(double latitude, double longitude)
    {
        PumpPredictor();
        double error = _digest.LastPlanErrorKm(latitude, longitude);
        PredictorDigest.PlanRecord? first = _digest.FirstPlan, last = _digest.LastPlan;
        _result.Flight!.Predictor = new PredictorReport
        {
            Status = _host.PredictorStatus,
            TelemetryLines = _digest.Lines,
            Counts = new Dictionary<string, int>(_digest.Counts),
            FirstPlan = first is null ? null : Invariant($"#{first.Seq} {first.Outcome} at sim {first.Sim:F1}: impact {first.ImpactLat:F5},{first.ImpactLon:F5}"),
            LastPlan = last is null ? null : Invariant($"#{last.Seq} {last.Outcome} at sim {last.Sim:F1}: impact {last.ImpactLat:F5},{last.ImpactLon:F5}, T {last.ImpactTime:F1}"),
            Summary = _digest.Summary(_host.SimTimeSeconds),
            LastPlanErrorKm = double.IsFinite(error) ? error : null,
            ImpactRecord = _digest.ImpactLine,
        };
        string errorText = double.IsFinite(error) ? Invariant($"last plan missed the end point by {error:F3} km") : "no plan to compare with the end point";
        Log(DriverLogLevel.Info, $"flight: predictor at the end: '{_host.PredictorStatus}'; {errorText}; telemetry: {_digest.Summary(_host.SimTimeSeconds)}");
        if (_digest.Lines == 0)
            Note("flight: no predictor telemetry was read (predictTelemetry off, the predictor never ran, or the file was not found; see the log)",
                DriverLogLevel.Info);
    }

    /// <summary>A screenshot of whatever the flight camera shows now; the flight carries on meanwhile.</summary>
    private void StartFlightShot(FlightShot shot, VehicleSample at)
    {
        var pose = new Pose(shot.Name, at.Latitude, at.Longitude, Math.Max(0.5, at.AglM), 0, -90, AltitudeReference.Terrain);
        _poses.Add(pose);
        _poseIndex = _poses.Count - 1;
        _inFlightShot = true;
        _shotWarmFrames = shot.WarmFrames;
        _requestAttempts = 0;
        _shot = new ShotRecord
        {
            Pose = shot.Name,
            Index = _poseIndex,
            Latitude = at.Latitude,
            Longitude = at.Longitude,
            RequestedAltitudeM = at.AglM,
            AltitudeReference = "vehicle-agl",
        };
        _result.Shots.Add(_shot);
        Log(DriverLogLevel.Info, Invariant($"flight shot '{shot.Name}' at AGL {at.AglM:F0} m"));
        Enter(Phase.RequestShot);
    }

    /// <summary>A pose relative to the impact point, through the normal place/settle/shot steps.</summary>
    private void StartImpactShot(FlightShot shot)
    {
        ImpactReport impact = _result.Flight!.Impact!;
        _poses.Add(new Pose(shot.Name, impact.Latitude, impact.Longitude, shot.RelativeAltM, shot.RelativeHeading, shot.RelativePitch,
            AltitudeReference.Terrain));
        int index = _poses.Count - 1;
        StartPose(index);
        _shotWarmFrames = shot.WarmFrames;
    }

    private void Fail(string reason, bool requestExit = true)
    {
        _result.Error = reason;
        Log(DriverLogLevel.Error, reason);
        Finish(requestExit);
    }

    private void Finish(bool requestExit = true)
    {
        if (_result.Error is null && _overBudget.Count > 0)
            _result.Error = string.Join("; ", _overBudget);
        bool allShots = _result.Shots.Count == _result.ShotsPlanned && _result.Shots.All(s => s.Ok);
        _result.Status = _result.Error is null && allShots ? "ok" : "failed";
        // Keep the step a failed run stopped in: it is the first thing to read after a failure.
        _result.Step = _result.Error is null ? "done" : $"done (failed in '{_result.Step}')";
        _phase = Phase.Done;
        Log(_result.Status == "ok" ? DriverLogLevel.Info : DriverLogLevel.Error,
            $"finished: {_result.Status}, {_result.Shots.Count(s => s.Ok)}/{_result.ShotsPlanned} screenshot(s)");
        WriteProgress();
        if (_keepOpen)
            Log(DriverLogLevel.Info, "keep-open set: leaving the game running");
        else if (requestExit)
            _host.RequestExit(_result.Status == "ok" ? 0 : 1);
    }

    private void Enter(Phase phase)
    {
        _phase = phase;
        _phaseFrames = 0;
        _phaseStartWall = _host.WallSeconds;
        _nextHeartbeatWall = _phaseStartWall + HeartbeatSeconds;
        _result.Step = StepName(phase);
        _result.StepStartedWallSeconds = _phaseStartWall;
        Log(DriverLogLevel.Info, $"step: {_result.Step}");
        WriteProgress();
    }

    private string StepName(Phase phase)
    {
        string pose = _poseIndex >= 0 && _poseIndex < _poses.Count
            ? $"pose {_poseIndex + 1}/{_result.ShotsPlanned} '{CurrentPose.Name}'"
            : "";
        return phase switch
        {
            Phase.WaitForGame => "wait for game",
            Phase.WaitAfterSave => $"load save '{_scenario.Save}'",
            Phase.SunPlan => "sun: measure",
            Phase.SunWarping => $"sun: warp {_sunIterations}",
            Phase.PlacePose => $"{pose}: place camera",
            Phase.Settle => $"{pose}: settle",
            Phase.Sweep => $"{pose}: sweep",
            Phase.RequestShot => $"{pose}: request screenshot",
            Phase.WaitCapture => $"{pose}: capture",
            Phase.WaitFile => $"{pose}: wait for file",
            Phase.FlightSpawn => _spawnIndex >= 0 && _spawnIndex < _spawn.Vehicles.Count
                ? $"flight: spawn {_spawnIndex + 1}/{_spawn.Vehicles.Count} '{_spawn.Vehicles[_spawnIndex]}'"
                : "flight: spawn",
            Phase.FlightLaunch => _launchAttempts > 1 ? $"flight: launch (attempt {_launchAttempts})" : "flight: launch",
            Phase.FlightFly => "flight: fly",
            _ => "done",
        };
    }

    private void WriteProgress()
    {
        _result.WallSeconds = _host.WallSeconds;
        _host.WriteResult(_result);
    }

    private void Note(string text, DriverLogLevel level = DriverLogLevel.Warning)
    {
        _result.Notes.Add(text);
        Log(level, text);
    }

    private void Log(DriverLogLevel level, string message)
    {
        if (_result.Log.Count < MaxLogLines)
            _result.Log.Add(Invariant($"[{_host.WallSeconds,8:F1}s] {level}: {message}"));
        else if (_result.Log.Count == MaxLogLines)
            _result.Log.Add("(log truncated; the game log has the rest)");
        _host.Log(level, message);
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

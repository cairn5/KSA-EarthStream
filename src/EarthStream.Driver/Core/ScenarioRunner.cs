using System.Globalization;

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
        RequestShot,
        WaitCapture,
        WaitFile,
        FlightLaunch,
        FlightFly,
        Done,
    }

    /// <summary>Seconds between heartbeat log lines (and result rewrites) while one step waits.</summary>
    public const double HeartbeatSeconds = 10.0;

    /// <summary>The in-file log is capped so a long hang cannot grow the result without bound.</summary>
    private const int MaxLogLines = 2000;

    private const int MaxRequestAttempts = 3;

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
    private readonly Queue<FlightShot> _impactShots = new();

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
            case Phase.RequestShot: TickRequestShot(); break;
            case Phase.WaitCapture: TickWaitCapture(); break;
            case Phase.WaitFile: TickWaitFile(); break;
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
        if (_phaseFrames >= Timing.SettleFrames)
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
        _flown = true;
        _poseIndex = _poses.Count - 1;
        Enter(Phase.FlightLaunch);
        FlightStart s = flight.Start;
        Log(DriverLogLevel.Info, Invariant(
            $"flight: launching at {s.Latitude:F5},{s.Longitude:F5} alt {s.AltitudeM:F0} m, ENU velocity ({s.East:F1}, {s.North:F1}, {s.Up:F1}) m/s; camera {flight.Camera.Mode.ToString().ToLowerInvariant()}"));
        _vehicleId = _host.LaunchVehicle(_scenario.Body, s);
        FlightReport report = _result.Flight!;
        if (_vehicleId == null)
        {
            report.Outcome = "launch-failed";
            Fail("flight: the vehicle could not be launched (see the game log)");
            return;
        }
        report.VehicleId = _vehicleId;
        report.LaunchSimTime = _host.SimTimeSeconds;
        report.Outcome = "flying";
        if (flight.Camera.Mode == FlightCameraMode.Pose)
            _altitude = _host.ResolveAltitude(_scenario.Body, flight.Camera.Pose!);
    }

    private void TickFlightLaunch()
    {
        FlightSpec flight = _scenario.Flight!;
        if (flight.Camera.Mode == FlightCameraMode.Pose)
            _host.ApplyPose(_scenario.Body, flight.Camera.Pose!, _altitude.DatumAltitudeM, first: _phaseFrames == 1, moveVehicle: false);
        else if (_phaseFrames == 1)
            _host.FollowVehicle();
        if (_phaseFrames < Timing.HoldFrames)
            return;
        _flightStartWall = _host.WallSeconds;
        _nextTrackWall = _flightStartWall;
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
        if (!sample.Lost)
        {
            if (wall >= _nextTrackWall)
            {
                _nextTrackWall = wall + 1.0 / flight.TrackHz;
                report.Track.Add(new TrackPoint(sample.SimTime, wall, sample.Latitude, sample.Longitude, sample.AltitudeM, sample.AglM,
                    sample.SpeedMps, sample.AccelerationMps2));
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
            };
            report.Outcome = "impact";
            Log(DriverLogLevel.Info, Invariant(
                $"flight: impact ({report.Impact.How}) at {at.Latitude:F5},{at.Longitude:F5} after {wall - _flightStartWall:F0} s wall, {report.Track.Count} track points"));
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
            Fail(Invariant($"flight: no impact after {flight.TimeoutSeconds:F0} s (last AGL {_lastSample?.AglM ?? double.NaN:F0} m)"));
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
            Phase.RequestShot => $"{pose}: request screenshot",
            Phase.WaitCapture => $"{pose}: capture",
            Phase.WaitFile => $"{pose}: wait for file",
            Phase.FlightLaunch => "flight: launch",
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

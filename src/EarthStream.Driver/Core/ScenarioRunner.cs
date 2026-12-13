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
        Done,
    }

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
    private int _readyFrames;
    private int _sunIterations;
    private int _poseIndex = -1;
    private PoseAltitude _altitude;
    private ShotRecord? _shot;
    private HashSet<string> _screenshotsBefore = new(StringComparer.OrdinalIgnoreCase);
    private int _requestAttempts;

    public ScenarioRunner(Scenario scenario, IGameHost host, string outputDir, bool keepOpen)
    {
        _scenario = scenario;
        _host = host;
        _outputDir = outputDir;
        _keepOpen = keepOpen;
        _result = new DriverResult { Scenario = scenario.Name };
        _phaseStartWall = host.WallSeconds;
        Log(DriverLogLevel.Info, $"scenario '{scenario.Name}': {scenario.Poses.Count} pose(s), output {outputDir}");
    }

    public bool IsDone => _phase == Phase.Done;

    public DriverResult Result => _result;

    private Pose CurrentPose => _scenario.Poses[_poseIndex];

    private DriverTiming Timing => _scenario.Timing;

    private double PhaseSeconds => _host.WallSeconds - _phaseStartWall;

    /// <summary>Advances the run by one game frame.</summary>
    public void Tick()
    {
        if (_phase == Phase.Done)
            return;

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
        }
    }

    /// <summary>Ends the run as failed (used when the game throws inside a tick).</summary>
    public void Abort(string reason)
    {
        if (_phase != Phase.Done)
            Fail(reason);
    }

    private void TickWaitForGame()
    {
        if (!_host.IsGameReady(_scenario.Body))
        {
            _readyFrames = 0;
            if (PhaseSeconds > Timing.BootTimeoutSeconds)
                Fail($"game not ready after {Timing.BootTimeoutSeconds:F0} s (is '{_scenario.Body}' in the current system?)");
            return;
        }

        // Count frames since the game became ready, so terrain and the default camera can settle.
        if (++_readyFrames < Timing.BootFrames)
            return;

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
            Fail($"save '{_scenario.Save}' not ready after {Timing.BootTimeoutSeconds:F0} s");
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

        SunGeometry? geometry = _host.GetSunGeometry(_scenario.Body, sun.Latitude, sun.Longitude);
        if (geometry is null)
        {
            Note("no sun or body for the sun target; keeping the current time of day");
            StartPose(0);
            return;
        }

        SunWarpPlan plan = SunMath.PlanWarp(geometry.Value, sun);
        _result.SunElevationStartDeg ??= plan.CurrentElevationDeg;
        _result.SunElevationAfterWarpDeg = plan.CurrentElevationDeg;

        if (!plan.Reachable)
        {
            Note($"sun target skipped: {plan.Note}");
            StartPose(0);
            return;
        }
        // Out-of-range targets fall back to noon or midnight; say so once in the result.
        if (plan.UsesFallback && !_result.Notes.Contains(plan.Note))
            Note(plan.Note);

        if (plan.Reached)
        {
            Log(DriverLogLevel.Info, Invariant($"sun at {plan.CurrentElevationDeg:F2} deg (target {sun.ElevationDeg:F1}, {plan.Note})"));
            StartPose(0);
            return;
        }
        if (_sunIterations >= sun.MaxIterations)
        {
            Note(Invariant($"sun warp did not converge after {_sunIterations} warp(s); sun at {plan.CurrentElevationDeg:F2} deg"));
            StartPose(0);
            return;
        }

        _sunIterations++;
        _result.WarpedSeconds += plan.WaitSeconds;
        Log(DriverLogLevel.Info, Invariant(
            $"sun at {plan.CurrentElevationDeg:F2} deg (hour angle {plan.HourAngleDeg:F1}); warping {plan.WaitSeconds:F0} s toward {sun.ElevationDeg:F1} deg {sun.Phase}"));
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
            {
                Note($"time warp still running after {Timing.WarpTimeoutSeconds:F0} s; continuing with the light as it is");
                StartPose(0);
            }
            return;
        }
        // Re-measure: declination drift and the solar/sidereal day difference leave a small error.
        Enter(Phase.SunPlan);
    }

    private void StartPose(int index)
    {
        if (index >= _scenario.Poses.Count)
        {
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
            $"pose {index + 1}/{_scenario.Poses.Count} '{pose.Name}': {pose.Latitude:F5},{pose.Longitude:F5} alt {pose.Altitude:F1} m {_shot.AltitudeReference} (camera datum alt {_altitude.DatumAltitudeM:F1} m), heading {pose.Heading:F0}, pitch {pose.Pitch:F1}"));
        Enter(Phase.PlacePose);
    }

    private void TickPlacePose()
    {
        // The first apply switches to the free camera; the following ones re-assert the pose so the
        // camera controller cannot drift it while the scene settles after the jump.
        bool first = _phaseFrames == 1;
        _host.ApplyPose(_scenario.Body, CurrentPose, _altitude.DatumAltitudeM, first, first && _scenario.MoveVehicle);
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
        shot.CameraOffsetM = _host.CameraOffsetM(_scenario.Body, CurrentPose, _altitude.DatumAltitudeM);
        shot.SimTimeSeconds = _host.SimTimeSeconds;
        shot.WallSeconds = _host.WallSeconds;
        if (_host.GetSunGeometry(_scenario.Body, CurrentPose.Latitude, CurrentPose.Longitude) is { } g)
            shot.SunElevationDeg = SunMath.ElevationDeg(g);

        string command = PoseMath.ScreenshotCommand(Timing.ScreenshotScale, PoseMath.BuildScreenshotFlags(Timing.ScreenshotFlags, Timing.WarmFrames));
        bool accepted = _host.RequestScreenshot(command);
        // ScreenshotCapture.Request flips to active synchronously, so "not active" means it refused.
        if (!accepted || !_host.IsCaptureActive)
        {
            if (++_requestAttempts >= MaxRequestAttempts)
                FailShot($"'{command}' was rejected {MaxRequestAttempts} times (see the game log)");
            return;
        }

        if (double.IsFinite(shot.CameraOffsetM) && shot.CameraOffsetM > 1.0)
            Note(Invariant($"pose '{CurrentPose.Name}': camera is {shot.CameraOffsetM:F1} m from the requested position at capture"));
        Log(DriverLogLevel.Info, $"requested '{command}'");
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
            Log(DriverLogLevel.Info, $"saved {destination}");
            StartPose(_poseIndex + 1);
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
        StartPose(_poseIndex + 1);
    }

    private void Fail(string reason)
    {
        _result.Error = reason;
        Log(DriverLogLevel.Error, reason);
        Finish();
    }

    private void Finish()
    {
        bool allShots = _result.Shots.Count == _scenario.Poses.Count && _result.Shots.All(s => s.Ok);
        _result.Status = _result.Error is null && allShots ? "ok" : "failed";
        Log(_result.Status == "ok" ? DriverLogLevel.Info : DriverLogLevel.Error,
            $"finished: {_result.Status}, {_result.Shots.Count(s => s.Ok)}/{_scenario.Poses.Count} screenshot(s)");
        _host.WriteResult(_result);
        _phase = Phase.Done;
        if (_keepOpen)
            Log(DriverLogLevel.Info, "keep-open set: leaving the game running");
        else
            _host.RequestExit(_result.Status == "ok" ? 0 : 1);
    }

    private void Enter(Phase phase)
    {
        _phase = phase;
        _phaseFrames = 0;
        _phaseStartWall = _host.WallSeconds;
    }

    private void Note(string text)
    {
        _result.Notes.Add(text);
        Log(DriverLogLevel.Warning, text);
    }

    private void Log(DriverLogLevel level, string message)
    {
        _result.Log.Add(Invariant($"[{_host.WallSeconds,8:F1}s] {level}: {message}"));
        _host.Log(level, message);
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

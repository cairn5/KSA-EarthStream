using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

/// <summary>
/// A scripted stand-in for the game: frames advance a clock, captures take a few frames, the PNG
/// appears a little later and is "locked" on the first move attempt, and the sun follows the
/// textbook hour-angle model so warps can be checked end to end.
/// </summary>
internal sealed class FakeGameHost : IGameHost
{
    private const double FrameSeconds = 1.0 / 60.0;
    private const double Latitude = 25.9967;
    private const double Declination = 10.0;

    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase) { @"C:\shots\old.png" };
    private int _captureFramesLeft;
    private int _fileDelayFrames = -1;
    private int _locksLeft;
    private int _warpFramesLeft;
    private double _pendingWarp;
    private int _shotCounter;

    public int Frame { get; private set; }
    public double WallSeconds { get; private set; }
    public double SimTimeSeconds { get; private set; }

    /// <summary>Hour angle of the sun at the site at sim time 0, in degrees.</summary>
    public double StartHourAngleDeg { get; set; } = -150.0;

    public int ReadyAtFrame { get; set; } = 10;
    public bool NeverReady { get; set; }
    public bool RejectScreenshots { get; set; }
    public bool NeverSaveFiles { get; set; }
    public bool AnyPopupOpen { get; set; }

    /// <summary>Sim time stands still (a paused game).</summary>
    public bool Paused { get; set; }

    /// <summary>Warps take this many frames to finish.</summary>
    public int WarpFrames { get; set; } = 5;

    /// <summary>Added to every warp's length, to model a warp that stops late.</summary>
    public double WarpOvershootSeconds { get; set; }

    /// <summary>JSON of every result write, in order: the partial reports a timeout would leave behind.</summary>
    public List<string> Writes { get; } = [];

    public List<(string Pose, bool First, bool MoveVehicle)> Applies { get; } = [];
    public List<(string From, string To)> Moves { get; } = [];
    public List<string> Commands { get; } = [];
    public List<double> Warps { get; } = [];
    public List<string> Saves { get; } = [];
    public List<string> Messages { get; } = [];
    public DriverResult? Written { get; private set; }
    public int? ExitCode { get; private set; }

    /// <summary>Advances the fake game by one frame (call before each runner tick).</summary>
    public void Step()
    {
        Frame++;
        WallSeconds += FrameSeconds;
        if (!Paused)
            SimTimeSeconds += FrameSeconds;

        if (_warpFramesLeft > 0 && --_warpFramesLeft == 0)
        {
            SimTimeSeconds += _pendingWarp;
            _pendingWarp = 0;
        }
        if (_captureFramesLeft > 0 && --_captureFramesLeft == 0 && !NeverSaveFiles)
            _fileDelayFrames = 2;
        if (_spawnFramesLeft > 0 && --_spawnFramesLeft == 0)
        {
            ControlledVehicleId = _pendingSpawn;
            _pendingSpawn = null;
        }
        if (_fileDelayFrames > 0 && --_fileDelayFrames == 0)
        {
            _files.Add($@"C:\shots\ksa_{++_shotCounter:000}.png");
            _locksLeft = 1;
        }
    }

    public bool IsGameReady(string body) => !NeverReady && body == "Earth" && Frame >= ReadyAtFrame;

    public void LoadSave(string saveName) => Saves.Add(saveName);

    public PoseAltitude ResolveAltitude(string body, Pose pose)
        => new(PoseMath.DatumAltitude(pose.AltitudeReference, pose.Altitude, 65.0, 0.0), 65.0, 0.0);

    public void ApplyPose(string body, Pose pose, double datumAltitudeM, bool first, bool moveVehicle)
        => Applies.Add((pose.Name, first, moveVehicle));

    public double CameraOffsetM(string body, Pose pose, double datumAltitudeM) => 0.01;

    public SunGeometry? GetSunGeometry(string body, double latitude, double longitude)
    {
        double hour = StartHourAngleDeg + SimTimeSeconds / 86400.0 * 360.0;
        return SunMathTests.Site(Latitude, Declination, hour);
    }

    public void WarpForward(double seconds)
    {
        Warps.Add(seconds);
        _pendingWarp = seconds + WarpOvershootSeconds;
        _warpFramesLeft = WarpFrames;
    }

    public bool IsWarping => _warpFramesLeft > 0;

    public bool RequestScreenshot(string command)
    {
        Commands.Add(command);
        if (RejectScreenshots)
            return false;
        _captureFramesLeft = 4;
        return true;
    }

    public bool IsCaptureActive => _captureFramesLeft > 0;

    public IReadOnlyCollection<string> ListScreenshots() => _files.ToList();

    public bool TryMoveFinishedScreenshot(string source, string destination)
    {
        if (_locksLeft > 0)
        {
            _locksLeft--;
            return false;
        }
        _files.Remove(source);
        Moves.Add((source, destination));
        return true;
    }

    public string DescribeState(string body) => $"fake frame={Frame} ready={IsGameReady(body)}";

    public void WriteResult(DriverResult result)
    {
        Written = result;
        Writes.Add(result.ToJson());
    }

    public void RequestExit(int exitCode) => ExitCode = exitCode;

    // ---- flight: a straight vertical fall at a constant speed, so the tests know when each AGL comes ----

    /// <summary>Metres per sim second the fake vehicle falls.</summary>
    public double FallSpeed { get; set; } = 3000;

    /// <summary>The vehicle is destroyed (control moves away) at this AGL instead of touching down.</summary>
    public double? LoseVehicleBelowAgl { get; set; }
    public bool RefuseLaunch { get; set; }
    public List<FlightStart> Launches { get; } = [];
    public int Follows { get; private set; }
    private double _launchSim = double.NaN;
    private FlightStart? _start;

    public string? LaunchVehicle(string body, FlightStart start)
    {
        Launches.Add(start);
        if (RefuseLaunch || ControlledVehicleId == null)
            return null;
        if (IgnoreTeleports > 0)
        {
            IgnoreTeleports--;
            return ControlledVehicleId;
        }
        _start = start;
        _launchSim = SimTimeSeconds;
        return ControlledVehicleId;
    }

    public VehicleSample SampleVehicle(string body, string vehicleId)
    {
        if (ControlledVehicleId == null || ControlledVehicleId != vehicleId)
            return new VehicleSample(SimTimeSeconds, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, Lost: true);
        if (_start is not { } s)
            return new VehicleSample(SimTimeSeconds, 25.99, -97.16, 65.0, 0.0, 0.0, 9.8, Lost: false); // still on the pad
        double alt = Math.Max(0, s.AltitudeM - FallSpeed * (SimTimeSeconds - _launchSim));
        double agl = Math.Max(0, alt - 65.0);
        bool lost = LoseVehicleBelowAgl is { } below && agl < below;
        return new VehicleSample(SimTimeSeconds, s.Latitude, s.Longitude, alt, agl, FallSpeed, 9.8, lost);
    }

    // ---- spawn: the sandbox may start without a vehicle ----

    /// <summary>The controlled vehicle; null models the test profile's empty sandbox.</summary>
    public string? ControlledVehicleId { get; set; } = "fake-vehicle";

    /// <summary>Saves the fake cannot build (SpawnVehicle refuses them).</summary>
    public HashSet<string> RefuseSaves { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Saves that are queued but never appear (the game dropped the creation).</summary>
    public HashSet<string> NeverAppear { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Frames between a queued spawn and the vehicle taking control.</summary>
    public int SpawnFrames { get; set; } = 2;

    /// <summary>Launch teleports the fake ignores (the vehicle stays on the pad) before it honours one.</summary>
    public int IgnoreTeleports { get; set; }

    public List<SpawnCandidate> Spawns { get; } = [];
    private int _spawnFramesLeft = -1;
    private string? _pendingSpawn;

    public SpawnResult SpawnVehicle(string body, FlightStart start, SpawnCandidate candidate)
    {
        Spawns.Add(candidate);
        if (RefuseSaves.Contains(candidate.Save))
            return new SpawnResult(false, null, $"no save '{candidate.Save}'");
        string id = SpawnMath.UniqueId(n => n == ControlledVehicleId || n == _pendingSpawn);
        if (!NeverAppear.Contains(candidate.Save))
        {
            _pendingSpawn = id;
            _spawnFramesLeft = SpawnFrames;
        }
        return new SpawnResult(true, id, $"fake {candidate}");
    }

    public string DescribeVehicle(string body) => $"fake vehicle={ControlledVehicleId ?? "none"}";

    public string PredictorStatus { get; set; } = "waiting for a vehicle that can reach the ground";

    /// <summary>Lines the next ReadPredictorTelemetry call returns.</summary>
    public List<string> PendingTelemetry { get; } = [];

    public IReadOnlyList<string> ReadPredictorTelemetry()
    {
        var lines = PendingTelemetry.ToList();
        PendingTelemetry.Clear();
        return lines;
    }

    /// <summary>EarthStream commands received, and the answers to give (by command; "idle" defaults to "true").</summary>
    public List<string> EarthStreamCommands { get; } = [];
    public Dictionary<string, Queue<string>> EarthStreamAnswers { get; } = new();

    public string EarthStreamCommand(string command)
    {
        EarthStreamCommands.Add(command);
        if (EarthStreamAnswers.TryGetValue(command, out var q) && q.Count > 0)
            return q.Count > 1 ? q.Dequeue() : q.Peek();
        return command switch { "idle" => "true", "status" => "on-demand on (fake)", _ => "started" };
    }

    public void FollowVehicle() => Follows++;

    public void Log(DriverLogLevel level, string message) => Messages.Add($"{level}: {message}");
}

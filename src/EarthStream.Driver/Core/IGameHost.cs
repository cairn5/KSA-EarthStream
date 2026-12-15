namespace EarthStream.Driver.Core;

/// <summary>The resolved camera altitude of one pose, kept for the result file.</summary>
public readonly record struct PoseAltitude(double DatumAltitudeM, double TerrainHeightM, double OceanLevelM);

/// <summary>
/// Everything the scenario runner needs from the game. The real implementation (KsaGameHost) wraps
/// KSA's APIs; the tests use a fake, so the whole state machine runs without the game.
/// All calls happen on the game's main thread, once per frame at most.
/// </summary>
public interface IGameHost
{
    /// <summary>Monotonic wall-clock seconds, for timeouts only (pacing uses frames).</summary>
    double WallSeconds { get; }

    /// <summary>Simulation time in seconds, recorded in the result.</summary>
    double SimTimeSeconds { get; }

    /// <summary>True once loading has finished and the named body exists in the current system.</summary>
    bool IsGameReady(string body);

    /// <summary>True while a modal popup or the changelog would sit over the scene.</summary>
    bool AnyPopupOpen { get; }

    /// <summary>
    /// One line of diagnostics for the log when a step waits a long time: load state, open popups,
    /// camera, controlled vehicle, sim time, pause and warp. Must never throw.
    /// </summary>
    string DescribeState(string body);

    void LoadSave(string saveName);

    /// <summary>Resolves the CameraPose altitude for <paramref name="pose"/> (terrain lookup when needed).</summary>
    PoseAltitude ResolveAltitude(string body, Pose pose);

    /// <summary>
    /// Places the camera. <paramref name="first"/> switches to the free camera and follows the body;
    /// later calls only re-assert position and rotation, the way the game's own pose tool holds a pose.
    /// </summary>
    void ApplyPose(string body, Pose pose, double datumAltitudeM, bool first, bool moveVehicle);

    /// <summary>Distance between the camera and where the pose put it, in metres (NaN if unknown).</summary>
    double CameraOffsetM(string body, Pose pose, double datumAltitudeM);

    /// <summary>Sun and site directions at a lat/lon, or null if the body or the sun is missing.</summary>
    SunGeometry? GetSunGeometry(string body, double latitude, double longitude);

    void WarpForward(double seconds);

    bool IsWarping { get; }

    /// <summary>Runs the game's 'screenshot' console command; false if the console rejected it.</summary>
    bool RequestScreenshot(string command);

    bool IsCaptureActive { get; }

    /// <summary>Full paths of the PNGs currently in the game's screenshot folder.</summary>
    IReadOnlyCollection<string> ListScreenshots();

    /// <summary>
    /// Moves a finished screenshot to <paramref name="destination"/>. Returns false (and leaves it in
    /// place) while the game is still writing it; the PNG is saved on a background task after the
    /// capture itself has finished.
    /// </summary>
    bool TryMoveFinishedScreenshot(string source, string destination);

    /// <summary>
    /// Writes driver-result.json atomically (temp file, then rename). Called after every step and
    /// shot while the run is going, so it must be cheap and must not throw.
    /// </summary>
    void WriteResult(DriverResult result);

    void RequestExit(int exitCode);

    /// <summary>
    /// Puts the controlled vehicle at <paramref name="start"/> in flight (not landed, not on rails). Returns the
    /// vehicle's id, or null with a reason in the log if it could not.
    /// </summary>
    string? LaunchVehicle(string body, FlightStart start);

    /// <summary>The launched vehicle now; <see cref="VehicleSample.Lost"/> once it is gone.</summary>
    VehicleSample SampleVehicle(string body, string vehicleId);

    /// <summary>Switches the main camera to follow the controlled vehicle (orbit camera, no control change).</summary>
    void FollowVehicle();

    /// <summary>The id of the vehicle the game controls now, or null (the empty sandbox).</summary>
    string? ControlledVehicleId { get; }

    /// <summary>
    /// Builds <paramref name="candidate"/> from a vehicle save and queues its creation at <paramref name="start"/> (the game
    /// applies it at its next input-event pass and gives it control). Never throws: a failure comes back as not queued,
    /// with the reason in <see cref="SpawnResult.Detail"/>.
    /// </summary>
    SpawnResult SpawnVehicle(string body, FlightStart start, SpawnCandidate candidate);

    /// <summary>One line about the controlled vehicle (id, parts, mass, position, speed, contact, physics). Must never throw.</summary>
    string DescribeVehicle(string body);

    /// <summary>The EarthStream predictor's status line, or a reason it cannot be read. Must never throw.</summary>
    string PredictorStatus { get; }

    /// <summary>Complete telemetry lines the predictor wrote since the last call (empty without a telemetry file). Must never throw.</summary>
    IReadOnlyList<string> ReadPredictorTelemetry();

    /// <summary>
    /// Runs an EarthStream on-demand command ("status", "idle", "delete:&lt;group&gt;|all", "offline:true|false") through the
    /// mod's own driver hook and returns its answer, or a reason it could not. Must never throw.
    /// </summary>
    string EarthStreamCommand(string command);

    void Log(DriverLogLevel level, string message);
}

public enum DriverLogLevel
{
    Info,
    Warning,
    Error,
}

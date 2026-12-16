namespace EarthStream.Driver.Core;

/// <summary>What a pose altitude is measured from.</summary>
public enum AltitudeReference
{
    /// <summary>Above the local surface: terrain, or the ocean surface where terrain is below it.</summary>
    Terrain,

    /// <summary>Above mean radius plus ocean level, which is what the game's CameraPose uses directly.</summary>
    Datum,
}

/// <summary>Which crossing of the target elevation to warp to.</summary>
public enum SunPhase
{
    /// <summary>Sun rising (east of the meridian).</summary>
    Morning,

    /// <summary>Sun setting (west of the meridian).</summary>
    Afternoon,
}

/// <summary>One camera placement and screenshot. Angles in degrees, altitude in metres.</summary>
/// <param name="EarthStreamCommand">
/// Optional EarthStream on-demand command run before the camera moves (the window buttons' code path), e.g.
/// "delete:worldcover", "delete:aerials", "delete:all", "offline:true". The answer goes into the log and the shot record.
/// </param>
/// <param name="WaitOnDemandIdleSeconds">
/// After the settle frames, keep waiting (up to this many seconds) until EarthStream's on-demand baking is idle
/// (nothing queued or baking, no delete running), so the shot shows the baked pages. 0 = do not wait.
/// </param>
/// <param name="Map">
/// The game's map view instead of the free camera, looking at the body: heading is the angle round it, pitch the angle
/// above its orbit's plane (-90 looks straight down on it) and altitude the distance to its centre. Latitude and longitude are not used.
/// </param>
/// <param name="OrbitM">
/// Above 0: the camera circles the point given by latitude, longitude and altitude from this many metres away and looks
/// at it, as the game's orbit camera does: heading and pitch are the way it looks. 0 = the camera is at the point itself.
/// </param>
public sealed record Pose(
    string Name,
    double Latitude,
    double Longitude,
    double Altitude,
    double Heading,
    double Pitch,
    AltitudeReference AltitudeReference,
    string? EarthStreamCommand = null,
    double WaitOnDemandIdleSeconds = 0,
    Sweep? Sweep = null,
    bool Map = false,
    double OrbitM = 0);

/// <summary>
/// Continuous camera motion from the pose to <see cref="To"/>, timed frame by frame, before the pose's screenshot (which
/// then shows the end). Latitude, longitude, heading and pitch run linearly, altitude geometrically. A longitude or
/// heading more than 180 degrees away takes the long way round, so a full turn can be written as heading + 360.
/// </summary>
/// <param name="Budget">Limits that fail the run when exceeded, or null to only measure.</param>
public sealed record Sweep(Pose To, double Seconds, FrameBudget? Budget = null);

/// <summary>Limits for EarthStream's own main-thread milliseconds per frame during a sweep.</summary>
public sealed record FrameBudget(double P50Ms, double P99Ms, double MaxMs);

/// <summary>What to do when the target elevation never occurs at the site on the current date.</summary>
public enum SunFallback
{
    /// <summary>
    /// Go to the closest light there is: local noon for a target above the day's peak, local
    /// midnight for one below the day's low. Recorded in the result as a fallback.
    /// </summary>
    Noon,

    /// <summary>Do not warp; keep the time of day the game started with.</summary>
    Keep,
}

/// <summary>Optional time-of-day target, reached by warping forward before the first pose.</summary>
/// <param name="ToleranceDeg">Elevation error accepted as "at target" when the phase is right.</param>
/// <param name="OvershootToleranceDeg">
/// When the sun has already passed the target in the requested phase, the largest elevation error
/// accepted instead of waiting for the next day's crossing.
/// </param>
public sealed record SunTarget(
    double ElevationDeg,
    SunPhase Phase,
    double Latitude,
    double Longitude,
    double ToleranceDeg,
    double SolarDaySeconds,
    int MaxIterations,
    double OvershootToleranceDeg = 2.0,
    SunFallback IfUnreachable = SunFallback.Noon);

/// <summary>Frame counts and wall-clock budgets of one run. Frames pace the game; seconds catch hangs.</summary>
public sealed record DriverTiming(
    int BootFrames,
    int HoldFrames,
    int SettleFrames,
    int WarmFrames,
    int ScreenshotScale,
    string ScreenshotFlags,
    double BootTimeoutSeconds,
    double StepTimeoutSeconds,
    double FileTimeoutSeconds,
    double WarpTimeoutSeconds)
{
    public static DriverTiming Default { get; } = new(
        BootFrames: 240,
        HoldFrames: 30,
        SettleFrames: 120,
        WarmFrames: 120,
        ScreenshotScale: 1,
        ScreenshotFlags: "",
        BootTimeoutSeconds: 200,
        StepTimeoutSeconds: 60,
        FileTimeoutSeconds: 30,
        WarpTimeoutSeconds: 90);
}

/// <summary>A named, scripted test: where to look, when, and how to pace it.</summary>
/// <param name="Flight">Optional: after the poses, launch the controlled vehicle and fly it down (research 07 §7.2).</param>
/// <param name="LogOnDemand">Record EarthStream's on-demand status line with every pose's shot.</param>
public sealed record Scenario(
    string Name,
    string Description,
    string Body,
    string? Save,
    SunTarget? Sun,
    bool MoveVehicle,
    DriverTiming Timing,
    IReadOnlyList<Pose> Poses,
    FlightSpec? Flight = null,
    bool LogOnDemand = false);

/// <summary>Where the flight starts: lat/lon in degrees, altitude above the datum, velocity ENU in the rotating frame (m/s).</summary>
public sealed record FlightStart(double Latitude, double Longitude, double AltitudeM, double East, double North, double Up);

public enum FlightCameraMode
{
    /// <summary>A fixed free-camera pose, held every frame (the observer of the prefetch gate).</summary>
    Pose,

    /// <summary>The game's orbit camera following the vehicle.</summary>
    Follow,
}

public sealed record FlightCamera(FlightCameraMode Mode, Pose? Pose);

/// <summary>
/// One screenshot of a flight: in flight when the vehicle first drops below <see cref="AglBelowM"/>, or after the
/// impact from a pose relative to the impact point (altitude above terrain, heading, pitch).
/// </summary>
public sealed record FlightShot(string Name, double? AglBelowM, bool AfterImpact, double RelativeAltM, double RelativeHeading,
    double RelativePitch, int? WarmFrames);

/// <param name="EndAglBelowM">The flight ends (impact) when the vehicle is below this height above the surface.</param>
/// <param name="EndOnVehicleLost">The flight also ends when the vehicle disappears (destroyed, control moved).</param>
/// <param name="Spawn">How to get a vehicle when the game has none (null: <see cref="VehicleSpawn.Default"/>).</param>
public sealed record FlightSpec(FlightStart Start, FlightCamera Camera, double TrackHz, double EndAglBelowM, bool EndOnVehicleLost,
    double TimeoutSeconds, IReadOnlyList<FlightShot> Shots, VehicleSpawn? Spawn = null);

/// <summary>When the flight creates its own vehicle.</summary>
public enum SpawnWhen
{
    /// <summary>Only when no vehicle is controlled (the test profile boots into an empty sandbox).</summary>
    IfNone,

    /// <summary>Always, even when a vehicle is controlled: every run flies the same vehicle.</summary>
    Always,

    /// <summary>Never: fly whatever is controlled, fail if nothing is.</summary>
    Never,
}

/// <summary>How much of a stock vehicle save to keep.</summary>
public enum SpawnTrim
{
    /// <summary>The whole save as the launch menu would launch it.</summary>
    Full,

    /// <summary>
    /// The root part plus only its small attachments (at most <see cref="SpawnMath.MaxCapsuleChildParts"/> parts each):
    /// for the stock Gemini7 that is the capsule, its IVA, the nose tank, the parachute bay and the docking port,
    /// without the service module and launcher below it.
    /// </summary>
    Capsule,
}

/// <summary>One vehicle to try: a save name (stock Content\Core\defaultvehicles first, then the profile's Vehicles) and a trim.</summary>
public sealed record SpawnCandidate(string Save, SpawnTrim Trim)
{
    public override string ToString() => Trim == SpawnTrim.Full ? Save : $"{Save}:{Trim.ToString().ToLowerInvariant()}";
}

/// <summary>The flight's own vehicle: when to create it, which saves to try in order, how long each may take to appear.</summary>
public sealed record VehicleSpawn(SpawnWhen When, IReadOnlyList<SpawnCandidate> Vehicles, double TimeoutSeconds)
{
    /// <summary>
    /// The stock Gemini7 capsule (aerodynamic, parachutes, five parts), then the full Gemini7 stack, then the stock
    /// Rocket (the same launcher), so a run still flies if the trim fails to build.
    /// </summary>
    public static VehicleSpawn Default { get; } = new(SpawnWhen.IfNone,
        [new SpawnCandidate("Gemini7", SpawnTrim.Capsule), new SpawnCandidate("Gemini7", SpawnTrim.Full), new SpawnCandidate("Rocket", SpawnTrim.Full)],
        20);
}

/// <summary>What the host did with one spawn request.</summary>
/// <param name="Queued">The creation was handed to the game; it takes effect at the next input-event pass.</param>
/// <param name="VehicleId">The id the new vehicle will have (unique in the system).</param>
/// <param name="Detail">Everything worth logging: save found where, parts kept and dropped, mass, state.</param>
public sealed record SpawnResult(bool Queued, string? VehicleId, string Detail);

/// <summary>One sample of the controlled vehicle (<see cref="IGameHost.SampleVehicle"/>).</summary>
/// <param name="Lost">The launched vehicle is gone (destroyed, or control moved to another vehicle or wreckage).</param>
public readonly record struct VehicleSample(double SimTime, double Latitude, double Longitude, double AltitudeM, double AglM,
    double SpeedMps, double AccelerationMps2, bool Lost);

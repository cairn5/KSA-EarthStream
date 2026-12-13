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
public sealed record Pose(
    string Name,
    double Latitude,
    double Longitude,
    double Altitude,
    double Heading,
    double Pitch,
    AltitudeReference AltitudeReference);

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
public sealed record Scenario(
    string Name,
    string Description,
    string Body,
    string? Save,
    SunTarget? Sun,
    bool MoveVehicle,
    DriverTiming Timing,
    IReadOnlyList<Pose> Poses,
    FlightSpec? Flight = null);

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
public sealed record FlightSpec(FlightStart Start, FlightCamera Camera, double TrackHz, double EndAglBelowM, bool EndOnVehicleLost,
    double TimeoutSeconds, IReadOnlyList<FlightShot> Shots);

/// <summary>One sample of the controlled vehicle (<see cref="IGameHost.SampleVehicle"/>).</summary>
/// <param name="Lost">The launched vehicle is gone (destroyed, or control moved to another vehicle or wreckage).</param>
public readonly record struct VehicleSample(double SimTime, double Latitude, double Longitude, double AltitudeM, double AglM,
    double SpeedMps, double AccelerationMps2, bool Lost);

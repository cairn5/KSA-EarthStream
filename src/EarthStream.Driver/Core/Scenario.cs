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
public sealed record Scenario(
    string Name,
    string Description,
    string Body,
    string? Save,
    SunTarget? Sun,
    bool MoveVehicle,
    DriverTiming Timing,
    IReadOnlyList<Pose> Poses);

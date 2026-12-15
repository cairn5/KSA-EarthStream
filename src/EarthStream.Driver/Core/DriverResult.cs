using System.Text.Json;
using System.Text.Json.Serialization;

namespace EarthStream.Driver.Core;

/// <summary>One pose's outcome.</summary>
public sealed class ShotRecord
{
    public required string Pose { get; init; }
    public required int Index { get; init; }
    public string? File { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double RequestedAltitudeM { get; init; }
    public string AltitudeReference { get; init; } = "";
    public double DatumAltitudeM { get; set; }
    public double TerrainHeightM { get; set; }
    public double CameraOffsetM { get; set; }

    /// <summary>Sun elevation measured at this pose's own lat/lon when the screenshot was requested.</summary>
    public double? SunElevationDeg { get; set; }

    public double SimTimeSeconds { get; set; }
    public double WallSeconds { get; set; }

    /// <summary>The pose's EarthStream command and its answer, if it had one.</summary>
    public string? EarthStreamCommand { get; set; }

    /// <summary>EarthStream's on-demand status line when the screenshot was requested (the window's counters).</summary>
    public string? OnDemandStatus { get; set; }

    /// <summary>Seconds spent waiting for the on-demand baking to go idle, and whether it did.</summary>
    public double? OnDemandWaitSeconds { get; set; }
    public bool? OnDemandIdle { get; set; }

    public SweepReport? Sweep { get; set; }
}

/// <summary>Frame times of a sweep. The driver times whole frames (with or without EarthStream); EarthStream reports its own share.</summary>
public sealed class SweepReport
{
    public double Seconds { get; set; }
    public int Frames { get; set; }
    public double FrameP50Ms { get; set; }
    public double FrameP99Ms { get; set; }
    public double FrameMaxMs { get; set; }

    /// <summary>Frames longer than both 25 ms and twice the median.</summary>
    public int Hitches { get; set; }

    /// <summary>EarthStream's capture, as it answered "probe:end"; null when it did not (stock, or safe mode).</summary>
    public JsonElement? EarthStream { get; set; }

    /// <summary>Which budget limits were exceeded; empty when within budget, null without a budget.</summary>
    public List<string>? OverBudget { get; set; }
}

/// <summary>
/// What the time-of-day step asked for and what it got. Elevations are measured in the game, at the
/// sun site (the first pose unless the scenario names another), after the last warp.
/// </summary>
public sealed class SunReport
{
    public double TargetDeg { get; init; }
    public string Phase { get; init; } = "";
    public double Latitude { get; init; }
    public double Longitude { get; init; }

    /// <summary>"noon" or "keep": what the scenario asked for if the target cannot be reached.</summary>
    public string IfUnreachable { get; init; } = "";

    public double? StartDeg { get; set; }

    /// <summary>Elevation after the sun step, measured, not planned.</summary>
    public double? AchievedDeg { get; set; }

    /// <summary>AchievedDeg minus TargetDeg.</summary>
    public double? ErrorDeg { get; set; }

    public double? HourAngleDeg { get; set; }

    /// <summary>Highest and lowest elevation the sun reaches at the site on the current date.</summary>
    public double? DayMaxDeg { get; set; }
    public double? DayMinDeg { get; set; }

    /// <summary>
    /// reached, overshoot-accepted, fallback-noon, fallback-midnight, kept-time, not-converged,
    /// warp-timeout, impossible, no-sun or pending.
    /// </summary>
    public string Outcome { get; set; } = "pending";

    /// <summary>"local noon" or "local midnight" when the target was out of range, else null.</summary>
    public string? Fallback { get; set; }

    public int Warps { get; set; }
    public double WarpedSeconds { get; set; }
}

/// <summary>One track point of a flight (research 07 §7.2).</summary>
public sealed record TrackPoint(double SimTime, double WallSeconds, double Latitude, double Longitude, double AltitudeM, double AglM,
    double SpeedMps, double AccelerationMps2);

/// <summary>Where and when a flight ended.</summary>
public sealed class ImpactReport
{
    public double SimTime { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }

    /// <summary>"agl" (below endWhen.aglBelowM) or "vehicle-lost" (then the last tracked position).</summary>
    public string How { get; init; } = "";

    /// <summary>Height above the surface of the last sample before the end: near 0 for a real impact, high for a loss in flight.</summary>
    public double LastAglM { get; init; }
    public double LastSpeedMps { get; init; }
}

/// <summary>One try at creating the flight's vehicle.</summary>
public sealed class SpawnAttempt
{
    public string Candidate { get; init; } = "";
    public string? VehicleId { get; init; }

    /// <summary>"queued", "refused" (the host could not build it), "controlled" (it appeared and took control) or "timeout".</summary>
    public string Outcome { get; set; } = "queued";
    public string Detail { get; init; } = "";
    public double WallSeconds { get; init; }

    /// <summary>Frames from the request until the game reported the vehicle as controlled.</summary>
    public int? FramesToControl { get; set; }
}

/// <summary>How the flight got its vehicle.</summary>
public sealed class SpawnReport
{
    /// <summary>"ifNone", "always" or "never".</summary>
    public string Policy { get; init; } = "";

    /// <summary>The vehicle the game controlled before the flight (null: none, the empty sandbox).</summary>
    public string? ExistingVehicle { get; init; }

    /// <summary>The vehicle that flew: a spawned one, or the existing one when no spawn was needed.</summary>
    public string? Vehicle { get; set; }
    public List<SpawnAttempt> Attempts { get; } = [];
}

/// <summary>The teleport check: where the vehicle was after the hold, against the requested start.</summary>
public sealed class LaunchCheck
{
    public int Attempts { get; set; }
    public double AltitudeM { get; set; }
    public double ErrorM { get; set; }
    public double SpeedMps { get; set; }

    /// <summary>"ok", "off-target" (continued anyway after the last attempt) or "lost".</summary>
    public string Outcome { get; set; } = "";
}

/// <summary>What the EarthStream predictor reported during the flight (from its status and telemetry file).</summary>
public sealed class PredictorReport
{
    public string? Status { get; set; }
    public int TelemetryLines { get; set; }
    public Dictionary<string, int> Counts { get; set; } = [];
    public string? FirstPlan { get; set; }
    public string? LastPlan { get; set; }
    public string? Summary { get; set; }

    /// <summary>Distance between the last plan's impact point and the actual impact, km.</summary>
    public double? LastPlanErrorKm { get; set; }
    public string? ImpactRecord { get; set; }
}

/// <summary>The flight part of a run.</summary>
public sealed class FlightReport
{
    public string? VehicleId { get; set; }
    public double LaunchSimTime { get; set; }

    /// <summary>"pending", "spawning", "flying", "impact", "timeout", "spawn-failed" or "launch-failed".</summary>
    public string Outcome { get; set; } = "pending";
    public SpawnReport? Spawn { get; set; }
    public LaunchCheck? Launch { get; set; }
    public ImpactReport? Impact { get; set; }
    public PredictorReport? Predictor { get; set; }
    public List<TrackPoint> Track { get; } = [];
}

/// <summary>
/// What the driver reports back to run-windowed.ps1. StarMap discards the game's exit code, so this
/// file, not the process exit code, is how a run says whether it worked. It is rewritten (temp file
/// plus rename) after every step and shot, so a run that times out still leaves the data it got.
/// </summary>
public sealed class DriverResult
{
    public const string FileName = "driver-result.json";

    public required string Scenario { get; init; }

    /// <summary>"running", "ok" or "failed".</summary>
    public string Status { get; set; } = "running";

    public string? Error { get; set; }

    /// <summary>The step the driver is in (or finished in), e.g. "pose 2/4 'x': settle".</summary>
    public string Step { get; set; } = "starting";

    /// <summary>Driver wall-clock seconds when the current step began.</summary>
    public double StepStartedWallSeconds { get; set; }

    /// <summary>Driver wall-clock seconds at the last write; with UpdatedUtc this shows whether the game still runs frames.</summary>
    public double WallSeconds { get; set; }

    /// <summary>UTC time of the last write, set by the host.</summary>
    public string? UpdatedUtc { get; set; }

    public int ShotsPlanned { get; set; }

    /// <summary>Last game-state description from a heartbeat (loaded, popups, camera, sim time).</summary>
    public string? GameState { get; set; }

    public SunReport? Sun { get; set; }

    public FlightReport? Flight { get; set; }

    public double? SunElevationStartDeg { get; set; }
    public double? SunElevationAfterWarpDeg { get; set; }
    public double WarpedSeconds { get; set; }
    public List<ShotRecord> Shots { get; } = [];
    public List<string> Notes { get; } = [];
    public List<string> Log { get; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // NaN (e.g. an unknown camera offset) must not make the whole report unserialisable.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

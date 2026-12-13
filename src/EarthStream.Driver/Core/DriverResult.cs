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

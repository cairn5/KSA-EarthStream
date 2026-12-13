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
    public double? SunElevationDeg { get; set; }
    public double SimTimeSeconds { get; set; }
    public double WallSeconds { get; set; }
}

/// <summary>
/// What the driver reports back to run-windowed.ps1. StarMap discards the game's exit code, so this
/// file, not the process exit code, is how a run says whether it worked.
/// </summary>
public sealed class DriverResult
{
    public const string FileName = "driver-result.json";

    public required string Scenario { get; init; }

    /// <summary>"running", "ok" or "failed".</summary>
    public string Status { get; set; } = "running";

    public string? Error { get; set; }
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

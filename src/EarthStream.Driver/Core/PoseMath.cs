using System.Globalization;

namespace EarthStream.Driver.Core;

/// <summary>Small pure helpers for poses, screenshot commands and file names.</summary>
public static class PoseMath
{
    /// <summary>
    /// The game's CameraPose builds the view with LookAtRotation(forward, up). At exactly +-90 deg
    /// forward is parallel to up and the rotation is undefined, so "nadir" is taken a hair off it.
    /// </summary>
    public const double MaxAbsPitchDeg = 89.9;

    public static double SafePitch(double pitchDeg) => Math.Clamp(pitchDeg, -MaxAbsPitchDeg, MaxAbsPitchDeg);

    /// <summary>
    /// Converts a pose altitude into the value CameraPose expects, which is measured from mean radius
    /// plus ocean level. For <see cref="AltitudeReference.Terrain"/> the ground is the terrain, or the
    /// ocean surface where terrain lies below it, so a "30 m" pose never ends up underground or underwater.
    /// </summary>
    /// <param name="terrainHeightM">Terrain height above mean radius at the pose.</param>
    /// <param name="oceanLevelM">Ocean level above mean radius (0 for a body without ocean).</param>
    public static double DatumAltitude(AltitudeReference reference, double altitudeM, double terrainHeightM, double oceanLevelM)
    {
        if (reference == AltitudeReference.Datum)
            return altitudeM;
        double surface = Math.Max(terrainHeightM, oceanLevelM);
        return surface - oceanLevelM + altitudeM;
    }

    /// <summary>The camera a fraction <paramref name="t"/> (0..1) of the way along a sweep, and its datum altitude.</summary>
    public static (Pose Pose, double DatumAltitudeM) Along(Pose start, double fromDatumM, Pose to, double toDatumM, double t)
    {
        t = Math.Clamp(t, 0, 1);
        double Mix(double a, double b) => a + (b - a) * t;
        double datum = fromDatumM > 1 && toDatumM > 1 ? fromDatumM * Math.Pow(toDatumM / fromDatumM, t) : Mix(fromDatumM, toDatumM);
        double lon = Mix(start.Longitude, to.Longitude);
        Pose pose = start with
        {
            Latitude = Mix(start.Latitude, to.Latitude),
            Longitude = lon - 360.0 * Math.Floor((lon + 180.0) / 360.0),
            Heading = Mix(start.Heading, to.Heading),
            Pitch = Mix(start.Pitch, to.Pitch),
            OrbitM = Mix(start.OrbitM, to.OrbitM),
        };
        return (pose, datum);
    }

    /// <summary>Where the camera stands for a pose that circles its point (<see cref="Pose.OrbitM"/>), on a sphere of <paramref name="radiusM"/>.</summary>
    public static (Pose Pose, double DatumAltitudeM) Orbit(Pose pose, double datumM, double radiusM)
    {
        if (!(pose.OrbitM > 0)) return (pose, datumM);
        double pitch = SafePitch(pose.Pitch) * Math.PI / 180, heading = pose.Heading * Math.PI / 180, lat = pose.Latitude * Math.PI / 180;
        double back = pose.OrbitM * Math.Cos(pitch) / radiusM * 180 / Math.PI;
        double lon = pose.Longitude - back * Math.Sin(heading) / Math.Max(0.01, Math.Cos(lat));
        return (pose with { Latitude = Math.Clamp(pose.Latitude - back * Math.Cos(heading), -90, 90), Longitude = lon, OrbitM = 0 },
            datumM - pose.OrbitM * Math.Sin(pitch));
    }

    /// <summary>The value below which a fraction <paramref name="q"/> of the sorted samples lie (0 when empty).</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double q) =>
        sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * q))];

    /// <summary>Scenario and pose names become folder and file names, so keep them boring.</summary>
    public static bool IsSafeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64)
            return false;
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
                return false;
        }
        return true;
    }

    /// <summary>Deterministic per-run file name: shots sort in pose order.</summary>
    public static string ShotFileName(int poseIndex, string poseName)
        => string.Create(CultureInfo.InvariantCulture, $"{poseIndex + 1:00}-{poseName}.png");

    /// <summary>
    /// Builds the flag argument of the game's 'screenshot [scale] [flags]' command. The command line is
    /// split on spaces, so the flags are joined with commas (the game accepts both separators).
    /// Warm-up comes from the timing, not the flag list, so it is always explicit and in range.
    /// </summary>
    public static string BuildScreenshotFlags(string extraFlags, int warmFrames)
    {
        var parts = new List<string>();
        foreach (string raw in extraFlags.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            string flag = raw.ToLowerInvariant();
            if (flag is not ("ui" or "hud"))
                throw new ScenarioException($"screenshotFlags: '{raw}' is not 'ui' or 'hud' (warm-up is set with warmFrames)");
            if (!parts.Contains(flag))
                parts.Add(flag);
        }
        parts.Add(string.Create(CultureInfo.InvariantCulture, $"warm={Math.Clamp(warmFrames, 0, 600)}"));
        return string.Join(",", parts);
    }

    public static string ScreenshotCommand(int scale, string flags)
        => string.Create(CultureInfo.InvariantCulture, $"screenshot {Math.Clamp(scale, 1, 8)} {flags}");
}

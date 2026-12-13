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

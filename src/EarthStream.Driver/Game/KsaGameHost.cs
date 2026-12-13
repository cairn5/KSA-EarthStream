using System.Diagnostics;
using Brutal.Logging;
using Brutal.Numerics;
using EarthStream.Driver.Core;
using KSA;

namespace EarthStream.Driver.Game;

/// <summary>
/// IGameHost on top of KSA (verified against the decompiled 2026.12.7.6067 build). Each member is a
/// thin call into a public game API; the logic lives in the pure ScenarioRunner.
/// </summary>
internal sealed class KsaGameHost(string outputDir) : IGameHost
{
    /// <summary>Optional vehicle move: park it about 3 km south of the pose so it is not in the shot.</summary>
    private const double VehicleOffsetDeg = 0.03;

    /// <summary>Lat/lon step for finite-difference directions (about 100 m on Earth).</summary>
    private const double LatLonStepDeg = 0.001;

    private const string LogPrefix = "[EarthStream.Driver] ";

    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Last observed size per screenshot path: a file only counts as finished once its size held
    // still across two frames and nothing else has it open.
    private readonly Dictionary<string, long> _lastSizes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Same folder ScreenshotCapture writes to (its own property is private).</summary>
    private static string ScreenshotsFolder => Path.Combine(Constants.DocumentsFolderPath, "exports", "screenshots");

    public double WallSeconds => _clock.Elapsed.TotalSeconds;

    public double SimTimeSeconds => Universe.GetElapsedSeconds();

    public bool IsGameReady(string body) => Program.IsLoaded && Program.Instance is not null && FindBody(body) is not null;

    public bool AnyPopupOpen => Popup.AnyOpen || VersionHistory.IsOpen;

    public void LoadSave(string saveName) => GameSaves.LoadSaveGame(saveName);

    public PoseAltitude ResolveAltitude(string bodyName, Pose pose)
    {
        Celestial body = RequireBody(bodyName);
        double ocean = OceanLevelM(body);
        // Terrain height is relative to mean radius, the same base CameraPose adds the ocean level to.
        double terrain = body.GetTerrainHeightFromDirCcf(body.GetDirCcfFromLatLon(pose.Latitude, pose.Longitude));
        double datum = PoseMath.DatumAltitude(pose.AltitudeReference, pose.Altitude, terrain, ocean);
        return new PoseAltitude(datum, terrain, ocean);
    }

    public void ApplyPose(string bodyName, Pose pose, double datumAltitudeM, bool first, bool moveVehicle)
    {
        Celestial body = RequireBody(bodyName);
        if (moveVehicle)
            Program.ControlledVehicle?.TeleportToLocation(body, pose.Latitude - VehicleOffsetDeg, pose.Longitude);

        var cameraPose = new CameraPose(pose.Latitude, pose.Longitude, datumAltitudeM, pose.Heading, PoseMath.SafePitch(pose.Pitch));
        cameraPose.Apply(body, freeCamera: first);
    }

    public double CameraOffsetM(string bodyName, Pose pose, double datumAltitudeM)
    {
        Camera? camera = Program.GetHoveredCamera();
        Celestial? body = FindBody(bodyName);
        if (camera is null || body is null)
            return double.NaN;

        // Where CameraPose puts the camera: along the local up, mean radius + ocean level + altitude.
        Vec3 center = ToVec(body.GetPositionEcl());
        Vec3 up = (ToVec(body.GetPositionEclFromLatLon(pose.Latitude, pose.Longitude)) - center).Normalized();
        Vec3 expected = center + (body.MeanRadius + OceanLevelM(body) + datumAltitudeM) * up;
        return (ToVec(camera.PositionEcl) - expected).Length;
    }

    public SunGeometry? GetSunGeometry(string bodyName, double latitude, double longitude)
    {
        Celestial? body = FindBody(bodyName);
        StellarBody? sun = Universe.WorldSun;
        if (body is null || sun is null)
            return null;

        Vec3 center = ToVec(body.GetPositionEcl());
        Vec3 site = ToVec(body.GetPositionEclFromLatLon(latitude, longitude));
        Vec3 up = (site - center).Normalized();

        // Geographic east and north pole straight from the body's own lat/lon mapping, so the result
        // does not depend on the handedness of the Ecl frame.
        Vec3 towardEast = ToVec(body.GetPositionEclFromLatLon(latitude, longitude + LatLonStepDeg)) - site;
        Vec3 east = (towardEast - Vec3.Dot(towardEast, up) * up).Normalized();
        Vec3 pole = (ToVec(body.GetPositionEclFromLatLon(90.0, 0.0)) - center).Normalized();
        Vec3 sunDir = (ToVec(sun.GetPositionEcl()) - site).Normalized();
        return new SunGeometry(up, east, pole, sunDir);
    }

    public void WarpForward(double seconds) => Universe.AutoWarpTo(Universe.GetElapsedTime() + seconds);

    public bool IsWarping => Universe.IsAutoWarpActive;

    public bool RequestScreenshot(string command) => Program.TerminalInterface.Execute(command);

    public bool IsCaptureActive => Program.Instance?.IsScreenshotCaptureActive ?? false;

    public IReadOnlyCollection<string> ListScreenshots()
    {
        string folder = ScreenshotsFolder;
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "*.png") : [];
    }

    public bool TryMoveFinishedScreenshot(string source, string destination)
    {
        try
        {
            var info = new FileInfo(source);
            if (!info.Exists || info.Length == 0)
                return false;

            long size = info.Length;
            if (!_lastSizes.TryGetValue(source, out long previous) || previous != size)
            {
                _lastSizes[source] = size;
                return false;
            }

            // An exclusive open fails while the game's background save still has the file.
            using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            {
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(source, destination, overwrite: true);
            _lastSizes.Remove(source);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void WriteResult(DriverResult result)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            string final = Path.Combine(outputDir, DriverResult.FileName);
            string temp = final + ".tmp";
            // Write then rename, so the outer script never reads a half-written report.
            File.WriteAllText(temp, result.ToJson());
            File.Move(temp, final, overwrite: true);
            Log(DriverLogLevel.Info, $"result written to {final}");
        }
        catch (Exception ex)
        {
            Log(DriverLogLevel.Error, $"could not write the result file to {outputDir}: {ex.Message}");
        }
    }

    public void RequestExit(int exitCode)
    {
        Log(DriverLogLevel.Info, $"requesting game exit ({exitCode})");
        Program.Instance?.RequestExit(exitCode);
    }

    public void Log(DriverLogLevel level, string message) => Write(level, message);

    /// <summary>Game-log output usable before a host exists (startup errors).</summary>
    public static void Write(DriverLogLevel level, string message)
    {
        switch (level)
        {
            case DriverLogLevel.Error:
                DefaultCategory.Log.Error($"{LogPrefix}{message}");
                break;
            case DriverLogLevel.Warning:
                DefaultCategory.Log.Warning($"{LogPrefix}{message}");
                break;
            default:
                DefaultCategory.Log.Info($"{LogPrefix}{message}");
                break;
        }
    }

    private static Celestial? FindBody(string name) => Universe.CurrentSystem?.Get(name) as Celestial;

    private static Celestial RequireBody(string name)
        => FindBody(name) ?? throw new InvalidOperationException($"body '{name}' is not in the current system");

    private static double OceanLevelM(Celestial body)
    {
        // DistanceReference converts implicitly to metres; CameraPose uses the same value.
        DistanceReference? level = body.GetOceanReference()?.Level;
        return level is null ? 0.0 : (double)level;
    }

    private static Vec3 ToVec(double3 v) => new(v.X, v.Y, v.Z);
}

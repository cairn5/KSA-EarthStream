using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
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

    /// <summary>
    /// One clock for the whole driver, started when the assembly is first used (mod load), so the
    /// "+N s" in every log line and the runner's wall seconds count from the same moment.
    /// </summary>
    private static readonly Stopwatch Uptime = Stopwatch.StartNew();

    // Popup keeps its open popups in a private static list; read by name for diagnostics only.
    private static readonly FieldInfo? PopupListField =
        typeof(Popup).GetField("Popups", BindingFlags.NonPublic | BindingFlags.Static);

    private int _failedWrites;

    // Last observed size per screenshot path: a file only counts as finished once its size held
    // still across two frames and nothing else has it open.
    private readonly Dictionary<string, long> _lastSizes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Same folder ScreenshotCapture writes to (its own property is private).</summary>
    private static string ScreenshotsFolder => Path.Combine(Constants.DocumentsFolderPath, "exports", "screenshots");

    public double WallSeconds => Uptime.Elapsed.TotalSeconds;

    public double SimTimeSeconds => Universe.GetElapsedSeconds();

    public bool IsGameReady(string body)
    {
        if (!Program.IsLoaded || Program.Instance is null || FindBody(body) is null)
            return false;
        try
        {
            // The main viewport exists only once a game (sandbox or save) is running.
            return Program.GetMainCamera() is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool AnyPopupOpen => Popup.AnyOpen || VersionHistory.IsOpen;

    public string DescribeState(string body)
    {
        var parts = new List<string>
        {
            Probe("loaded", () => Program.IsLoaded ? "yes" : "no"),
            Probe("instance", () => Program.Instance is null ? "none" : "yes"),
            Probe(body, () => FindBody(body) is null ? "missing" : "found"),
            Probe("camera", () => Invariant($"{Program.GetMainCamera().CurrentAltitudeKm:F3} km")),
            Probe("vehicle", () => Program.ControlledVehicle?.Id ?? "none"),
            Probe("sim", () => Invariant($"{Universe.GetElapsedSeconds():F1} s")),
            Probe("speed", () => Invariant($"{Universe.SimulationSpeed:G4}")),
            Probe("paused", () => Universe.IsPaused() ? "yes" : "no"),
            Probe("warp", () => Universe.IsAutoWarpActive ? "auto" : "no"),
            Probe("capture", () => IsCaptureActive ? "active" : "no"),
            Probe("changelog", () => VersionHistory.IsOpen ? "open" : "no"),
            Probe("popups", OpenPopupNames),
        };
        return string.Join(", ", parts);
    }

    private static string Probe(string name, Func<string> read)
    {
        try
        {
            return $"{name}={read()}";
        }
        catch (Exception ex)
        {
            return $"{name}=?({ex.GetType().Name})";
        }
    }

    private static string OpenPopupNames()
    {
        if (PopupListField?.GetValue(null) is not IEnumerable list)
            return Popup.AnyOpen ? "some" : "none";
        var names = new List<string>();
        foreach (object? popup in list)
        {
            if (popup is not null)
                names.Add(popup.GetType().Name);
        }
        return names.Count == 0 ? "none" : string.Join("+", names);
    }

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
        string final = Path.Combine(outputDir, DriverResult.FileName);
        // Unique per process: a stale temp from a killed earlier run can never be renamed into place.
        string temp = $"{final}.{Environment.ProcessId}.tmp";
        bool last = result.Status != "running";
        try
        {
            result.UpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            Directory.CreateDirectory(outputDir);
            // Write then rename, so a reader (run-windowed.ps1, or a person mid-run) never sees half a file.
            File.WriteAllText(temp, result.ToJson());
            // The rename fails while a reader holds the old file without delete sharing; the next
            // write retries anyway, but the final one is worth a few short waits.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, final, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < (last ? 20 : 1))
                {
                    Thread.Sleep(last ? 50 : 5);
                }
            }
            if (last)
                Log(DriverLogLevel.Info, $"result written to {final} (status {result.Status})");
            _failedWrites = 0;
        }
        catch (Exception ex)
        {
            // Log the first failure of a streak and then every 20th, so a locked file cannot flood the log.
            if (_failedWrites++ % 20 == 0 || last)
                Log(DriverLogLevel.Warning, $"could not write the result file to {outputDir} ({_failedWrites} failure(s) in a row): {ex.Message}");
        }
    }

    public void RequestExit(int exitCode)
    {
        Log(DriverLogLevel.Info, $"requesting game exit ({exitCode})");
        Program.Instance?.RequestExit(exitCode);
    }

    public void Log(DriverLogLevel level, string message) => Write(level, message);

    /// <summary>
    /// Research 07 §7.2: the controlled vehicle teleported onto the orbit through the requested state, built in the
    /// frames the game itself uses for a surface start: r_ccf from lat/lon/alt, v_ccf from ENU, then to CCI with
    /// v_cci = R(v_ccf + w x r_ccf). The teleport goes through the game's own input buffer (applied next frame).
    /// </summary>
    public string? LaunchVehicle(string bodyName, FlightStart start)
    {
        Celestial body = RequireBody(bodyName);
        Vehicle? vehicle = Program.ControlledVehicle;
        if (vehicle is null)
        {
            Log(DriverLogLevel.Error, "flight: no controlled vehicle to launch");
            return null;
        }
        double3 up = body.GetDirCcfFromLatLon(start.Latitude, start.Longitude);
        double3 east = double3.Cross(new double3(0, 0, 1), up);
        east = east.LengthSquared() > 1e-12 ? east / east.Length() : new double3(0, 1, 0);
        double3 north = double3.Cross(up, east);
        double radius = body.MeanRadius + OceanLevelM(body) + start.AltitudeM;
        double3 rCcf = up * radius;
        double3 vCcf = east * start.East + north * start.North + up * start.Up;
        double omega = ((IParentBody)body).GetAngularVelocityCci().Length();
        double3 inertialCcf = vCcf + double3.Cross(new double3(0, 0, omega), rCcf);
        UniverseTime now = Universe.GetElapsedTime();
        doubleQuat ccf2Cci = body.GetCcf2Cci(now);
        double3 rCci = rCcf.Transform(ccf2Cci);
        double3 vCci = inertialCcf.Transform(ccf2Cci);
        Orbit orbit = Orbit.CreateFromStateCci(body, now, rCci, vCci, new byte4(255, 255, 255, 255));
        InputEvents.TeleportInputBuffer.Add(new InputEvents.TeleportInputData
        {
            Vehicle = vehicle,
            Orbit = orbit,
            Body2Cce = null,
            BodyRates = double3.Zero,
        });
        Log(DriverLogLevel.Info, Invariant(
            $"flight: teleport queued for '{vehicle.Id}': r_ccf |{rCcf.Length():F0}| m, v_ccf ({vCcf.X:F1}, {vCcf.Y:F1}, {vCcf.Z:F1}) m/s, inertial speed {vCci.Length():F1} m/s"));
        return vehicle.Id;
    }

    public VehicleSample SampleVehicle(string bodyName, string vehicleId)
    {
        double sim = Universe.GetElapsedSeconds();
        Vehicle? vehicle = Program.ControlledVehicle;
        Celestial? body = FindBody(bodyName);
        if (vehicle is null || body is null || vehicle.Id != vehicleId)
            return new VehicleSample(sim, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, Lost: true);
        vehicle.GetPhysicsStates().GetStatesCcf(out double3 p, out double3 v, out doubleQuat _);
        double r = p.Length();
        double3 dir = p / r;
        double3 lla = ((IParentBody)body).GetLlaFromCcf(p);
        double surface = Math.Max(body.GetTerrainHeightFromDirCcf(dir, accurate: false), OceanLevelM(body));
        double altitude = r - body.MeanRadius;
        return new VehicleSample(sim, lla.X, lla.Y, altitude, altitude - surface, v.Length(), vehicle.AccelerationBody.Length(), Lost: false);
    }

    public void FollowVehicle()
    {
        Vehicle? vehicle = Program.ControlledVehicle;
        if (vehicle is null)
            return;
        Program.SetCameraMode(CameraMode.Orbit);
        Program.GetMainCamera().SetFollow(vehicle, tidalLocking: false, changeControl: false, alert: false);
    }

    /// <summary>
    /// Game-log output usable before a host exists (mod load, startup errors). Every line carries the
    /// prefix, the local wall-clock time and the seconds since the driver loaded, so a step that
    /// hangs is obvious from the gap between lines.
    /// </summary>
    public static void Write(DriverLogLevel level, string message)
    {
        string line = string.Create(CultureInfo.InvariantCulture,
            $"{LogPrefix}{DateTime.Now:HH:mm:ss.fff} +{Uptime.Elapsed.TotalSeconds:F1}s {message}");
        switch (level)
        {
            case DriverLogLevel.Error:
                DefaultCategory.Log.Error(line);
                break;
            case DriverLogLevel.Warning:
                DefaultCategory.Log.Warning(line);
                break;
            default:
                DefaultCategory.Log.Info(line);
                break;
        }
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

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

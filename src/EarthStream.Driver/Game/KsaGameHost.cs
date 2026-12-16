using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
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

        if (pose.Map)
        {
            if (first)
            {
                Program.SetCameraMode(CameraMode.Map);
                Program.GetMainCamera().SetFollow(body, tidalLocking: false, changeControl: false, alert: false);
            }
            // What dragging with the mouse and the wheel change; the game's controller does the rest.
            MapController map = Program.MainViewport.MapController;
            map.OrbitView.Azimuth = pose.Heading * Math.PI / 180.0;
            map.OrbitView.Elevation = pose.Pitch * Math.PI / 180.0;
            map.Scope = datumAltitudeM;
            return;
        }
        if (first && Program.GetCameraMode() == CameraMode.Map)
            Program.SetCameraMode(CameraMode.Free); // CameraPose moves the camera it finds, which must not be the map's

        (pose, datumAltitudeM) = PoseMath.Orbit(pose, datumAltitudeM, body.MeanRadius);
        var cameraPose = new CameraPose(pose.Latitude, pose.Longitude, datumAltitudeM, pose.Heading, PoseMath.SafePitch(pose.Pitch));
        cameraPose.Apply(body, freeCamera: first);
    }

    public double CameraOffsetM(string bodyName, Pose pose, double datumAltitudeM)
    {
        Camera? camera = Program.GetHoveredCamera();
        Celestial? body = FindBody(bodyName);
        if (camera is null || body is null || pose.Map)
            return double.NaN;

        (pose, datumAltitudeM) = PoseMath.Orbit(pose, datumAltitudeM, body.MeanRadius);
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
        UniverseTime now = Universe.GetElapsedTime();
        Orbit orbit = StartOrbit(body, start, now, out double3 rCcf, out double3 vCcf, out double3 vCci);
        InputEvents.TeleportInputBuffer.Add(new InputEvents.TeleportInputData
        {
            Vehicle = vehicle,
            Orbit = orbit,
            Body2Cce = null,
            BodyRates = double3.Zero,
        });
        Log(DriverLogLevel.Info, Invariant(
            $"flight: teleport queued for '{vehicle.Id}': r_ccf |{rCcf.Length():F0}| m, v_ccf ({vCcf.X:F1}, {vCcf.Y:F1}, {vCcf.Z:F1}) m/s, inertial speed {vCci.Length():F1} m/s, sim {Universe.GetElapsedSeconds():F2} s"));
        return vehicle.Id;
    }

    /// <summary>The orbit through the flight's start state at <paramref name="time"/> (see <see cref="LaunchVehicle"/>).</summary>
    private static Orbit StartOrbit(Celestial body, FlightStart start, UniverseTime time, out double3 rCcf, out double3 vCcf, out double3 vCci)
    {
        double3 up = body.GetDirCcfFromLatLon(start.Latitude, start.Longitude);
        double3 east = double3.Cross(new double3(0, 0, 1), up);
        east = east.LengthSquared() > 1e-12 ? east / east.Length() : new double3(0, 1, 0);
        double3 north = double3.Cross(up, east);
        double radius = body.MeanRadius + OceanLevelM(body) + start.AltitudeM;
        rCcf = up * radius;
        vCcf = east * start.East + north * start.North + up * start.Up;
        double omega = ((IParentBody)body).GetAngularVelocityCci().Length();
        double3 inertialCcf = vCcf + double3.Cross(new double3(0, 0, omega), rCcf);
        doubleQuat ccf2Cci = body.GetCcf2Cci(time);
        double3 rCci = rCcf.Transform(ccf2Cci);
        vCci = inertialCcf.Transform(ccf2Cci);
        return Orbit.CreateFromStateCci(body, time, rCci, vCci, new byte4(255, 160, 0, 255));
    }

    public string? ControlledVehicleId
    {
        get
        {
            try
            {
                return Program.ControlledVehicle?.Id;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The launch menu's path (VehicleLaunchMenu.LaunchVehicle), driven from code: load a PartTree from a vehicle save,
    /// work out the spawn attitude with Vehicle.GetInitialKinematicStateForLocation, and queue an
    /// InputEvents.CreateVehicleData, whose Apply creates the vehicle, adds it to the body and gives it control and the
    /// camera. The orbit is the flight's start state itself, so the vehicle never sits on the ground; the launch
    /// teleport that follows puts it there again at the current time.
    /// </summary>
    public SpawnResult SpawnVehicle(string bodyName, FlightStart start, SpawnCandidate candidate)
    {
        var detail = new List<string>();
        try
        {
            if (Universe.CurrentSystem is not { } system)
                return new SpawnResult(false, null, "no current system");
            if (FindBody(bodyName) is not { } body)
                return new SpawnResult(false, null, $"body '{bodyName}' is not in the current system");

            VehicleSave? save = FindVehicleSave(candidate.Save, out string where);
            if (save is null)
                return new SpawnResult(false, null, $"no vehicle save '{candidate.Save}' ({AvailableSaves()})");
            detail.Add($"save '{save.Id}' from {where}");

            PartTree? tree = candidate.Trim == SpawnTrim.Capsule ? BuildCapsule(save, detail) : save.Load(Program.MainViewport);
            if (tree is null)
                return new SpawnResult(false, null, string.Join("; ", detail.Append("the save did not build a part tree (the game log says why)")));

            string id = SpawnMath.UniqueId(name => system.All.TryGet(name, out Astronomical? _));
            try
            {
                tree.ApplyTankAssignments();
                CrewAssignmentWindow.ValidateSeatAssignments(tree, id, hasLaunched: false);
            }
            catch (Exception ex)
            {
                detail.Add($"tank/crew preparation skipped ({ex.GetType().Name}: {ex.Message})");
            }

            OffsetMassProperties inert = tree.ComputeInertMassPropertiesAsmb();
            OffsetMassProperties propellant = tree.ComputePropellantMassPropertiesAsmb();
            OffsetMassProperties mass = inert + propellant;
            (double3 min, double3 max) = tree.ComputeSpawnBoundingBoxAsmb();
            UniverseTime time = Universe.GetNextSimStep().NextTime;
            // Attitude and body rates as the launch menu would give them at this spot (upright, turning with the ground).
            Vehicle.InitialKinematicState surface = Vehicle.GetInitialKinematicStateForLocation(body, time, start.Latitude, start.Longitude,
                min, max, double3.Unpack(in mass.Offset), new byte4(255, 160, 0, 255));
            Orbit orbit = StartOrbit(body, start, time, out double3 rCcf, out _, out double3 vCci);

            InputEvents.CreateVehicleBuffer.Add(new InputEvents.CreateVehicleData
            {
                System = system,
                Parent = body,
                Id = id,
                Template = null,
                Body2Cce = surface.Body2Cce,
                BodyRates = surface.BodyRates,
                Root = tree.Root,
                Orbit = orbit,
            });
            double3 size = max - min;
            detail.Add(Invariant(
                $"{tree.Count} part(s), {mass.Props.Mass:F0} kg ({propellant.Props.Mass:F0} kg propellant), {size.X:F1} x {size.Y:F1} x {size.Z:F1} m"));
            detail.Add(Invariant(
                $"created at {start.Latitude:F5},{start.Longitude:F5} r_ccf |{rCcf.Length():F0}| m, inertial speed {vCci.Length():F1} m/s, at sim {time.Seconds():F2} s"));
            return new SpawnResult(true, id, string.Join("; ", detail));
        }
        catch (Exception ex)
        {
            detail.Add($"{ex.GetType().Name}: {ex.Message}");
            Log(DriverLogLevel.Warning, $"flight: spawn of '{candidate}' threw: {ex}");
            return new SpawnResult(false, null, string.Join("; ", detail));
        }
    }

    /// <summary>A stock save (Content\Core\defaultvehicles) first, then the profile's own Vehicles folder.</summary>
    private static VehicleSave? FindVehicleSave(string name, out string where)
    {
        VehicleSave? save = DefaultVehicleSaves.FindSave(name);
        if (save is not null)
        {
            where = $"the stock defaultvehicles ({DefaultVehicleSaves.SaveFolderPath})";
            return save;
        }
        foreach (VehicleSave user in VehicleSaves.AsSpan())
        {
            if (string.Equals(user.Id, name, StringComparison.OrdinalIgnoreCase))
            {
                where = $"the profile's vehicle saves ({VehicleSaves.SaveFolderPath})";
                return user;
            }
        }
        where = "";
        return null;
    }

    private static string AvailableSaves()
    {
        var names = new List<string>();
        try
        {
            if (Directory.Exists(DefaultVehicleSaves.SaveFolderPath))
                names.AddRange(Directory.GetDirectories(DefaultVehicleSaves.SaveFolderPath).Select(d => "stock " + Path.GetFileName(d)));
        }
        catch (Exception)
        {
            names.Add("stock folder unreadable");
        }
        try
        {
            foreach (VehicleSave user in VehicleSaves.AsSpan())
                names.Add("profile " + user.Id);
        }
        catch (Exception)
        {
            names.Add("profile saves unreadable");
        }
        return names.Count == 0 ? "no saves found" : "available: " + string.Join(", ", names);
    }

    /// <summary>
    /// A private copy of the save's part data, cut to the root part and its small attachments (SpawnMath.KeepForCapsule),
    /// then built the way UncompressedVehicleSave.Load builds a save. The copy is read fresh, so the stock template the
    /// game shares (VehicleTemplate.RootPartInstance) is never touched.
    /// </summary>
    private static PartTree? BuildCapsule(VehicleSave save, List<string> detail)
    {
        VehicleSaveData data = ReadPrivateCopy(save, detail);
        PartInstance? root = data.RootPartInstance;
        if (root is null)
        {
            detail.Add("the save has no root part");
            return null;
        }

        List<PartInstance> children = root.Children ?? [];
        bool[] keep = SpawnMath.KeepForCapsule(children.Select(CountParts).ToList());
        var kept = new List<PartInstance>();
        var dropped = new List<string>();
        var keptNames = new List<string>();
        for (int i = 0; i < children.Count; i++)
        {
            string label = Invariant($"{children[i].InstanceOf} ({CountParts(children[i])})");
            if (keep[i])
            {
                kept.Add(children[i]);
                keptNames.Add(label);
            }
            else
            {
                dropped.Add(label);
            }
        }
        root.Children = kept;

        var ids = new HashSet<ulong>();
        CollectIds(root, ids);
        int connectors = DropDanglingConnectors(root, ids);
        int symmetry = DropBrokenSymmetry(root, ids);
        detail.Add(Invariant(
            $"capsule trim: root {root.InstanceOf}, kept [{string.Join(", ", keptNames)}], dropped [{string.Join(", ", dropped)}], {connectors} connector(s) and {symmetry} symmetry link(s) to dropped parts removed"));

        string? missing = root.FindMissingParts();
        if (missing is not null)
        {
            detail.Add($"missing parts: {missing}");
            return null;
        }
        int stale = root.DropStaleConnectors();
        if (stale > 0)
            detail.Add($"{stale} stale connector(s) dropped");

        PartTree tree = PartTree.Deserialize(new PartTreeData
        {
            Root = root,
            SequenceEnvironments = data.SequenceEnvironments,
            // Fuel links and the mission plan can name parts that were cut off.
            FuelLinks = [],
            VehicleMission = null,
        });
        tree.ResourceGroupList.RepairCollapsedStages();
        return tree;
    }

    private static VehicleSaveData ReadPrivateCopy(VehicleSave save, List<string> detail)
    {
        if (save is UncompressedVehicleSave uncompressed && File.Exists(Path.Combine(uncompressed.Directory.FullName, "vehicle.xml")))
        {
            string file = Path.Combine(uncompressed.Directory.FullName, "vehicle.xml");
            using var reader = new StreamReader(file);
            var fromFile = (VehicleSaveData?)VehicleSaves.VehicleSerializer.Deserialize(reader)
                ?? throw new InvalidDataException($"{file} holds no vehicle data");
            fromFile.OnDataLoad(Mod.Empty);
            detail.Add($"read {file}");
            return fromFile;
        }

        // Any other kind of save: a deep copy through the game's own serializer.
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        VehicleSaves.VehicleSerializer.Serialize(text, save.VehicleSaveData);
        using var back = new StringReader(text.ToString());
        var copy = (VehicleSaveData?)VehicleSaves.VehicleSerializer.Deserialize(back)
            ?? throw new InvalidDataException($"save '{save.Id}' did not round-trip");
        copy.OnDataLoad(Mod.Empty);
        detail.Add($"copied the loaded save data of '{save.Id}' ({save.GetType().Name})");
        return copy;
    }

    private static int CountParts(PartInstance part)
    {
        int n = 1;
        foreach (PartInstance child in part.Children ?? [])
            n += CountParts(child);
        return n;
    }

    private static void CollectIds(PartInstance part, HashSet<ulong> ids)
    {
        ids.Add(part.LocalInstanceId);
        foreach (PartInstance child in part.Children ?? [])
            CollectIds(child, ids);
    }

    private static int DropDanglingConnectors(PartInstance part, HashSet<ulong> ids)
    {
        int n = part.Connectors?.RemoveAll(c => !ids.Contains(c.ConnectedLocalInstanceId)) ?? 0;
        foreach (PartInstance child in part.Children ?? [])
            n += DropDanglingConnectors(child, ids);
        return n;
    }

    private static int DropBrokenSymmetry(PartInstance part, HashSet<ulong> ids)
    {
        int n = 0;
        if (part.Symmetry?.Layers is { } layers
            && layers.Any(l => !ids.Contains(l.BaseLocalInstanceId) || l.PartLocalInstanceIds.Any(id => !ids.Contains(id))))
        {
            part.Symmetry = null;
            n++;
        }
        foreach (PartInstance child in part.Children ?? [])
            n += DropBrokenSymmetry(child, ids);
        return n;
    }

    public string DescribeVehicle(string bodyName)
    {
        Vehicle? vehicle;
        try
        {
            vehicle = Program.ControlledVehicle;
        }
        catch (Exception ex)
        {
            return $"vehicle=?({ex.GetType().Name})";
        }
        if (vehicle is null)
            return "vehicle=none";
        var parts = new List<string>
        {
            Probe("vehicle", () => vehicle.Id),
            Probe("type", () => vehicle.GetType().Name),
            Probe("parts", () => vehicle.Parts.Count.ToString(CultureInfo.InvariantCulture)),
            Probe("mass", () => Invariant($"{vehicle.TotalMass:F0} kg")),
            Probe("parent", () => vehicle.Parent is Celestial c ? c.Id : vehicle.Parent?.GetType().Name ?? "none"),
            Probe("position", () => DescribePosition(vehicle, bodyName)),
            Probe("contact", () => vehicle.Situation.HasAnyContact() ? "yes" : "no"),
            Probe("situation", () => vehicle.Situation.ToString() ?? "null"),
            Probe("inPhysicsRadius", () => vehicle.GetPhysicsStates().Environment.InPhysicsRadius ? "yes" : "no"),
            Probe("bodyRate", () => Invariant($"{vehicle.GetPhysicsStates().GetBodyRates().Length():F3} rad/s")),
            Probe("accel", () => Invariant($"{vehicle.AccelerationBody.Length():F2} m/s2")),
            Probe("simSpeed", () => Invariant($"{Universe.GetSimulationSpeed():G4}")),
        };
        return string.Join(", ", parts);
    }

    private static string DescribePosition(Vehicle vehicle, string bodyName)
    {
        Celestial body = RequireBody(bodyName);
        vehicle.GetPhysicsStates().GetStatesCcf(out double3 p, out double3 v, out doubleQuat _);
        double r = p.Length();
        double3 lla = ((IParentBody)body).GetLlaFromCcf(p);
        double surface = Math.Max(body.GetTerrainHeightFromDirCcf(p / r, accurate: true), OceanLevelM(body));
        double altitude = r - body.MeanRadius;
        return Invariant($"{lla.X:F5},{lla.Y:F5} alt {altitude:F0} m AGL {altitude - surface:F0} m speed {v.Length():F1} m/s (ccf)");
    }

    // ---- the EarthStream predictor, read without a reference to the mod (it may not be loaded) ----

    private Type? _predictorType;
    private Type? _vtType;
    private double _nextPredictorSearch;
    private string? _telemetryPath;
    private long _telemetryOffset;
    private string _telemetryPartial = "";
    private double _nextTelemetrySearch;
    private int _telemetryFailures;

    public string PredictorStatus
    {
        get
        {
            try
            {
                if (_predictorType is null && WallSeconds >= _nextPredictorSearch)
                {
                    _nextPredictorSearch = WallSeconds + 10.0;
                    Assembly? mod = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EarthStream");
                    _predictorType = mod?.GetType("EarthStream.Prediction.PredictorRuntime");
                    _vtType = mod?.GetType("EarthStream.Gpu.VtRuntime");
                }
                if (_predictorType is null)
                    return "EarthStream predictor not found (EarthStream not loaded, or a different build)";
                string status = Invariant(
                    $"{Static(_predictorType, "Status")} (source {Static(_predictorType, "Source")}, {Static(_predictorType, "Runs")} run(s), {Static(_predictorType, "AcceptedSamples")} accepted sample(s)");
                if (Static(_predictorType, "LastError") is { } error and not "null")
                    status += $", last error {error}";
                if (Static(_predictorType, "LastImpactSummary") is { } impact and not "null")
                    status += $", impact {impact}";
                status += ")";
                if (_vtType is not null)
                    status += $"; imagery {Static(_vtType, "Status")}";
                return status;
            }
            catch (Exception ex)
            {
                return $"predictor status unreadable ({ex.GetType().Name}: {ex.Message})";
            }
        }
    }

    // ---- the EarthStream on-demand tier, through its driver hook (OnDemandRuntime.DriverCommand), by reflection ----

    private MethodInfo? _onDemandCommand;
    private double _nextOnDemandSearch;

    public string EarthStreamCommand(string command)
    {
        try
        {
            if (_onDemandCommand is null && WallSeconds >= _nextOnDemandSearch)
            {
                _nextOnDemandSearch = WallSeconds + 10.0;
                Assembly? mod = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "EarthStream");
                _onDemandCommand = mod?.GetType("EarthStream.OnDemand.OnDemandRuntime")
                    ?.GetMethod("DriverCommand", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, [typeof(string)]);
            }
            if (_onDemandCommand is null)
                return "EarthStream on-demand hook not found (EarthStream not loaded, or a build without on-demand imagery)";
            return _onDemandCommand.Invoke(null, [command]) as string ?? "null";
        }
        catch (Exception ex)
        {
            Exception inner = (ex as TargetInvocationException)?.InnerException ?? ex;
            return $"on-demand command failed ({inner.GetType().Name}: {inner.Message})";
        }
    }

    private static string? Static(Type type, string name)
    {
        PropertyInfo? property = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        object? value = property?.GetValue(null);
        return property is null ? "?" : value is null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Tails the predictor's EarthStream-telemetry-*.jsonl in the game's log folder (the newest one written since this
    /// game process started). Returns whole lines only; a partial last line waits for the next call.
    /// </summary>
    public IReadOnlyList<string> ReadPredictorTelemetry()
    {
        try
        {
            if (_telemetryPath is null)
            {
                if (WallSeconds < _nextTelemetrySearch)
                    return [];
                _nextTelemetrySearch = WallSeconds + 5.0;
                string folder = Constants.LogsFolderPath;
                if (!Directory.Exists(folder))
                    return [];
                DateTime since = Process.GetCurrentProcess().StartTime.ToUniversalTime().AddMinutes(-1);
                FileInfo? newest = new DirectoryInfo(folder).GetFiles("EarthStream-telemetry-*.jsonl")
                    .Where(f => f.LastWriteTimeUtc >= since)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (newest is null)
                    return [];
                _telemetryPath = newest.FullName;
                _telemetryOffset = 0;
                _telemetryPartial = "";
                Log(DriverLogLevel.Info, $"predictor telemetry: reading {_telemetryPath}");
            }

            using var stream = new FileStream(_telemetryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < _telemetryOffset)
            {
                Log(DriverLogLevel.Warning, $"predictor telemetry: {_telemetryPath} shrank; reading it again from the start");
                _telemetryOffset = 0;
                _telemetryPartial = "";
            }
            long available = stream.Length - _telemetryOffset;
            if (available <= 0)
                return [];
            int count = (int)Math.Min(available, 8L << 20);
            var buffer = new byte[count];
            stream.Seek(_telemetryOffset, SeekOrigin.Begin);
            int read = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
            _telemetryOffset += read;
            string text = _telemetryPartial + Encoding.UTF8.GetString(buffer, 0, read);
            int lastNewline = text.LastIndexOf('\n');
            if (lastNewline < 0)
            {
                _telemetryPartial = text;
                return [];
            }
            _telemetryPartial = text[(lastNewline + 1)..];
            _telemetryFailures = 0;
            return text[..lastNewline].Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        }
        catch (Exception ex)
        {
            if (_telemetryFailures++ % 20 == 0)
                Log(DriverLogLevel.Warning, $"predictor telemetry: read failed ({_telemetryFailures} in a row): {ex.Message}");
            return [];
        }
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
        double surface = Math.Max(body.GetTerrainHeightFromDirCcf(dir, accurate: true), OceanLevelM(body));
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

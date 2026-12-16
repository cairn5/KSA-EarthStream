using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using Brutal.Numerics;
using EarthStream.Config;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;
using EarthStream.Gpu;
using EarthStream.Predict;
using EarthStream.Shader;
using EarthStream.Streaming;
using HarmonyLib;
using KSA;
using CoreVec = EarthStream.Core.Vec3d;
using PVec = EarthStream.Predict.Vec3d;

namespace EarthStream.Prediction;

/// <summary>
/// The predictor in the game (research 07 §2-§3). A postfix on <c>Universe.ApplyVehicleSolvers</c> (vehicle solver
/// idle, states just applied, before rendering) feeds the game's accelerometer to <see cref="AccelerometerAero"/> and,
/// twice a second while the controlled vehicle can reach the ground, hands a value-only snapshot to the
/// <see cref="PredictionWorker"/>. The worker's post-processor turns each plan into a <see cref="PrefetchSet"/>; the
/// imagery prefix picks it up through <see cref="CurrentInput"/>. When the predictor has nothing (an error, a
/// non-finite path, before its first result), the stock flight plan's impact, if it has one, is prefetched instead.
/// </summary>
/// <remarks>
/// <para>Fail-soft of its own: any exception here logs once and switches only the predictor off. The imagery runs on
/// without it (the merger's floor drops to 0 the next frame). The global <see cref="FailSoft"/> is not tripped.</para>
/// <para>No game object reaches the worker, except the terrain height lookup, which samples the game's CPU-side
/// heightmaps and is wrapped to return NaN (sea level) if it throws.</para>
/// </remarks>
internal static class PredictorRuntime
{
    private const double SnapshotIntervalWall = 0.5;
    private const double PlanMaxAgeWall = 5;
    private const double StockFallbackIntervalWall = 2;

    private static EarthStreamConfig _config = new();
    private static bool _installed;
    private static volatile bool _off;
    private static readonly Stopwatch Wall = Stopwatch.StartNew();

    private static PredictionWorker? _worker;
    private static AccelerometerAero? _aero;
    private static readonly Dictionary<string, AeroEstimate> Remembered = new();
    private static string? _vehicleId;
    private static string? _bodyId;
    private static BodyModel? _body;
    private static AccessTools.FieldRef<Vehicle, ManualControlInputs>? _inputs;

    private static double _lastSnapshotWall = double.NegativeInfinity;
    private static double _nowSim = double.NaN;
    private static double _simSpeed = 1;
    private static bool _eligible;
    private static long _seenSequence = -1;
    private static double _seenWall;
    private static PrefetchSet? _stockSet;
    private static double _stockWall = double.NegativeInfinity;
    private static bool _wasAirborne;
    private static TelemetryWriter? _telemetry;

    public static string Status { get; private set; } = "off";
    public static PrefetchSet? LastSet { get; private set; }

    /// <summary>The controlled craft this frame, or null when there is none over the body (also on the ground or under warp).</summary>
    public static CraftMotion? Craft { get; private set; }
    public static PredictionResult? LastResult => _worker?.Latest;
    public static AeroEstimate? Aero => _aero?.Estimate;
    public static AccelVerdict? LastVerdict => _aero?.LastVerdict;
    public static int AcceptedSamples => _aero?.AcceptedCount ?? 0;
    public static string Source { get; private set; } = "none";
    public static long Runs => _worker?.RunCount ?? 0;
    public static string? LastError => _worker?.LastError?.Message;

    /// <summary>Last actual impact against the plan in force, for the window.</summary>
    public static string? LastImpactSummary { get; private set; }

    public static void Install(Harmony harmony, EarthStreamConfig config, string modDir)
    {
        _config = config;
        if (!config.Predict)
        {
            Status = "off (predict = false)";
            return;
        }
        MethodInfo? target = AccessTools.DeclaredMethod(typeof(Universe), nameof(Universe.ApplyVehicleSolvers), Type.EmptyTypes);
        if (target == null || !target.IsStatic)
        {
            Status = "off (Universe.ApplyVehicleSolvers not found)";
            Log.Warning($"Predictor not installed: {Status}; imagery streams for the camera only.");
            return;
        }
        try
        {
            _inputs = AccessTools.FieldRefAccess<Vehicle, ManualControlInputs>("_manualControlInputs");
        }
        catch (Exception ex)
        {
            _inputs = null;
            Log.Warning($"Predictor: engine state not readable ({ex.Message}); thrust is detected from the accelerometer gates only.");
        }
        if (config.PredictTelemetry)
        {
            if (TelemetryPath() is { } telemetryPath)
                _telemetry = new TelemetryWriter(telemetryPath);
            else
                Log.Warning("Predictor: the game's log folder was not found; telemetry is off (it is never written into the mod folder).");
        }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(PredictorRuntime), nameof(ApplyVehicleSolversPostfix)));
        _installed = true;
        Status = "waiting for a vehicle that can reach the ground";
    }

    /// <summary>EarthStream-telemetry-&lt;stamp&gt;.jsonl in the game's log folder (run-windowed copies it); null if there is none.</summary>
    private static string? TelemetryPath()
    {
        string name = $"EarthStream-telemetry-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl";
        try
        {
            string logs = Constants.LogsFolderPath;
            if (!string.IsNullOrEmpty(logs) && Directory.Exists(logs))
                return Path.Combine(logs, name);
        }
        catch
        {
            // No log folder: no telemetry.
        }
        return null;
    }

    /// <summary>
    /// Called by the imagery prefix after each tick: residency events at L11+ (for the analyser to rebuild the
    /// coverage of any disc at any time) and a 1 Hz frame record. Only with telemetry on.
    /// </summary>
    public static void AfterTick(StreamingEngine engine, FrameUpdate update)
    {
        if (_telemetry == null || _off)
            return;
        try
        {
            PrefetchSet? set = LastSet ?? _stockSet;
            double wall = Wall.Elapsed.TotalSeconds;
            foreach (PageUpload u in update.Uploads)
                if (u.Key.Level >= 11) _telemetry.Residency(_nowSim, wall, u.Key, "up", set?.Contains(u.Key) == true);
            foreach (PageEviction e in update.Evictions)
                if (e.Key.Level >= 11) _telemetry.Residency(_nowSim, wall, e.Key, "ev", set?.Contains(e.Key) == true);
            if (wall - _lastFrameRecord >= 1)
            {
                _lastFrameRecord = wall;
                _telemetry.Frame(_nowSim, wall, engine, update, VtRuntime.Last);
            }
        }
        catch (Exception ex)
        {
            SwitchOff("telemetry", ex);
        }
    }

    private static double _lastFrameRecord = double.NegativeInfinity;

    private static void ApplyVehicleSolversPostfix()
    {
        using var probe = FrameProbe.Time(FrameProbe.Section.Predictor);
        if (_off || !_installed || FailSoft.Disabled)
            return;
        try
        {
            Step();
        }
        catch (Exception ex)
        {
            SwitchOff("snapshot hook", ex);
        }
    }

    /// <summary>The predictor switches itself off for the session; the imagery carries on without it.</summary>
    private static void SwitchOff(string where, Exception ex)
    {
        if (_off)
            return;
        _off = true;
        Status = $"off after an error in the {where} ({ex.GetType().Name})";
        LastSet = null;
        _stockSet = null;
        try
        {
            _worker?.CancelCurrent();
            Log.Error($"Predictor {where} threw; the predictor is off for this session, imagery carries on for the camera: {ex}");
        }
        catch
        {
            // Nothing more to do without risking the frame.
        }
    }

    private static void Step()
    {
        double nowWall = Wall.Elapsed.TotalSeconds;
        _eligible = false;
        Craft = null;
        StreamingEngine? engine = VtRuntime.Engine;
        Vehicle? vehicle = Program.ControlledVehicle;
        if (engine == null || !PlanetShaderSwap.IsActive || vehicle == null || vehicle.Parent is not Celestial body || body.Id != _config.Body)
        {
            Idle(vehicle == null ? "no controlled vehicle" : engine == null ? "imagery asleep" : $"not over {_config.Body}");
            return;
        }

        if (_bodyId != body.Id || _body == null)
        {
            _body = BuildBody(body);
            _bodyId = body.Id;
        }
        BodyModel model = _body;

        ReadOnlyPhysicsStates states = vehicle.GetPhysicsStates();
        states.GetStatesCcf(out double3 p, out double3 v, out doubleQuat body2Ccf);
        var position = new PVec(p.X, p.Y, p.Z);
        var velocity = new PVec(v.X, v.Y, v.Z);
        double mass = vehicle.TotalMass;
        _nowSim = Universe.GetElapsedSeconds();
        _simSpeed = Universe.GetSimulationSpeed();
        Craft = new CraftMotion(new CoreVec(p.X, p.Y, p.Z), new CoreVec(v.X, v.Y, v.Z), model.Mu, model.AngularVelocity.Z, body.MeanRadius, _simSpeed);
        double3 airBody = v.Transform(body2Ccf.Inverse());
        PVec flowBody = new PVec(airBody.X, airBody.Y, airBody.Z).NormalizedOrZero();

        if (vehicle.Id != _vehicleId)
        {
            // Destroyed on impact: the camera moves to the wreckage, which is another "vehicle". Record the impact
            // at the last position the descending vehicle had.
            if (_wasAirborne && _lastPosition is { } last)
                RecordImpact(engine, last, "vehicle lost");
            if (_vehicleId != null && _aero != null && _aero.AcceptedCount > 0)
                Remembered[_vehicleId] = _aero.Estimate;
            _worker?.CancelCurrent();
            LastSet = null;
            _stockSet = null;
            _seenSequence = _worker?.Latest?.Sequence ?? -1;
            _vehicleId = vehicle.Id;
            double fallbackArea = 10;
            try
            {
                double3 flow = airBody.LengthSquared() > 1e-6 ? airBody / airBody.Length() : new double3(0, 0, -1);
                double gameCdA = states.Props.AerodynamicCdABody.ComputeCdA(flow);
                if (double.IsFinite(gameCdA) && gameCdA > 0) fallbackArea = gameCdA;
            }
            catch
            {
                // Keep the generic guess.
            }
            _aero = new AccelerometerAero(fallbackArea, Remembered.TryGetValue(vehicle.Id, out var r) ? r : null);
            _wasAirborne = false;
        }

        // The accelerometer, every frame (cheap): proper acceleration, body frame → CCF.
        double3 aBody = vehicle.AccelerationBody;
        double3 aCcf = aBody.Transform(body2Ccf);
        double3 rates = states.GetBodyRates();
        ManualControlInputs inputs = _inputs != null ? _inputs(vehicle) : default;
        bool powered = _inputs != null && inputs.EngineOn && inputs.EngineThrottle > 0;
        _aero!.Offer(new AccelerometerSample(_nowSim, position, velocity, mass, new PVec(aCcf.X, aCcf.Y, aCcf.Z),
            rates.Length(), states.Environment.InPhysicsRadius, powered, ChuteDeployed: false, flowBody), model);

        bool contact = vehicle.Situation.HasAnyContact();
        if (contact && _wasAirborne)
            RecordImpact(engine, position, "contact");
        _lastPosition = position;

        if (_simSpeed > _config.PredictMaxWarp)
        {
            Idle($"time warp {_simSpeed:F0}x above predictMaxWarp");
            return;
        }
        if (contact || !Suborbital.CanReachGround(position, velocity, model))
        {
            Idle(contact ? "vehicle on the ground" : "path does not reach the ground");
            return;
        }

        _eligible = true;
        _wasAirborne = true;
        if (nowWall - _lastSnapshotWall >= SnapshotIntervalWall)
        {
            _lastSnapshotWall = nowWall;
            EnsureWorker(engine);
            int ceiling = (int)Math.Round(_config.PredictShare * engine.Residency.StreamingCapacity);
            double minTexel = Core.CubeMap.TexelSize(Math.Min(engine.Selection.MaxLevel, 18), 0.5, 0.5) * 0.5;
            PlannerOptions planner = PrefetchBridge.Planner(ceiling, minTexel);
            CameraModel camera = PrefetchBridge.Camera(VtRuntime.CameraFovRadians, VtRuntime.ViewportHeight, engine.Selection.MaxPixelsPerTexel);
            PredictionSnapshot snapshot = PrefetchBridge.Snapshot(new VehicleState(_nowSim, position, velocity, mass), model,
                _aero.Estimate, camera, planner, tag: vehicle.Id) with { RunDispersion = _config.PredictDispersion };
            _worker!.Submit(snapshot);
            _telemetry?.Snap(_nowSim, nowWall, vehicle.Id, position, velocity, mass, aCcf, _aero, _simSpeed);
        }

        ObserveResult(engine, nowWall, vehicle, position, velocity);
    }

    private static void Idle(string why)
    {
        if (LastSet != null || _stockSet != null)
            _worker?.CancelCurrent();
        LastSet = null;
        _stockSet = null;
        Source = "none";
        Status = "idle: " + why;
    }

    private static void EnsureWorker(StreamingEngine engine)
    {
        if (_worker != null)
            return;
        // The post-processor reads the engine's source and selection through VtRuntime each run: the engine may be
        // released and rebuilt under the worker.
        _worker = new PredictionWorker(TimeSpan.FromSeconds(SnapshotIntervalWall), postProcess: PostProcess);
        Log.Info("Predictor: worker started.");
    }

    private static object? PostProcess(PredictionResult result, CancellationToken token)
    {
        StreamingEngine? engine = VtRuntime.Engine;
        IPageSource? source = VtRuntime.Source;
        if (engine == null || source == null)
            return null;
        int ceiling = (int)Math.Round(_config.PredictShare * engine.Residency.StreamingCapacity);
        return PrefetchBridge.BuildSet(result, engine.Selection, source, Math.Max(64, 2 * ceiling), token);
    }

    /// <summary>Picks up a new worker result (telemetry), or the stock impact when the predictor has none.</summary>
    private static void ObserveResult(StreamingEngine engine, double nowWall, Vehicle vehicle, PVec position, PVec velocity)
    {
        PredictionResult? latest = _worker?.Latest;
        bool fresh = latest != null && Equals(latest.Snapshot.Tag, vehicle.Id) && latest.Payload is PrefetchSet;
        if (fresh && latest!.Sequence != _seenSequence)
        {
            _seenSequence = latest.Sequence;
            _seenWall = nowWall;
            var set = (PrefetchSet)latest.Payload!;
            LastSet = set;
            _telemetry?.Plan(latest, set, _aero!, engine, position, velocity, _nowSim);
        }
        bool usable = LastSet != null && nowWall - _seenWall <= PlanMaxAgeWall
                      && latest is { Nominal.Outcome: not TrajectoryOutcome.NonFinite } && _worker?.LastError == null;
        if (usable)
        {
            Source = "predictor";
            Status = "predicting";
            return;
        }

        LastSet = null;
        if (nowWall - _stockWall >= StockFallbackIntervalWall)
        {
            _stockWall = nowWall;
            _stockSet = StockImpactSet(vehicle, engine);
        }
        Source = _stockSet != null ? "stock impact" : "none";
        Status = _worker?.LastError != null ? $"predictor error ({_worker.LastError.GetType().Name}), {Source}" : $"waiting for a plan, {Source}";
    }

    /// <summary>A one-disc set around the stock flight plan's impact (research 02 source C), or null.</summary>
    private static PrefetchSet? StockImpactSet(Vehicle vehicle, StreamingEngine engine)
    {
        FlightPlan plan = vehicle.FlightPlan;
        if (plan.Patches.Count == 0 || plan.Patches[0] is not { EndTransition: PatchTransition.Impact } patch || VtRuntime.Source is not { } source)
            return null;
        Orbit orbit = patch.Orbit;
        if (orbit.Parent is not Celestial body)
            return null;
        UniverseTime end = patch.EndTime;
        double3 cci = orbit.GetPositionCci(orbit.GetElapsedTimeSincePeriapsis(end));
        double3 ccf = cci.Transform(body.GetCci2Ccf(end));
        if (!(ccf.LengthSquared() > 0))
            return null;
        CoreVec dir = new CoreVec(ccf.X, ccf.Y, ccf.Z).Normalized();
        double toGo = Math.Max(0, end.Seconds() - _nowSim);
        double texel = Core.CubeMap.TexelSize(Math.Min(engine.Selection.MaxLevel, 16), 0.5, 0.5);
        var request = new PrefetchRequest(new ExternalRequest(dir, texel, toGo, 3000), PrefetchKind.Landing);
        PrefetchSet set = PrefetchSet.Build([request], _nowSim, engine.Selection, source, 256);
        return set.WithTelemetry(dir, end.Seconds(), 0, 0, lowConfidence: true, "StockImpact");
    }

    private static PVec? _lastPosition;

    /// <summary>The first contact (or loss) after a predicted descent: log and record it against the plan in force.</summary>
    private static void RecordImpact(StreamingEngine engine, PVec position, string how)
    {
        _wasAirborne = false;
        PrefetchSet? plan = LastSet ?? _stockSet;
        var dir = PrefetchBridge.ToCore(position).Normalized();
        double error = plan?.ImpactDirection is { } predicted ? CoreVec.AngleBetween(predicted, dir) * (_body?.MeanRadius ?? 6_371_000) : double.NaN;
        var coverage = new (int Have, int Total)[8];
        if (VtRuntime.Source is { } source)
            for (int level = 11; level <= 18; level++)
                coverage[level - 11] = PrefetchBridge.ImpactCoverage(engine.Residency.Pool, source, dir, level, _body?.MeanRadius ?? 6_371_000);
        var (lat, lon) = Core.CubeMap.DirectionToLatLon(dir);
        string resident = string.Join(" ", coverage.Select((c, i) => $"L{i + 11} {c.Have}/{c.Total}"));
        LastImpactSummary = string.Create(CultureInfo.InvariantCulture, $"impact ({how}) at {lat:F5}, {lon:F5}: plan error {error:F0} m; resident {resident}");
        Log.Info("Predictor: " + LastImpactSummary);
        _telemetry?.Impact(_nowSim, lat, lon, error, plan, coverage, how);
    }

    /// <summary>What the imagery tick merges this frame (called from the OnPreRender prefix, same frame, after the postfix).</summary>
    public static PrefetchInput CurrentInput()
    {
        double nowWall = Wall.Elapsed.TotalSeconds;
        if (_off || !_eligible)
            return PrefetchInput.None(nowWall);
        PrefetchSet? set = LastSet ?? _stockSet;
        return set == null ? PrefetchInput.None(nowWall) : new PrefetchInput(set, _nowSim, Math.Max(_simSpeed, 1e-3), nowWall);
    }

    /// <summary>The body as plain values, built once per body (§2.2). The atmosphere is sampled ~384 times.</summary>
    private static BodyModel BuildBody(Celestial body)
    {
        var timer = Stopwatch.StartNew();
        double omega = ((IParentBody)body).GetAngularVelocityCci().Length();
        double mu = ((IParentBody)body).Mu;
        double? sea = null;
        try
        {
            DistanceReference? level = body.BodyTemplate.OceanReference?.Level;
            if (body.BodyTemplate.OceanReference != null)
                sea = level != null ? (double)level : 0.0;
        }
        catch
        {
            sea = null;
        }

        AtmosphereTable? table = null;
        PhysicalAtmosphere? atmosphere = ((IParentBody)body).GetPhysicalAtmosphere();
        if (atmosphere != null && AtmosphereTable.TryBuild(h =>
            {
                AtmosphericConditions c = atmosphere.ComputeConditionsAtAltitude(h);
                double t = c.Temperature;
                return new AtmosphereSample(c.Density, t, atmosphere.Mixture.ComputeSpeedOfSound(t), atmosphere.Mixture.ComputeGamma(t));
            }, atmosphere.Height, out table, out Exception? error) == false)
        {
            Log.Warning($"Predictor: the atmosphere of {body.Id} could not be tabulated ({error?.Message}); predicting as airless.");
        }

        double maxTerrain = 9000;
        try
        {
            maxTerrain = body.Terrain.MaxTerrainHeightApprox;
        }
        catch
        {
            // Keep Everest plus.
        }
        Celestial captured = body;
        TerrainHeightFunc terrain = dir =>
        {
            try
            {
                return captured.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: false);
            }
            catch
            {
                return double.NaN;
            }
        };
        var model = new BodyModel(mu, body.MeanRadius, new PVec(0, 0, omega), sea, table, terrain,
            Math.Max(maxTerrain * 1.1, maxTerrain + 1000));
        Log.Info(string.Create(CultureInfo.InvariantCulture,
            $"Predictor: body {body.Id} mu {mu:E4}, R {body.MeanRadius:F0} m, omega {omega:E4} rad/s, sea {sea?.ToString("F0") ?? "none"}, "
            + $"air to {(table != null ? atmosphere!.Height / 1000 : 0):F0} km, max terrain {maxTerrain:F0} m; built in {timer.Elapsed.TotalMilliseconds:F1} ms."));
        return model;
    }

    /// <summary>StarMap unload: stop the worker (joins its thread for up to 5 s) and close the telemetry file.</summary>
    public static void Shutdown()
    {
        _off = true;
        try
        {
            _worker?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Stopping the predictor worker failed: {ex.Message}");
        }
        _worker = null;
        _telemetry?.Dispose();
        _telemetry = null;
    }

    /// <summary>One JSON object per line (tools\prefetch_report reads it). Hand-written: no serializer dependency.</summary>
    private sealed class TelemetryWriter : IDisposable
    {
        private readonly StreamWriter? _out;

        public TelemetryWriter(string path)
        {
            try
            {
                _out = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
                {
                    AutoFlush = true,
                };
                Line(new StringBuilder().Append("{\"event\":\"session\",\"wall\":\"").Append(DateTime.UtcNow.ToString("O")).Append("\"}"));
            }
            catch (Exception ex)
            {
                Log.Warning($"Predictor telemetry off: {path} cannot be opened ({ex.Message}).");
            }
        }

        public void Plan(PredictionResult r, PrefetchSet set, AccelerometerAero aero, StreamingEngine engine, PVec position, PVec velocity, double nowSim)
        {
            if (_out == null) return;
            var (lat, lon) = set.ImpactDirection is { } d ? Core.CubeMap.DirectionToLatLon(d) : (double.NaN, double.NaN);
            int landing = 0, landingResident = 0;
            foreach (PrefetchEntry e in set.Entries)
            {
                if (e.Kind != PrefetchKind.Landing) continue;
                landing++;
                if (engine.Residency.Pool.IsResident(e.Key)) landingResident++;
            }
            var b = new StringBuilder(512).Append("{\"event\":\"plan\"");
            Num(b, "sim", nowSim); Num(b, "ref", set.ReferenceTime); Int(b, "seq", r.Sequence);
            Str(b, "outcome", set.Outcome ?? ""); Num(b, "impact_lat", lat); Num(b, "impact_lon", lon); Num(b, "impact_time", set.ImpactTime);
            Num(b, "ellipse_a", set.EllipseSemiMajor); Num(b, "ellipse_b", set.EllipseSemiMinor); Bool(b, "low_conf", set.LowConfidence);
            Int(b, "pages", set.Entries.Length); Int(b, "landing_pages", landing); Int(b, "landing_resident", landingResident);
            Num(b, "compute_ms", r.ComputeMilliseconds); Num(b, "build_ms", set.BuildMilliseconds);
            Num(b, "cda", aero.Estimate.CdA); Num(b, "lift_to_drag", aero.Estimate.LiftToDrag); Bool(b, "measured", aero.Estimate.FromMeasurement);
            Int(b, "accepted", aero.AcceptedCount); Str(b, "verdict", aero.LastVerdict.ToString());
            Num(b, "alt", position.Length - (r.Snapshot.Body.MeanRadius)); Num(b, "speed", velocity.Length);
            Int(b, "floor", engine.Prefetch.Floor); Int(b, "prefetch_outstanding", engine.Residency.PrefetchOutstandingCount);
            Num(b, "latency", engine.Residency.LatencyEstimateSeconds); Int(b, "camera_budget", engine.LastCameraBudget);
            Line(b.Append('}'));
        }

        public void Snap(double sim, double wall, string vehicle, PVec p, PVec v, double mass, double3 accelCcf, AccelerometerAero aero, double simSpeed)
        {
            if (_out == null) return;
            var b = new StringBuilder(384).Append("{\"event\":\"snap\"");
            Num(b, "sim", sim); Num(b, "wall", wall); Str(b, "vehicle", vehicle);
            Vec(b, "pos", p.X, p.Y, p.Z); Vec(b, "vel", v.X, v.Y, v.Z); Num(b, "mass", mass);
            Vec(b, "accel", accelCcf.X, accelCcf.Y, accelCcf.Z); Num(b, "q", aero.LastDynamicPressure);
            Str(b, "verdict", aero.LastVerdict.ToString()); Num(b, "cda", aero.Estimate.CdA); Num(b, "cla", aero.Estimate.ClA);
            Num(b, "bank", aero.Estimate.Bank); Bool(b, "measured", aero.Estimate.FromMeasurement); Num(b, "sim_speed", simSpeed);
            Line(b.Append('}'));
        }

        public void Residency(double sim, double wall, Core.PageKey key, string what, bool planned)
        {
            if (_out == null) return;
            var b = new StringBuilder(128).Append("{\"event\":\"res\"");
            Num(b, "sim", sim); Num(b, "wall", wall); Int(b, "face", key.Face); Int(b, "level", key.Level);
            Int(b, "x", key.X); Int(b, "y", key.Y); Str(b, "ev", what); Bool(b, "planned", planned);
            Line(b.Append('}'));
        }

        public void Frame(double sim, double wall, StreamingEngine engine, FrameUpdate update, VtRuntime.FrameStats stats)
        {
            if (_out == null) return;
            var b = new StringBuilder(256).Append("{\"event\":\"frame\"");
            Num(b, "sim", sim); Num(b, "wall", wall); Int(b, "wanted", engine.LastWantedCount); Int(b, "over_capacity", update.OverCapacity);
            Int(b, "deferred", update.Deferred); Int(b, "outstanding", engine.Residency.OutstandingCount);
            Int(b, "prefetch_outstanding", engine.Residency.PrefetchOutstandingCount); Int(b, "camera_budget", engine.LastCameraBudget);
            Int(b, "floor", engine.Prefetch.Floor); Num(b, "tick_ms", engine.LastTickMilliseconds); Int(b, "nadir_level", stats.NadirLevel);
            Int(b, "face", stats.Face);
            Line(b.Append('}'));
        }

        public void Impact(double sim, double lat, double lon, double errorMetres, PrefetchSet? plan, (int Have, int Total)[] coverage, string how)
        {
            if (_out == null) return;
            var b = new StringBuilder(256).Append("{\"event\":\"impact\"");
            Str(b, "how", how);
            Num(b, "sim", sim); Num(b, "lat", lat); Num(b, "lon", lon); Num(b, "plan_error_m", errorMetres);
            Int(b, "plan_seq", plan?.Sequence ?? -1); Str(b, "plan_outcome", plan?.Outcome ?? "");
            b.Append(",\"coverage\":{");
            for (int i = 0; i < coverage.Length; i++)
                b.Append(i > 0 ? "," : "").Append("\"L").Append(i + 11).Append("\":[").Append(coverage[i].Have).Append(',').Append(coverage[i].Total).Append(']');
            Line(b.Append("}}"));
        }

        private void Line(StringBuilder b)
        {
            try
            {
                _out?.WriteLine(b.ToString());
            }
            catch
            {
                // A full disk must not take the predictor down.
            }
        }

        private static void Num(StringBuilder b, string k, double v) =>
            b.Append(",\"").Append(k).Append("\":").Append(double.IsFinite(v) ? v.ToString("R", CultureInfo.InvariantCulture) : "null");
        private static void Vec(StringBuilder b, string k, double x, double y, double z) =>
            b.Append(",\"").Append(k).Append("\":[").Append(x.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(y.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(z.ToString("R", CultureInfo.InvariantCulture)).Append(']');
        private static void Int(StringBuilder b, string k, long v) => b.Append(",\"").Append(k).Append("\":").Append(v);
        private static void Bool(StringBuilder b, string k, bool v) => b.Append(",\"").Append(k).Append("\":").Append(v ? "true" : "false");
        private static void Str(StringBuilder b, string k, string v) =>
            b.Append(",\"").Append(k).Append("\":\"").Append(v.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');

        public void Dispose()
        {
            try
            {
                _out?.Dispose();
            }
            catch
            {
                // Closing at unload.
            }
        }
    }
}

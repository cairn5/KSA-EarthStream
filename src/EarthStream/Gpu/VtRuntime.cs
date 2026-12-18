using System.Reflection;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Packs;
using EarthStream.Core.Residency;
using EarthStream.Heights;
using EarthStream.OnDemand;
using EarthStream.Params;
using EarthStream.Prediction;
using EarthStream.Shader;
using EarthStream.Streaming;
using HarmonyLib;
using KSA;

namespace EarthStream.Gpu;

/// <summary>
/// Runs the virtual texture inside the game from a prefix on PlanetRenderer.OnPreRender (research 01 hook #6):
/// selects pages for the main camera, uploads what arrived, keeps the clip-stack tables current and publishes the
/// handles and window origins for the parameter block.
/// </summary>
/// <remarks>
/// <para>Lazy and gated. Installing only patches the hook. Each frame the prefix first checks that our Planet.frag
/// is in place (<see cref="PlanetShaderSwap.IsActive"/>), that the parameter channel works and that the main camera
/// is within <see cref="EarthStreamConfig.ActivationAltitudeKm"/> of the streamed body. Until all three hold, nothing
/// is opened, read or allocated. The first frame they do, the layers are opened on a worker (pack indices are a
/// few MB); the first such frame after that creates the engine (IO threads) and the GPU pool and tables.</para>
/// <para>Once running it keeps running while the camera is elsewhere (idle ticks: no new requests). If the shader
/// swap is reverted, everything is released: IO threads stopped, packs closed, GPU images handed to the retire
/// queue; it starts again lazily if the swap comes back. <see cref="Stop"/> (fail-soft) and
/// <see cref="Shutdown"/> (unload) release it for the session.</para>
/// <para>Any exception switches the whole of EarthStream off (<see cref="FailSoft"/>); the planet draws stock.</para>
/// </remarks>
internal static class VtRuntime
{
    private static readonly object Gate = new();
    private static EarthStreamConfig _config = new();
    private static bool _installed;

    /// <summary>Set by <see cref="Stop"/> and <see cref="Shutdown"/>: nothing starts again this session.</summary>
    private static volatile bool _stopped;

    /// <summary>Bumped by every release, so a layer-opening worker from before it knows its result is unwanted.</summary>
    private static int _generation;

    private static bool _opening;
    private static bool _openFailed;

    /// <summary>Frames spent waiting for the heights to arm or give up before the imagery root is chosen.</summary>
    private static int _rootWaitFrames;
    private const int RootWaitFrames = 900;
    private static LayerCatalog? _catalog;
    private static StreamingEngine? _engine;
    private static CoverageFillSource? _source;
    private static SitePhotoSource? _photos;
    private static VtGpu? _gpu;
    private static FacilityGpu? _facility;
    private static Task<IReadOnlyList<EarthStream.Core.Sites.SitePlate>>? _plates;
    private const double SiteLoadM = 40_000, SiteReleaseM = 60_000;

    /// <summary>What the UpdateUvOffsets postfix copies into each viewport's block this frame.</summary>
    public static VtBlockState Block { get; } = new();

    public static string Status { get; private set; } = "off";
    public static StreamingEngine? Engine => _engine;
    public static VtGpu? Gpu => _gpu;
    public static CoverageFillSource? Source => _source;
    public static FrameStats Last { get; private set; }

    /// <summary>The main viewport's vertical field of view (radians) and height, for the predictor's camera model.</summary>
    public static double CameraFovRadians { get; private set; } = double.NaN;
    public static int ViewportHeight { get; private set; }

    public readonly record struct FrameStats(int Uploads, int OverCapacity, int Deferred, int Wanted, double TickMs, int Face, int NadirLevel,
        int DeferredLoads = 0, int WaitingForBake = 0);

    /// <summary>The camera's nadir on the cube (face -1 when the camera is not over the body), for the on-demand window.</summary>
    public readonly record struct NadirPoint(int Face, double U, double V);

    public static NadirPoint Nadir { get; private set; } = new(-1, 0, 0);

    /// <summary>The finest level the camera's selection wants at the nadir this frame, -1 if none.</summary>
    public static int NadirWantedLevel { get; private set; } = -1;

    /// <summary>The camera's height above the game's terrain under it, km (NaN when the camera is not over the body).</summary>
    public static double CameraHeightKm { get; private set; } = double.NaN;

    /// <summary>Settings the EarthStream window may change at run time.</summary>
    public static float Opacity { get => Block.Opacity; set => Block.Opacity = value; }
    public static float LevelBias { get => Block.LevelBias; set => Block.LevelBias = value; }
    public static float ColourMatch { get => Block.ColourMatch; set => Block.ColourMatch = value; }
    public static float MaterialSuppression { get => Block.MaterialSuppression; set => Block.MaterialSuppression = value; }
    public static bool BicubicMagnify { get => Block.MagnifyFilter > 0.5f; set => Block.MagnifyFilter = value ? 1f : 0f; }
    /// <summary>The shader's base composite can be switched off for an A/B; the IO-side fill keeps its class split.</summary>
    public static bool BaseComposite { get => Block.BaseMaxLevel >= 0; set => Block.BaseMaxLevel = value ? (Source?.BaseMaxLevel ?? -1) : -1; }

    public static bool Install(Harmony harmony, EarthStreamConfig config)
    {
        _config = config;
        if (config.SafeMode)
        {
            Status = "off (safe mode)";
            return true;
        }
        if (!config.Streaming)
        {
            Status = "off (streaming = false)";
            return true;
        }
        if (config.Variant != ShaderVariant.Streaming)
        {
            Status = $"off (shaderVariant is {config.Variant}, imagery needs \"vt\")";
            Log.Info($"Imagery streaming is off: {Status}.");
            return true;
        }

        MethodInfo? target = AccessTools.DeclaredMethod(typeof(PlanetRenderer), nameof(PlanetRenderer.OnPreRender),
            [typeof(ReadOnlySpan<IViewport>), typeof(CommandBuffer), typeof(int)]);
        if (target == null)
        {
            Status = "off (PlanetRenderer.OnPreRender not found)";
            Log.Warning($"Imagery streaming not installed: {Status}; the planet stays stock.");
            return false;
        }

        Block.LevelBias = config.LevelBias;
        Block.ColourMatch = config.ColourMatch;
        Block.ColourGain = config.ColourGain;
        Block.DetailFadeStartLevel = config.DetailFadeStartLevel;
        Block.DetailFadeEndLevel = config.DetailFadeEndLevel;
        Block.Opacity = config.ImageryOpacity;
        Block.MagnifyFilter = config.BicubicMagnify ? 1f : 0f;
        Block.MaterialSuppression = config.MaterialSuppression;
        Block.StockMatchMip = config.StockMatchMip;
        Block.MaxLevel = Math.Min(config.MaxLevel, ClipStack.MaxLevel);

        OnDemandRuntime.Configure(config);
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(VtRuntime), nameof(OnPreRenderPrefix)));
        _installed = true;
        Status = $"asleep (wakes within {config.ActivationAltitudeKm:F0} km of {config.Body} while Planet.frag is swapped)";
        return true;
    }

    private static void OnPreRenderPrefix(PlanetRenderer __instance, CommandBuffer commandBuffer, int frameIndex)
    {
        FrameProbe.FrameBoundary();
        using var probe = FrameProbe.Time(FrameProbe.Section.Vt);
        if (_stopped || !_installed || FailSoft.Disabled)
            return;
        try
        {
            Frame(__instance, commandBuffer, frameIndex);
        }
        catch (Exception ex)
        {
            FailSoft.Trip("PlanetRenderer.OnPreRender prefix (imagery streaming)", ex);
        }
    }

    private static void ReleaseFacility()
    {
        Block.FacilityHandle = -1;
        Block.FacilityFade = -1;
        Block.Site = null;
        var old = _facility;
        _facility = null;
        old?.Dispose();
    }

    private static void Frame(PlanetRenderer renderer, CommandBuffer commandBuffer, int frameIndex)
    {
        if (!PlanetShaderSwap.IsActive || !ParamsChannel.Healthy)
        {
            if (_engine != null || _gpu != null || _catalog != null || _opening)
                Release("Planet.frag is no longer the EarthStream splice", stopping: false, releaseGpu: true);
            return;
        }

        IGameViewport viewport = Program.MainViewport;
        Camera camera = viewport.GetCamera();
        Celestial? body = camera.NearbyCelestial ?? renderer.ViewportData(viewport).NearbyCelestial;
        bool over = body != null && body.Id == _config.Body && !camera.Orthographic;
        double3 cameraCcf = default;
        bool near = false;
        if (over)
        {
            cameraCcf = body!.GetPositionCce(camera.PositionEcl).Transform(body.GetCce2Ccf());
            double altitudeKm = (cameraCcf.Length() - body.MeanRadius) / 1000.0;
            near = altitudeKm < _config.ActivationAltitudeKm;
        }

        if (_engine == null)
        {
            // Nothing exists yet, or it was released: wake only for a camera that wants imagery.
            if (!near || !EnsureLayers())
                return;
            if (!CreateEngine(renderer))
                return;
        }
        StreamingEngine engine = _engine!;
        FrameProbe.Extra ??= () => _engine is { } e
            ? $"wanted camera {e.LastCameraWanted} total {e.LastWantedCount} budget {e.LastCameraBudget}, deferred {e.Residency.DeferredCount}; " +
              $"select pops {e.LastSelection.Pops} data {e.LastSelection.DataNodes} cap {e.LastSelection.CapHit}, catalog calls {e.LastSelection.CatalogCalls} " +
              $"{e.LastSelection.CatalogMs:F1} ms"
            : "no engine";

        FrameUpdate update;
        // On-demand ready events and look-ahead first, so pages that became ready are requested in this frame's tick.
        PrefetchInput prefetch = over ? PredictorRuntime.CurrentInput() : PrefetchInput.None(double.NaN);
        if (_source != null)
        {
            using var pumpProbe = FrameProbe.Time(FrameProbe.Section.OnDemandPump);
            OnDemandRuntime.Pump(engine, _source, prefetch);
            Clutter.VegetationRuntime.Pump(); // last frame's nadir: the window follows the camera
        }
        var tickProbe = FrameProbe.Time(FrameProbe.Section.Tick);

        if (over)
        {
            var position = new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z);
            int face = CubeMap.DirectionToFaceUv(position, out double u, out double v);
            // Terrain height under the camera, km above the mean sphere, maintained by the game for the main viewport.
            double ground = camera.NearbyCelestialTerrainHeight * 1000.0;
            var view = new CameraView(position, camera.GetFieldOfView(), Math.Max(1, viewport.Height),
                double.IsFinite(ground) ? Math.Max(0, ground) : 0);
            CameraFovRadians = camera.GetFieldOfView();
            ViewportHeight = Math.Max(1, viewport.Height);
            update = engine.Tick(new StreamingView(view, face, u, v), prefetch);
            FrameProbe.Add(FrameProbe.Section.Select, engine.LastSelectTicks);
            FrameProbe.Add(FrameProbe.Section.Merge, engine.LastMergeTicks);
            FrameProbe.Add(FrameProbe.Section.Residency, engine.LastResidencyTicks);
            FrameProbe.Add(FrameProbe.Section.Clip, engine.LastClipTicks);
            Last = new FrameStats(update.Uploads.Count, update.OverCapacity, update.Deferred, engine.LastWantedCount,
                engine.LastTickMilliseconds, face, NadirLevel(engine, u, v), update.DeferredLoads, engine.Residency.DeferredCount);
            Nadir = new NadirPoint(face, u, v);
            NadirWantedLevel = engine.WantedLevelAt(face, u, v);
            CameraHeightKm = (cameraCcf.Length() - body!.MeanRadius - (double.IsFinite(view.GroundElevationMeters) ? view.GroundElevationMeters : 0)) / 1000.0;
            PredictorRuntime.AfterTick(engine, update);
        }
        else
        {
            update = engine.TickIdle();
            Nadir = new NadirPoint(-1, 0, 0);
            NadirWantedLevel = -1;
            CameraHeightKm = double.NaN;
        }

        tickProbe.Dispose();
        var uploadProbe = FrameProbe.Time(FrameProbe.Section.Upload);
        // Record uploads every dirty table in this same command buffer, so once the clip stack has a face its
        // tables are on the GPU before any draw of this frame reads them.
        _gpu!.Record(commandBuffer, frameIndex, update, engine.Clip);
        if (over && _config.Body == "Earth")
        {
            var ccf = new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z);
            _plates ??= Task.Run(() => EarthStream.Core.Sites.SitePlate.Find(_config.SiteRoots, m => Log.Warning("Launch site ground left out: " + m)));
            double Distance(EarthStream.Core.Sites.SitePlate p) => (ccf - p.Up * body!.MeanRadius).Length;
            // One plate at a time, the nearest. The one shown stays until another is clearly nearer.
            EarthStream.Core.Sites.SitePlate? nearest = null;
            if (_plates.IsCompletedSuccessfully)
                foreach (EarthStream.Core.Sites.SitePlate p in _plates.Result)
                    if (nearest == null || Distance(p) < Distance(nearest)) nearest = p;
            if (_facility is { } shown && (Distance(shown.Plate) > SiteReleaseM
                || nearest != null && nearest != shown.Plate && Distance(nearest) < 0.8 * Distance(shown.Plate)))
                ReleaseFacility();
            if (_facility == null && nearest != null && Distance(nearest) < SiteLoadM)
                _facility = new FacilityGpu(nearest);
            if (_facility != null)
            {
                Block.FacilityHandle = _facility.Record(commandBuffer, frameIndex);
                Block.FacilityFade = _facility.Fade;
                Block.Site = _facility.Plate;
            }
        }
        Publish(engine, over && engine.Clip.Face >= 0);
        Clutter.VegetationRuntime.Record(commandBuffer, frameIndex);
        uploadProbe.Dispose();
        using var nightProbe = FrameProbe.Time(FrameProbe.Section.Night);
        Night.NightRuntime.Frame(commandBuffer, frameIndex, over ? body : null, over ? new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z) : null);
    }

    /// <summary>
    /// True once the layers are open. The first call starts opening them on a worker (the first pyramid IO of the
    /// session); later calls just look.
    /// </summary>
    private static bool EnsureLayers()
    {
        lock (Gate)
        {
            if (_catalog != null)
                return true;
            if (_opening || _openFailed || _stopped)
                return false;
            // The heights root holds imagery baked for real ground (sea kept); it is only right once they are armed.
            // They settle within a frame or two of the first renderer; the cap covers a hook that never runs.
            if (!HeightRuntime.Settled && ++_rootWaitFrames < RootWaitFrames)
            {
                Status = "waiting for the heights to arm before choosing the pyramid";
                return false;
            }
            _opening = true;
            int generation = _generation;
            string root = HeightRuntime.ImageryRoot(_config);
            Status = "opening layers";
            Task.Run(() => OpenLayers(root, generation));
            return false;
        }
    }

    private static void OpenLayers(string root, int generation)
    {
        LayerCatalog? catalog = null;
        try
        {
            catalog = LayerCatalog.Open(root, m => Log.Info("Layers: " + m));
            catalog.Preload(m => Log.Warning("Layers: " + m));
            // The on-demand layers are registered always (the layer set is fixed from here on), even with an empty cache.
            OnDemandRuntime.Start(_config);
            if (!catalog.OfKind("albedo").Any() && !OnDemandRuntime.Active)
            {
                Log.Warning($"Imagery streaming: no albedo layers under {root}; imagery stays off this session.");
                Finish(ok: false, $"off (no albedo layers under {root})");
                return;
            }
            int night = catalog.OfKind("night").Count();
            if (night > 0)
                Log.Info($"Layers: {night} night layer(s) found; night lights are a later milestone and are not streamed yet.");
            Finish(ok: true, "layers open, waiting for the next frame near the body");
        }
        catch (Exception ex)
        {
            Log.Error($"Imagery streaming: opening layers under {root} failed: {ex}");
            Finish(ok: false, "off (opening layers failed)");
        }
        finally
        {
            // Still ours unless Finish handed it over: no albedo, an error, or a release/stop while opening.
            catalog?.Dispose();
        }

        void Finish(bool ok, string status)
        {
            lock (Gate)
            {
                if (generation != _generation || _stopped)
                    return; // released or stopped meanwhile: the result is unwanted
                _opening = false;
                Status = status;
                if (!ok)
                {
                    _openFailed = true;
                    return;
                }
                _catalog = catalog;
                catalog = null;
            }
        }
    }

    /// <summary>The resident level serving the camera's nadir (stats and the window), -1 if none.</summary>
    private static int NadirLevel(StreamingEngine engine, double u, double v) =>
        engine.Clip.LookupDrawn(ClipStack.MaxLevel, u, v) is { IsValid: true } e ? e.Level : -1;

    /// <summary>
    /// Builds the engine (IO threads) and the GPU side. The fields are assigned only once all of it exists; if a
    /// step throws, what the earlier steps created is disposed before the exception goes on to <see cref="FailSoft"/>.
    /// </summary>
    private static bool CreateEngine(PlanetRenderer renderer)
    {
        Renderer device = Program.GetRenderer() ?? throw new InvalidOperationException("no renderer");
        int maxLayers = device.PhysicalDevice.GetProperties().Limits.MaxImageArrayLayers;
        int slots = Math.Min(Math.Min(_config.PoolPages, maxLayers), PageTableEntry.MaxSlots);
        if (slots < 64)
        {
            Log.Warning($"Imagery streaming: the GPU allows only {maxLayers} image array layers and the page pool needs at least 64; imagery stays off.");
            Stop("the GPU has too few image array layers");
            return false;
        }
        if (slots < _config.PoolPages)
            Log.Warning($"Imagery streaming: poolPages {_config.PoolPages} clamped to {slots} (GPU maxImageArrayLayers {maxLayers}).");

        var settings = new StreamingSettings
        {
            PoolPages = slots,
            UploadsPerFrame = _config.UploadsPerFrame,
            IoThreads = _config.IoThreads,
            CameraPages = _config.CameraPages,
            PixelsPerTexel = _config.PixelsPerTexel,
            MaxLevel = _config.MaxLevel,
            FadeSeconds = _config.FadeSeconds,
            FaceSlots = _config.FaceSlots,
            BackgroundSelection = true,
            Prefetch = new PrefetchSettings
            {
                Share = _config.Predict ? _config.PredictShare : 0,
                LeadSeconds = _config.PredictLeadSeconds,
            },
        };

        // On-demand layers join the albedo stack by priority; the local packs they replace stay out (onDemandReplacesLocal).
        IReadOnlyList<ExtraAlbedoLayer> extra = OnDemandRuntime.AlbedoLayers();
        PackLayer[] kept = _catalog!.OfKind("albedo").Where(l => !OnDemandRuntime.Replaces(l.Info.Name)).ToArray();
        foreach (PackLayer left in _catalog.OfKind("albedo").Except(kept))
            Log.Info($"Layers: {left.Info.Name} left out, replaced by on-demand imagery (onDemandReplacesLocal = true).");
        int baseMax = _config.BaseMaxLevel == EarthStreamConfig.BaseLevelAuto
            ? LayerCatalog.AutoBaseMaxLevel(kept.Select(l => (l.Info.MinLevel, l.Info.MaxLevel)).Concat(extra.Select(e => (e.MinLevel, e.MaxLevel))),
                ClipStack.MinLevel)
            : _config.BaseMaxLevel;
        Block.BaseMaxLevel = baseMax;
        Log.Info($"Imagery streaming: base-class max level {(baseMax < 0 ? "off" : "L" + baseMax)}; albedo layers "
                 + string.Join(", ", kept.Select(l => $"{l.Info.Name} ({l.Info.Priority})").Concat(extra.Select(e => $"{e.Name} ({e.Priority}, on demand)"))) + ".");
        CoverageFillSource source = _catalog.CreateAlbedoSource(baseMax, extra, l => !kept.Contains(l))
            ?? throw new InvalidOperationException("no albedo layer is left (local or on demand)");
        var photos = new SitePhotoSource(source, m => Log.Warning("Site imagery: " + m));
        StreamingEngine? engine = null;
        VtGpu gpu;
        try
        {
            foreach (var site in Buildings.BuildingRuntime.Sites) site.AddPhotoLayer(photos);
            engine = new StreamingEngine(photos, settings, m => Log.Warning("Residency: " + m));
            engine.Start();
            gpu = new VtGpu(device, renderer.TextureSystem, slots, settings.UploadsPerFrame);
        }
        catch
        {
            // VtGpu cleans up after its own constructor; the engine's IO threads are ours to stop.
            engine?.Dispose();
            photos.Dispose();
            throw;
        }

        _photos = photos;
        _source = source;
        _engine = engine;
        _gpu = gpu;
        Block.PoolHandle = gpu.PoolHandle;
        Block.TableHandle = gpu.TableHandle;
        Status = "streaming";
        Log.Info($"Imagery streaming started: {slots} pool pages ({gpu.PoolBytes / (1024 * 1024)} MiB with mips), "
                 + $"{settings.UploadsPerFrame} uploads/frame, {settings.IoThreads} IO threads, "
                 + $"{engine.Residency.PinnedTargetCount} pinned pages, bindless pool {gpu.PoolHandle}, tables {gpu.TableHandle}.");
        return true;
    }

    /// <summary>Copies the clip stack's windows into the block state the parameter channel reads.</summary>
    private static void Publish(StreamingEngine engine, bool ready)
    {
        ClipStack clip = engine.Clip;
        Block.Face = clip.Face;
        for (int s = 0; s < ClipStack.FaceSlots; s++)
            Block.SlotFaces[s] = clip.SlotFace(s);
        for (int t = 0; t < ClipStack.SlotTableCount; t++)
        {
            ref VtBlockState.Origin o = ref Block.Origins[t];
            o.Valid = clip.IsValid(t);
            PageTableWindow w = clip.Window(t);
            o.X = w.OriginX;
            o.Y = w.OriginY;
            o.Level = w.Level;
        }
        Block.Ready = ready;
    }

    /// <summary>
    /// Stops the IO threads, closes the packs and lets go of the GPU images. The images go to the retire queue only
    /// when <paramref name="releaseGpu"/> is set and the parameter channel is healthy: its next block for every
    /// viewport no longer names them, and the queue waits out the frames already in flight. Otherwise a block on
    /// the GPU may still name them, so they are kept (unreferenced) until the process ends rather than freed under
    /// a draw.
    /// </summary>
    private static void Release(string reason, bool stopping, bool releaseGpu)
    {
        Block.Ready = false;

        LayerCatalog? catalog;
        StreamingEngine? engine;
        SitePhotoSource? photos;
        VtGpu? gpu;
        lock (Gate)
        {
            _generation++; // an opening worker still running disposes its own result
            if (stopping)
                _stopped = true;
            _opening = false;
            catalog = _catalog;
            engine = _engine;
            gpu = _gpu;
            _catalog = null;
            _engine = null;
            _gpu = null;
            photos = _photos;
            _photos = null;
            _source = null;
        }

        bool hadAnything = catalog != null || engine != null || gpu != null;
        Exception? first = null;
        // Engine first: its IO workers read the packs the catalog owns.
        Try(() => engine?.Dispose());
        Try(() => photos?.Dispose());
        Try(() => catalog?.Dispose());
        if (gpu != null)
        {
            if (releaseGpu && ParamsChannel.Healthy)
            {
                Block.PoolHandle = -1;
                Block.TableHandle = -1;
                Try(ReleaseFacility);
                Try(gpu.Dispose);
            }
            else
            {
                Log.Info("Imagery streaming: the page pool and tables are kept until the game exits, because a parameter block "
                         + "already on the GPU may still name them.");
            }
        }

        if (stopping)
            Try(() => Night.NightRuntime.Shutdown(reason, releaseGpu && ParamsChannel.Healthy));
        if (stopping)
            Try(OnDemandRuntime.Shutdown); // releases the cache root; while only asleep it keeps baking and stays registered
        Status = stopping ? $"off ({reason})" : $"asleep ({reason})";
        if (hadAnything)
            Log.Info($"Imagery streaming released: {reason}.");
        if (first != null)
            Log.Warning($"Imagery streaming: releasing its resources partly failed: {first.Message}");

        void Try(Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }
    }

    /// <summary>Releases everything and keeps the imagery off for the rest of the session (fail-soft).</summary>
    public static void Stop(string reason) => Release(reason, stopping: true, releaseGpu: true);

    /// <summary>
    /// StarMap unload: stop the IO workers and close the packs. The GPU images are kept: the hooks are about to be
    /// removed, so the parameter channel stops writing and the last block on the GPU keeps naming them.
    /// </summary>
    public static void Shutdown() => Release("unloaded", stopping: true, releaseGpu: false);
}

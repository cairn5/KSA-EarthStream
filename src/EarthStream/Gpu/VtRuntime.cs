using System.Reflection;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Params;
using EarthStream.Shader;
using EarthStream.Streaming;
using HarmonyLib;
using KSA;

namespace EarthStream.Gpu;

/// <summary>
/// Runs the virtual texture inside the game: opens the layers on a worker at load, then once per frame (prefix on
/// PlanetRenderer.OnPreRender, research 01 hook #6) selects pages for the main camera, uploads what arrived, keeps
/// the clip-stack tables current and publishes the handles and window origins for the parameter block.
/// </summary>
/// <remarks>
/// Fail soft: anything that throws turns the imagery off for the session (logged once) and the planet draws stock.
/// GPU resources are created once per process on the first frame after the layers are open; the renderer itself
/// is rebuilt on system swaps, but the device and the bindless library are not, so nothing here depends on it.
/// </remarks>
internal static class VtRuntime
{
    private static EarthStreamConfig _config = new();
    private static volatile LayerCatalog? _catalog;
    private static StreamingEngine? _engine;
    private static CoverageFillSource? _source;
    private static VtGpu? _gpu;
    private static bool _failed;

    /// <summary>What the UpdateUvOffsets postfix copies into each viewport's block this frame.</summary>
    public static VtBlockState Block { get; } = new();

    public static string Status { get; private set; } = "off";
    public static StreamingEngine? Engine => _engine;
    public static VtGpu? Gpu => _gpu;
    public static CoverageFillSource? Source => _source;
    public static FrameStats Last { get; private set; }

    public readonly record struct FrameStats(int Uploads, int OverCapacity, int Deferred, int Wanted, double TickMs, int Face, int NadirLevel);

    /// <summary>Settings the EarthStream window may change at run time.</summary>
    public static float Opacity { get => Block.Opacity; set => Block.Opacity = value; }
    public static float LevelBias { get => Block.LevelBias; set => Block.LevelBias = value; }
    public static float ColourMatch { get => Block.ColourMatch; set => Block.ColourMatch = value; }

    public static bool Install(Harmony harmony, EarthStreamConfig config)
    {
        _config = config;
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
        Block.MaxLevel = Math.Min(config.MaxLevel, ClipStack.MaxLevel);

        harmony.Patch(target, prefix: new HarmonyMethod(typeof(VtRuntime), nameof(OnPreRenderPrefix)));
        Status = "opening layers";
        string root = config.PyramidPath;
        // Opening reads every pack index (a few MB): keep it off the main thread.
        Task.Run(() => OpenLayers(root));
        return true;
    }

    private static void OpenLayers(string root)
    {
        try
        {
            var catalog = LayerCatalog.Open(root, m => Log.Info("Layers: " + m));
            catalog.Preload(m => Log.Warning("Layers: " + m));
            if (!catalog.OfKind("albedo").Any())
            {
                Status = $"off (no albedo layers under {root})";
                Log.Warning($"Imagery streaming: {Status}.");
                catalog.Dispose();
                return;
            }
            int night = catalog.OfKind("night").Count();
            if (night > 0)
                Log.Info($"Layers: {night} night layer(s) found; night lights are a later milestone and are not streamed yet.");
            _catalog = catalog;
            Status = "layers open, waiting for the first frame";
        }
        catch (Exception ex)
        {
            Status = "off (opening layers failed)";
            Log.Error($"Imagery streaming: opening layers under {root} failed: {ex}");
        }
    }

    private static void OnPreRenderPrefix(PlanetRenderer __instance, CommandBuffer commandBuffer, int frameIndex)
    {
        if (_failed || _catalog == null)
            return;
        try
        {
            Frame(__instance, commandBuffer, frameIndex);
        }
        catch (Exception ex)
        {
            Fail($"failed and is off for this session: {ex}");
        }
    }

    private static void Frame(PlanetRenderer renderer, CommandBuffer commandBuffer, int frameIndex)
    {
        if (_engine == null && !CreateEngine(renderer))
            return;
        StreamingEngine engine = _engine!;

        IGameViewport viewport = Program.MainViewport;
        Camera camera = viewport.GetCamera();
        Celestial? body = camera.NearbyCelestial ?? renderer.ViewportData(viewport).NearbyCelestial;
        bool over = body != null && body.Id == _config.Body && !camera.Orthographic;

        FrameUpdate update;
        if (over)
        {
            double3 cameraCcf = body!.GetPositionCce(camera.PositionEcl).Transform(body.GetCce2Ccf());
            var position = new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z);
            int face = CubeMap.DirectionToFaceUv(position, out double u, out double v);
            // Terrain height under the camera, km above the mean sphere, maintained by the game for the main viewport.
            double ground = camera.NearbyCelestialTerrainHeight * 1000.0;
            var view = new CameraView(position, camera.GetFieldOfView(), Math.Max(1, viewport.Height),
                double.IsFinite(ground) ? Math.Max(0, ground) : 0);
            update = engine.Tick(new StreamingView(view, face, u, v));
            Last = new FrameStats(update.Uploads.Count, update.OverCapacity, update.Deferred, engine.LastWantedCount,
                engine.LastTickMilliseconds, face, NadirLevel(engine, u, v));
        }
        else
        {
            update = engine.TickIdle();
        }

        // Record uploads every dirty table in this same command buffer, so once the clip stack has a face its
        // tables are on the GPU before any draw of this frame reads them.
        _gpu!.Record(commandBuffer, frameIndex, update, engine.Clip);
        Publish(engine, over && engine.Clip.Face >= 0);
    }

    /// <summary>The resident level serving the camera's nadir (stats and the window), -1 if none.</summary>
    private static int NadirLevel(StreamingEngine engine, double u, double v) =>
        engine.Clip.Lookup(ClipStack.MaxLevel, u, v) is { IsValid: true } e ? e.Level : -1;

    private static bool CreateEngine(PlanetRenderer renderer)
    {
        Renderer device = Program.GetRenderer() ?? throw new InvalidOperationException("no renderer");
        int maxLayers = device.PhysicalDevice.GetProperties().Limits.MaxImageArrayLayers;
        int slots = Math.Min(Math.Min(_config.PoolPages, maxLayers), PageTableEntry.MaxSlots);
        if (slots < 64)
        {
            Fail($"the GPU allows only {maxLayers} image array layers; the page pool needs at least 64");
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
            FadeFrames = _config.FadeFrames,
        };

        _source = _catalog!.CreateAlbedoSource()!;
        _engine = new StreamingEngine(_source, settings, m => Log.Warning("Residency: " + m));
        _engine.Start();
        _gpu = new VtGpu(device, renderer.TextureSystem, slots, settings.UploadsPerFrame);
        Block.PoolHandle = _gpu.PoolHandle;
        Block.TableHandle = _gpu.TableHandle;
        Status = "streaming";
        Log.Info($"Imagery streaming started: {slots} pool pages ({_gpu.PoolBytes / (1024 * 1024)} MiB with mips), "
                 + $"{settings.UploadsPerFrame} uploads/frame, {settings.IoThreads} IO threads, "
                 + $"{_engine.Residency.PinnedTargetCount} pinned pages, bindless pool {_gpu.PoolHandle}, tables {_gpu.TableHandle}.");
        return true;
    }

    /// <summary>Copies the clip stack's windows into the block state the parameter channel reads.</summary>
    private static void Publish(StreamingEngine engine, bool ready)
    {
        ClipStack clip = engine.Clip;
        Block.Face = clip.Face;
        for (int t = 0; t < ClipStack.TableCount; t++)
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

    private static void Fail(string message)
    {
        _failed = true;
        Block.Ready = false;
        Status = "off (error, see log)";
        Log.Error("Imagery streaming " + message);
        // The parameter channel stops advertising the imagery from the next block on; the retire queue keeps the
        // images alive until the frames still in flight are done with them.
        try
        {
            _gpu?.Dispose();
            _engine?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Imagery streaming cleanup after the failure also failed: {ex.Message}");
        }
        _gpu = null;
        _engine = null;
    }

    /// <summary>
    /// StarMap unload: stop the IO workers and close the packs. The GPU images are deliberately kept: pipelines
    /// built from our shader may still draw, and the UVOffsets tail still names these handles until the process
    /// ends (the same reason the swapped shader module is not destroyed).
    /// </summary>
    public static void Shutdown()
    {
        Block.Ready = false;
        _failed = true;
        try
        {
            _engine?.Dispose();
            _catalog?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Imagery streaming shutdown: {ex.Message}");
        }
        _engine = null;
        _catalog = null;
        Status = "off (unloaded)";
    }
}

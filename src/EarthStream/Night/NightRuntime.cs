using System.Diagnostics;
using System.Globalization;
using Brutal.VulkanApi;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Night;
using EarthStream.Bake.Schedule;
using EarthStream.Clutter;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Clutter;
using EarthStream.Core.Night;
using EarthStream.Core.Streaming;
using EarthStream.Gpu;
using EarthStream.OnDemand;
using EarthStream.Params;
using KSA;

namespace EarthStream.Night;

/// <summary>
/// Night lights on the ground (design 11 §5): NASA's 500 m night map in six nested windows round the camera, and close to
/// the ground a window of street lamps from the road map that says where in each neighbourhood that light stands.
/// </summary>
/// <remarks>
/// Main thread only, except the fetches and bakes, which run on the bake threads. Both windows are read by the glow term in
/// mod/Shaders/EarthStream.glsl; <see cref="Block"/> carries their places to it. An error stops night lights alone.
/// </remarks>
internal static class NightRuntime
{
    private const int StreetPages = 10;         // about 11 km
    private const double StreetMaxKm = 18;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(20);

    private sealed class Level
    {
        public required int Z;
        public NightWindow? Wanted;                                 // being loaded or copied
        public NightWindow? Shown;
        public readonly Dictionary<(int X, int Y), (int X, int Y)> Held = []; // image tile -> map tile
        public Task<List<(int X, int Y, byte[]? Texels)>>? Load;
        public List<(int X, int Y, byte[]? Texels)>? Copy;          // loaded, on its way to the GPU
        public int Copied;
        public long NotBefore;                                      // Stopwatch ticks: no new try before
        public float Alpha;
    }

    private static bool _stopped;
    private static volatile string? _stopWhy;   // set by the on-demand tier's failure (any thread)
    private static volatile bool _forget;       // set by a cache delete (pool thread)
    private static NightTiles? _tiles;
    private static NightMapGpu? _gpu;
    private static long _lastFrame;
    private static int _statusFrame;
    private static readonly Level[] Levels = [.. Enumerable.Range(NightWindow.MinLevel, NightWindow.Levels).Select(z => new Level { Z = z })];

    private static StreetLightLayer? _streetLayer;
    private static BakeScheduler? _streets;
    private static VegetationWindowGpu? _streetGpu;
    private static VegetationWindowPlan? _streetPlan;
    private static Task<(ClutterMask Mask, HashSet<PageKey> Present)>? _compose;
    private static ClutterMask? _streetMask;    // the window on the GPU
    private static int _streetPages;
    private static float _streetFade;
    private static byte[]? _pixels;
    private static bool _dirty;
    private static List<(PageKey Key, PagePriority Priority)>? _again; // the window's wants, to be asked for once more
    private static long _composedAt;
    private static readonly TimeSpan ComposeEvery = TimeSpan.FromSeconds(5);
    private static readonly List<PageReady> Ready = [];

    /// <summary>What the shader needs.</summary>
    private static NightBlockState Block => VtRuntime.Block.Night;

    public static string Status { get; private set; } = "off";
    public static bool Enabled { get; set; } = true;
    public static float Gain { get; set; } = 1f;

    /// <summary>The sun's direction on the body's axes (CCF) this frame; null = not over the body, or night lights are off.</summary>
    public static Vec3d? Sun { get; private set; }

    public static BakeScheduler? Scheduler => _streets;
    public static CacheLayer CacheLayer => new(StreetLightLayer.LayerName, Bake.Maps.MapTiles.CacheGroup, 4);

    public static bool Wanted(EarthStreamConfig config) => config.NightLights && config.OnDemand;

    public static IEnumerable<string> Attributions => _tiles == null ? [] : [NightTiles.Attribution, _streetLayer!.Attribution];

    /// <summary>Nothing is being fetched or copied (a level waiting to try again does not count).</summary>
    public static bool Idle => _tiles == null || _stopped
        || (Levels.All(l => l.Load == null && l.Copy == null) && (_streets?.IsIdle ?? true) && _compose == null && !_dirty && _streetGpu?.Busy != true);

    /// <summary>
    /// Once per frame from the imagery's frame, before any planet draw. <paramref name="camera"/>: CCF metres, null = not over
    /// the body.
    /// </summary>
    public static void Frame(CommandBuffer commandBuffer, int frameIndex, Celestial? body, Vec3d? camera)
    {
        if (_stopped) return;
        try
        {
            Step(commandBuffer, frameIndex, body, camera);
        }
        catch (Exception ex)
        {
            Shutdown($"failed ({ex.GetType().Name})");
            Log.Warning($"Night lights stopped after an error; the night side stays dark: {ex}");
        }
    }

    private static void Step(CommandBuffer commandBuffer, int frameIndex, Celestial? body, Vec3d? camera)
    {
        Block.Enabled = false;
        Sun = null;
        if (_stopWhy is { } why)
        {
            Shutdown(why);
            return;
        }
        if (_tiles == null && !TryAttach()) return;
        if (body == null || camera is not { } cam || Universe.WorldSun == null) return;

        Vec3d up = cam.Normalized(), sun = SunDirection(body);
        Sun = sun;
        double sunDeg = Math.Asin(Math.Clamp(Vec3d.Dot(up, sun), -1, 1)) * 180 / Math.PI;
        double horizonDeg = Math.Acos(Math.Clamp(body.MeanRadius / Math.Max(cam.Length, body.MeanRadius), -1, 1)) * 180 / Math.PI;
        long now = Stopwatch.GetTimestamp();
        float dt = _lastFrame == 0 ? 0 : (float)Math.Min(0.1, Stopwatch.GetElapsedTime(_lastFrame, now).TotalSeconds);
        _lastFrame = now;
        if (_forget)
        {
            _forget = false;
            _streetPlan = null;
        }
        // Dusk or darker somewhere in view; fetched a little before it shows.
        bool soon = Enabled && sunDeg - horizonDeg < 10, dark = Enabled && sunDeg - horizonDeg < 3.5;
        double heightKm = double.IsFinite(VtRuntime.CameraHeightKm) ? VtRuntime.CameraHeightKm : (cam.Length - body.MeanRadius) / 1000;

        _gpu ??= new NightMapGpu(Program.GetRenderer()!, Program.Instance.TextureSystem);
        var (lat, lon) = CubeMap.DirectionToLatLon(up);
        bool copied = false;
        foreach (Level level in Levels)
        {
            Pump(level, lat, lon, soon, now);
            if (!copied) copied = Copy(level, commandBuffer, frameIndex);
            level.Alpha = level.Shown == null ? 0 : Math.Min(1, level.Alpha + dt * 2);
        }
        Streets(commandBuffer, frameIndex, soon && heightKm < StreetMaxKm, dt);

        if (dark && Levels.Any(l => l.Shown != null)) Publish(lat, lon, heightKm);
        if (_statusFrame++ % 30 != 0) return;
        Status = !Enabled ? "off (window)" : string.Create(CultureInfo.InvariantCulture,
            $"{(dark ? "on" : soon ? "ready for dusk" : "day")}, sun {sunDeg:F1} deg, {Levels.Count(l => l.Shown != null)}/{Levels.Length} map levels, "
            + $"{Levels.Count(l => l.Load != null || l.Copy != null)} loading, {_tiles!.BytesFetched / 1e6:F1} MB fetched; street lamps {_streetPages} page(s)");
    }

    private static Vec3d SunDirection(Celestial body)
    {
        var s = body.GetPositionCce(Universe.WorldSun!.GetPositionEcl()).Transform(body.GetCce2Ccf());
        return new Vec3d(s.X, s.Y, s.Z).Normalized();
    }

    // ---- NASA's map ----

    private static void Pump(Level level, double lat, double lon, bool wanted, long now)
    {
        if (level.Load is { IsCompleted: true } done)
        {
            level.Load = null;
            if (done.IsCompletedSuccessfully)
            {
                level.Copy = done.Result;
                level.Copied = 0;
                // More than one frame's worth: in between, the image is part old, part new.
                if (level.Copy.Count > NightMapGpu.TilesPerFrame) level.Shown = null;
            }
            else
            {
                level.Wanted = null;
                level.NotBefore = now + (long)(RetryAfter.TotalSeconds * Stopwatch.Frequency);
                Log.WarnOnce("night-fetch", $"Night lights: a map tile could not be had, trying again: {done.Exception?.InnerException?.Message}");
            }
        }
        if (!wanted || level.Load != null || level.Copy != null || now < level.NotBefore) return;
        NightWindow plan = NightWindow.Plan(level.Z, lat, lon, level.Shown);
        if (plan == level.Shown) return;
        level.Wanted = plan;
        var need = plan.Tiles().Where(t => !level.Held.TryGetValue(NightWindow.Place(t.X, t.Y), out var held) || held != t).ToList();
        NightTiles tiles = _tiles!;
        int z = level.Z;
        level.Load = BakeThreads.Shared.Run(() => LoadAsync(tiles, z, need)).Unwrap();
    }

    private static async Task<List<(int X, int Y, byte[]? Texels)>> LoadAsync(NightTiles tiles, int z, List<(int X, int Y)> need)
    {
        byte[]?[] texels = await Task.WhenAll(need.Select(t => tiles.TileAsync(z, t.X, t.Y)));
        return [.. need.Select((t, i) => (t.X, t.Y, texels[i]))];
    }

    /// <summary>Copies the next tiles of a level; true if it used this frame's staging memory.</summary>
    private static bool Copy(Level level, CommandBuffer commandBuffer, int frameIndex)
    {
        if (level.Copy is not { } all) return false;
        var now = all.Skip(level.Copied).Take(NightMapGpu.TilesPerFrame).ToArray();
        _gpu!.Record(commandBuffer, frameIndex, level.Z, now);
        foreach (var t in now) level.Held[NightWindow.Place(t.X, t.Y)] = (t.X, t.Y);
        level.Copied += now.Length;
        if (level.Copied >= all.Count)
        {
            if (level.Shown == null) level.Alpha = 0;
            level.Shown = level.Wanted;
            level.Copy = null;
        }
        return now.Length > 0;
    }

    // ---- street lamps ----

    private static void Streets(CommandBuffer commandBuffer, int frameIndex, bool wanted, float dt)
    {
        if (_streetGpu == null)
        {
            if (!wanted) return;
            _streetGpu = new VegetationWindowGpu(Program.GetRenderer()!, Program.Instance.TextureSystem, StreetPages * PageLayout.PayloadSize, commandBuffer);
        }
        if (_streetGpu.RecordSlice(commandBuffer, frameIndex, out ClutterMask done, out int handle))
        {
            if (_streetMask == null) _streetFade = 0;
            _streetMask = done;
            Block.StreetHandle = handle;
        }
        _streetFade = Math.Min(1, _streetFade + dt);

        Ready.Clear();
        _streets!.DrainReady(Ready);
        foreach (PageReady r in Ready)
            if (r.HasData && _streetPlan is { } p && p.Contains(r.Key)) _dirty = true;

        if (_compose is { IsCompleted: true } composed)
        {
            _compose = null;
            if (composed.IsCompletedSuccessfully)
            {
                _streetPages = composed.Result.Present.Count;
                _streetGpu.Begin(composed.Result.Mask);
                // Composing drops pages of an older bake version, which the scheduler had taken for good ones.
                if (_again != null && _streetPlan != null) _streets.PostCameraWants(_again);
                _again = null;
            }
            else
            {
                Log.WarnOnce("night-compose", $"Night lights: composing the street lamps failed: {composed.Exception?.InnerException?.Message}");
            }
        }

        VtRuntime.NadirPoint nadir = VtRuntime.Nadir;
        if (!wanted || nadir.Face < 0)
        {
            if (_streetPlan != null) _streets.PostCameraWants([]);
            _streetPlan = null;
            _dirty = false;
            return;
        }
        var plan = VegetationWindow.Plan(nadir.Face, nadir.U, nadir.V, StreetPages, StreetLightLayer.Level);
        if (_streetPlan is not { } current || current.Distance(plan) >= 2)
        {
            _streetPlan = plan;
            _dirty = true; // what the cache already has
            double cx = nadir.U * (1 << plan.Level), cy = nadir.V * (1 << plan.Level);
            var wants = new List<(PageKey Key, PagePriority Priority)>();
            foreach (PageKey k in plan.Keys())
                wants.Add((k, PagePriority.Now(k.Level, (float)(1000.0 / (1.0 + Math.Max(Math.Abs(k.X + 0.5 - cx), Math.Abs(k.Y + 0.5 - cy)))))));
            _streets.PostCameraWants(wants, (nadir.Face, nadir.U, nadir.V));
            _again = wants;
        }
        // Once the window's bakes have settled, or every few seconds until then. Not while the last one is being copied: it lies in the same bytes.
        if (_dirty && _compose == null && !_streetGpu.Busy && _streets.TryState(StreetLightLayer.LayerName, out bool idle, out _)
            && (idle || Stopwatch.GetElapsedTime(_composedAt) > ComposeEvery))
        {
            _dirty = false;
            _composedAt = Stopwatch.GetTimestamp();
            PageCache pages = OnDemandRuntime.Cache!.Pages;
            VegetationWindowPlan window = _streetPlan.Value;
            byte[] pixels = _pixels ??= new byte[VegetationWindow.ByteCount(window)];
            int version = _streetLayer!.BakeVersion;
            _compose = BakeThreads.Shared.Run(() =>
            {
                var composed = VegetationWindow.Compose(pages, window, pixels, StreetLightLayer.LayerName, version);
                StreetLightLayer.Feather(pixels, window, composed.Present);
                return composed;
            });
        }
    }

    // ---- to the shader ----

    private static void Publish(double lat, double lon, double heightKm)
    {
        NightBlockState b = Block;
        b.MapHandle = _gpu!.Handle;
        // From orbit a city must read against the black; on its streets the same light would glare (the exposure is fixed).
        double far = Math.Clamp(Math.Log10(Math.Max(heightKm, 0.01) / 3) / Math.Log10(100.0 / 3), 0, 1);
        b.Gain = (float)(Gain * (0.08 + 0.72 * far));
        b.Latitude = (float)(lat * Math.PI / 180);
        b.Longitude = (float)(lon * Math.PI / 180);
        for (int i = 0; i < Levels.Length; i++)
        {
            if (Levels[i].Shown is not { } w)
            {
                b.Levels[i] = default;
                continue;
            }
            var (x, y) = w.Local(lat, lon);
            b.Levels[i] = new NightBlockState.Level((float)x, (float)y, w.Corner, Levels[i].Alpha);
        }
        b.StreetFade = _streetMask == null ? 0 : _streetFade;
        if (_streetMask is { } m) (b.StreetFace, b.StreetX0, b.StreetY0, b.StreetSize) = (m.Face, m.X0, m.Y0, m.Width);
        b.Enabled = true;
    }

    // ---- life ----

    private static bool TryAttach()
    {
        if (OnDemandRuntime.Cache is not { } cache || OnDemandRuntime.Config is not { } config || !OnDemandRuntime.Active) return false;
        if (!Wanted(config))
        {
            _stopped = true;
            Status = "off (nightLights = false)";
            return false;
        }
        Gain = config.NightGain;
        _streetLayer = new StreetLightLayer(config.MapRoot.Length == 0 ? null : config.MapRoot);
        _streets = new BakeScheduler([_streetLayer], cache.Pages, cache.OpenSource,
            new BakeSchedulerOptions { Workers = 2, Log = m => Log.Warning("Night lights: " + m) });
        _tiles = new NightTiles(Path.Combine(config.CacheRootPath, NightTiles.Group), () => OnDemandRuntime.Offline);
        Log.Info($"Night lights: on. {string.Join(" ", Attributions)}");
        return true;
    }

    /// <summary>A cache delete, pool thread: the kept map tiles too when everything goes. Returns the bytes freed.</summary>
    public static long OnCacheDeleted(bool all)
    {
        _forget = true;
        return all ? _tiles?.Delete() ?? 0 : 0;
    }

    /// <summary>From any thread: stop on the next frame.</summary>
    public static void RequestStop(string why) => _stopWhy = why;

    /// <summary>Gives the GPU memory back, main thread.</summary>
    private static void ReleaseGpu()
    {
        Block.Enabled = false;
        Block.StreetHandle = -1;
        _gpu?.Dispose();
        _streetGpu?.Dispose();
        _gpu = null;
        _streetGpu = null;
        _streetMask = null;
        _streetPlan = null;
        _streetPages = 0;
        foreach (Level l in Levels)
        {
            l.Held.Clear();
            l.Shown = l.Wanted = null;
            l.Copy = null;
            l.Load = null;
        }
    }

    /// <summary>Main thread, before the cache closes.</summary>
    /// <param name="releaseGpu">False when no more parameter blocks will be written: the last one may still name the textures.</param>
    public static void Shutdown(string why, bool releaseGpu = true)
    {
        if (_stopped && _tiles == null) return;
        _stopped = true;
        Status = $"off ({why})";
        Sun = null;
        try
        {
            if (releaseGpu) ReleaseGpu();
        }
        catch (Exception ex)
        {
            Log.Warning($"Night lights: releasing the textures failed: {ex.Message}");
        }
        try
        {
            _streets?.Dispose();
            _tiles?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Night lights: stopping failed: {ex.Message}");
        }
        _streets = null;
        _tiles = null;
    }
}

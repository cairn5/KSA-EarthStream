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
using EarthStream.Core.Buildings;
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
    private const int StreetPages = 10, TownPages = 12, RegionPages = 14; // about 11, 110 and 550 km
    private const double StreetMaxKm = 18, TownMaxKm = 250, RegionMaxKm = 1200;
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

    private static LampWindow? _streets, _towns, _region;

    /// <summary>What the shader needs.</summary>
    private static NightBlockState Block => VtRuntime.Block.Night;

    public static string Status { get; private set; } = "off";
    public static bool Enabled { get; set; } = true;
    public static float Gain { get; set; } = 1f;

    /// <summary>The sun's direction on the body's axes (CCF) this frame; null = not over the body, or night lights are off.</summary>
    public static Vec3d? Sun { get; private set; }

    public static IEnumerable<BakeScheduler> Schedulers => new[] { _streets, _towns, _region }.OfType<LampWindow>().Select(w => w.Scheduler);
    public static CacheLayer[] CacheLayers =>
    [
        new(StreetLightLayer.LayerName, Bake.Maps.MapTiles.CacheGroup, StreetLightLayer.Code),
        new(TownLightLayer.LayerName, Bake.Maps.MapTiles.CacheGroup, TownLightLayer.Code),
        new(TownLightLayer.RegionName, Bake.Maps.MapTiles.CacheGroup, TownLightLayer.Code),
    ];

    /// <summary>The lamps' own places (<see cref="NearLamps"/>).</summary>
    public static StreetLightLayer? StreetLayer => _streets?.Layer as StreetLightLayer;

    private static readonly Dictionary<(int X, int Y), Task<byte[]?>> LightTiles = [];

    /// <summary>NASA's light at a place, 0..1 (its pixels are about 1 km here); null = not known yet, ask again. Main thread.</summary>
    public static float? LightAt(LatLon at)
    {
        if (_tiles is not { } tiles) return null;
        var (x, y) = NightWindow.Pixel(NightWindow.MaxLevel, at.Lat, at.Lon);
        var key = ((int)(x / NightWindow.TileSize), (int)(y / NightWindow.TileSize));
        if (!LightTiles.TryGetValue(key, out Task<byte[]?>? tile))
        {
            if (LightTiles.Count >= 8) LightTiles.Clear();
            LightTiles[key] = tile = BakeThreads.Shared.Run(() => tiles.TileAsync(NightWindow.MaxLevel, key.Item1, key.Item2)).Unwrap();
        }
        if (!tile.IsCompleted) return null;
        if (!tile.IsCompletedSuccessfully) return 0.3f; // not to be had now: a small town's worth
        return tile.Result is { } grey ? MathF.Pow(grey[(int)y % NightWindow.TileSize * NightWindow.TileSize + (int)x % NightWindow.TileSize] / 255f, 2.2f) : 0;
    }

    public static bool Wanted(EarthStreamConfig config) => config.NightLights && config.OnDemand;

    public static IEnumerable<string> Attributions => _tiles == null ? [] : [NightTiles.Attribution, _streets!.Layer.Attribution];

    /// <summary>Nothing is being fetched or copied (a level waiting to try again does not count).</summary>
    public static bool Idle => _tiles == null || _stopped
        || (Levels.All(l => l.Load == null && l.Copy == null) && (_streets?.Idle ?? true) && (_towns?.Idle ?? true) && (_region?.Idle ?? true));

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
            _streets!.Forget();
            _towns!.Forget();
            _region!.Forget();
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
        // One copy to the GPU at a time: the finer windows wait while a coarser one's is under way.
        _region!.Step(commandBuffer, frameIndex, soon && heightKm < RegionMaxKm, dt);
        if (!_region.Copying) _towns!.Step(commandBuffer, frameIndex, soon && heightKm < TownMaxKm, dt);
        if (!_region.Copying && !_towns!.Copying) _streets!.Step(commandBuffer, frameIndex, soon && heightKm < StreetMaxKm, dt);

        if (dark && Levels.Any(l => l.Shown != null)) Publish(lat, lon, heightKm);
        if (_statusFrame++ % 30 != 0) return;
        Status = !Enabled ? "off (window)" : string.Create(CultureInfo.InvariantCulture,
            $"{(dark ? "on" : soon ? "ready for dusk" : "day")}, sun {sunDeg:F1} deg, {Levels.Count(l => l.Shown != null)}/{Levels.Length} map levels, "
            + $"{Levels.Count(l => l.Load != null || l.Copy != null)} loading, {_tiles!.BytesFetched / 1e6:F1} MB fetched; region {_region!.Pages}, towns {_towns!.Pages} and street lamps {_streets!.Pages} page(s); {NearLamps.Lit} real lamps, {PadLights.Lit} floodlights, walls {Shader.PartGlowHook.Status}");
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

    // ---- to the shader ----

    private static void Publish(double lat, double lon, double heightKm)
    {
        NightBlockState b = Block;
        b.MapHandle = _gpu!.Handle;
        // From orbit a city must read against the black; on its streets the same light would glare (the exposure is fixed).
        double far = Math.Clamp(Math.Log(Math.Max(heightKm, 0.01) / 3) / Math.Log(400.0 / 3), 0, 1);
        b.Gain = (float)(Gain * (0.07 + 0.73 * far * far * far));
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
        b.Streets = _streets!.Block;
        b.Towns = _towns!.Block;
        b.Region = _region!.Block;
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
        string? maps = config.MapRoot.Length == 0 ? null : config.MapRoot;
        _streets = new LampWindow(new StreetLightLayer(maps), StreetLightLayer.Level, StreetPages, cache, workers: 4);
        _towns = new LampWindow(new TownLightLayer(maps), TownLightLayer.Level, TownPages, cache, workers: 4, whole: true) { Corridor = (80_000, 60) };
        _region = new LampWindow(new TownLightLayer(maps, region: true), TownLightLayer.RegionLevel, RegionPages, cache, workers: 6, whole: true) { Corridor = (900_000, 300) };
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
        Block.Streets = Block.Towns = Block.Region = default;
        _gpu?.Dispose();
        _gpu = null;
        _streets?.ReleaseGpu();
        _towns?.ReleaseGpu();
        _region?.ReleaseGpu();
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
            _towns?.Dispose();
            _region?.Dispose();
            _tiles?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Night lights: stopping failed: {ex.Message}");
        }
        _streets = _towns = _region = null;
        _tiles = null;
        LightTiles.Clear();
        NearLamps.Clear();
    }
}

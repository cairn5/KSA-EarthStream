using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Brutal.Numerics;
using EarthStream.Bake;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Maps;
using EarthStream.Bake.Schedule;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using EarthStream.Core.Packs;
using EarthStream.OnDemand;
using HarmonyLib;
using KSA;

namespace EarthStream.Buildings;

/// <summary>
/// Buildings anywhere on Earth, from map data, while the game runs (design 11 §3). Visual only: no colliders, nothing
/// in saves.
/// </summary>
/// <remarks>
/// <para>A block is a map tile's landmarks (drawn to <see cref="CityReach.LandmarkM"/>), its other large buildings
/// (<see cref="CityReach.LargeM"/>), or the small ones of a quarter of a tile (<see cref="CityReach.SmallM"/>). They add up, so
/// nothing is swapped as the camera comes near.</para>
/// <para>The main thread only decides which blocks are wanted, a few times a second, and adds one instance per block.
/// Fetching, terrain heights and meshes are made on the bake threads; <see cref="MeshArena"/> copies them in slices.
/// The ranges follow how full its memory is (<see cref="CityReach"/>); when it is full all the same, the blocks farthest for
/// their range are left out.</para>
/// <para>Own site sets win: <see cref="BuildingRuntime.Covers"/>. Launch pads stay clear. Any error in a hook switches
/// this off for the session and leaves the rest of the game alone.</para>
/// </remarks>
internal static class CityRuntime
{
    private const string HarmonyId = "earthstream.city";
    private const double Hysteresis = 1.12;
    /// <summary>Roofs show their photo this far out; their memory is their own.</summary>
    private const double RoofPhotoRangeM = 8000;
    /// <summary>Blocks farther than the first get plain meshes, nearer than the second the full ones again.</summary>
    private const double PlainFromM = 5500, FullWithinM = 4500;
    private const int PlanEveryFrames = 12, MaxBuilds = 2, Slots = 512;
    private const double PadMarginM = 5;
    /// <summary>A new block comes up out of the ground in this time: the part shader has nothing to fade with.</summary>
    private const double RiseSeconds = 1.2;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(20), TerrainAfter = TimeSpan.FromSeconds(2), FullFor = TimeSpan.FromSeconds(5);

    private readonly record struct Key(int X, int Y, int Quarter); // as CityGrid.Select

    private sealed class Block
    {
        public required Key Key;
        public required LatLon Centre;
        public double Score;                  // distance over range; under 1 = wanted
        public double Turn;                   // which is built first: metres away, more when out of sight
        public long Since;                    // when it was first drawn
        public bool Wanted;
        public Task<CityBlockMesh?>? Task;
        public CityBlockMesh? Built;          // made, not yet in the arena
        public Placed? Coming, Shown;         // being copied; drawn. Both during a rebuild, so nothing blinks
        public bool Empty, Stale;
        public bool Far;                      // the plain version is enough at this distance
        public float? Light;                  // NASA's light here, 0..1
        public long NotBefore;
    }

    private sealed record Placed(MeshArena.Block Mesh, SurfaceFrame Frame, double Radius, double HeightM, bool PaletteRoofs, bool Far);

    private static Harmony? _harmony;
    private static EarthStreamConfig _config = new();
    private static CityTiles? _tiles;
    private static string _textures = "";
    private static bool _failed;
    private static int _frame, _probe;
    private static readonly CityReach Reach = new();
    private static double _height;
    private static readonly Dictionary<Key, Block> Blocks = [];
    private static List<Block> _order = [], _turns = []; // by score, for memory; by turn, for building
    private static List<(Vec3d Dir, double KeepM)>? _pads;

    public static bool Installed { get; private set; }

    /// <summary>User switch (window): off stops drawing and building.</summary>
    public static bool Enabled { get; set; } = true;
    public static string Status { get; private set; } = "off";
    public static int Drawn { get; private set; }

    /// <summary>Nothing wanted is still being built or copied (blocks waiting to be tried again do not count). Main thread.</summary>
    public static bool Idle => !Installed || _failed || !Enabled
        || RoofTextures.Settled && _order.All(b => b.Empty || (b.Shown != null && b.Coming == null && !b.Stale) || b.NotBefore > Stopwatch.GetTimestamp());

    /// <summary>Must run before the game's <c>ModLibrary.Bind</c>.</summary>
    public static void Install(EarthStreamConfig config, string modDir)
    {
        _config = config;
        MeshArenaTest.Configure(config);
        string? off = config.SafeMode ? "safe mode"
            : !config.OnDemandBuildings && !config.MeshArenaTest ? "onDemandBuildings = false"
            : config.MeshArenaMB <= 0 ? "meshArenaMB = 0"
            : !config.OnDemand && !config.MeshArenaTest ? "needs onDemand = true" : null;
        if (off != null)
        {
            Status = $"off ({off})";
            return;
        }
        MethodInfo? bind = AccessTools.DeclaredMethod(typeof(ModLibrary), nameof(ModLibrary.Bind));
        MethodInfo? update = AccessTools.DeclaredMethod(typeof(Celestial), nameof(Celestial.UpdateRenderData), [typeof(IViewport), typeof(int)]);
        if (bind == null || bind.GetParameters().Length != 1 || update == null)
        {
            Status = "off (game changed: ModLibrary.Bind or Celestial.UpdateRenderData not found)";
            Log.Warning($"City: {Status}.");
            return;
        }
        _textures = Path.Combine(modDir, "Textures");
        _tiles = new CityTiles(config.MapRoot.Length == 0 ? null : config.MapRoot, OnDemandCache.CitiesFolder(config.CacheRootPath));
        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(bind, prefix: new HarmonyMethod(typeof(CityRuntime), nameof(BindPrefix)));
        _harmony.Patch(update, postfix: new HarmonyMethod(typeof(CityRuntime), nameof(UpdateRenderDataPostfix)));
        if (config.BuildingLights && Night.NightRuntime.Wanted(config)) Shader.PartGlowHook.Install(_harmony);
        Installed = true;
        Status = "waiting for the game's mesh bind";
    }

    public static void Shutdown()
    {
        MeshArena.Shutdown();
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        Installed = false;
    }

    private static void BindPrefix()
    {
        if (_failed || MeshArena.Ready) return;
        try
        {
            _failed = !MeshArena.Reserve(_config.MeshArenaMB, Slots, BuildingMaterials.MakeCity(_textures),
                _config.PhotoRoofs ? BuildingMaterials.MakeRoof(_textures) : null);
            RoofTextures.On = !_failed && MeshArena.HasRoofs;
            Status = _failed ? "off: no mesh memory (see the log)" : "on";
        }
        catch (Exception ex)
        {
            Fail("the mesh reservation", ex);
        }
    }

    private static void Fail(string where, Exception ex)
    {
        _failed = true;
        Status = $"off after an error in {where} ({ex.GetType().Name}); see the log";
        Log.Error($"City: {where} threw; on-demand buildings are off for this session. {ex}");
    }

    // ---- per frame (main thread) ----

    private static void UpdateRenderDataPostfix(Celestial __instance, IViewport viewport, int frameIndex)
    {
        if (_failed || FailSoft.Disabled || __instance.Id != _config.Body) return;
        using var probe = FrameProbe.Time(FrameProbe.Section.Buildings);
        try
        {
            MeshArenaTest.Frame(__instance, viewport, frameIndex);
            if (_config.OnDemandBuildings) Frame(__instance, viewport, frameIndex);
        }
        catch (Exception ex)
        {
            Fail("Celestial.UpdateRenderData postfix", ex);
        }
    }

    private static void Frame(Celestial body, IViewport viewport, int frameIndex)
    {
        if (!MeshArena.Ready || !viewport.HasAny(ViewportOptionFlags.RenderTerrain) || viewport.Mode == CameraMode.Map) return;
        if (viewport.Type is ViewportType.PartThumbnail or ViewportType.CharacterPortrait) return;
        if (viewport.Type == ViewportType.ReflectionProbe && !_config.BuildingsInProbes) return;
        Camera camera = viewport.GetCamera();
        if (camera.NearbyCelestial != body || camera.Orthographic) return;
        double3 c = body.GetPositionCce(camera.PositionEcl).Transform(body.GetCce2Ccf());
        var cam = new Vec3d(c.X, c.Y, c.Z);
        bool main = viewport.Type == ViewportType.Main;
        if (main && Enabled && OnDemandRuntime.Active && Heights.HeightRuntime.Settled)
        {
            if (_frame++ % PlanEveryFrames == 0) Plan(body, cam, camera);
            Pump(body);
        }
        if (!Enabled) return;
        if (main && _config.BuildingLights && Night.NightRuntime.StreetLayer is { } lamps)
        {
            // Between sunset and 4 degrees below, as the light on the ground comes.
            float night = Night.NightRuntime.Enabled && Night.NightRuntime.Sun is { } sun ? (float)Math.Clamp(-Vec3d.Dot(cam.Normalized(), sun) / 0.07, 0, 1) : 0;
            Night.NearLamps.Frame(body, camera, cam, _height, lamps, night * Math.Min(1, Night.NightRuntime.Gain));
        }

        int drawn = 0;
        doubleQuat ccf2Cce = body.GetCcf2Cce();
        long now = Stopwatch.GetTimestamp();
        foreach (Block b in _order)
        {
            if (b.Shown is not { } shown) continue;
            if (!BuildingLod.AboveHorizon(cam, shown.Frame.OriginCcf, shown.Radius, body.MeanRadius)) continue;
            // Near blocks are never culled: their shadows may fall into view.
            if ((cam - shown.Frame.OriginCcf).Length > shown.Radius + 300)
            {
                Vec3d o = shown.Frame.OriginCcf;
                double3 ego = camera.EclToEgo(body.GetPositionEclFromCce(new double3(o.X, o.Y, o.Z).Transform(ccf2Cce)));
                if (camera.IsSphereOutsideFov(ego, shown.Radius)) continue;
            }
            SurfaceFrame frame = shown.Frame;
            double risen = Stopwatch.GetElapsedTime(b.Since, now).TotalSeconds / RiseSeconds;
            if (risen < 1) frame = frame with { OriginCcf = frame.OriginCcf - frame.Up * (shown.HeightM * Math.Pow(1 - Math.Max(0, risen), 3)) };
            float4x4 model = BuildingRuntime.ModelMatrix(body, camera, ccf2Cce, frame);
            bool lit = Lit(b.Key, shown.Frame.Up);
            if (lit) b.Light ??= Night.NightRuntime.LightAt(b.Centre);
            uint street = (uint)(255 * Math.Clamp((b.Light ?? 0) * Night.NightRuntime.Gain, 0, 1));
            shown.Mesh.Model.AddInstance(new PartModel.PerInstanceData
            {
                ModelMatrix = model, StateBitFlag = lit ? Shader.PartGlowPatch.StateBit : NoGlow, EmissiveColor = street * 0x01010101u,
            }, viewport, frameIndex);
            if (shown.Mesh.Roofs is { } roofs && RoofTextures.Handle(b.Key.X, b.Key.Y) is >= 0 and var photo)
            {
                shown.Mesh.RoofTexture = photo;
                roofs.AddInstance(new PartModel.PerInstanceData { ModelMatrix = model, StateBitFlag = NoGlow }, viewport, frameIndex);
            }
            drawn++;
        }
        if (main) Drawn = drawn;
    }

    /// <summary>The part shader's "no emissive" bit (MeshIndirect.frag): windows dark.</summary>
    private const int NoGlow = 1 << 6;

    /// <summary>Whether a block's windows are lit: blocks switch on one after another between sunset and 5 degrees below.</summary>
    private static bool Lit(Key key, Vec3d up)
    {
        if (Night.NightRuntime.Sun is not { } sun || !Night.NightRuntime.Enabled) return false;
        uint hash = unchecked(((uint)key.X * 73856093u) ^ ((uint)key.Y * 19349663u) ^ ((uint)(key.Quarter + 2) * 83492791u));
        hash ^= hash >> 13;
        return Vec3d.Dot(up, sun) < -0.09 * (hash % 64 / 63.0);
    }

    /// <summary>Scores every block in reach, adds the new ones, forgets the far ones.</summary>
    private static void Plan(Celestial body, Vec3d cam, Camera camera)
    {
        Vec3d up = cam.Normalized();
        double height = Math.Max(0, cam.Length - body.MeanRadius - body.GetTerrainHeightFromDirCcf(new double3(up.X, up.Y, up.Z), accurate: false));
        _height = height;
        bool settled = _order.Count > 0 && _order.All(b => b.Empty || b.Shown != null || b.NotBefore > Stopwatch.GetTimestamp());
        Reach.Step(Math.Max(MeshArena.UsedBytes / (double)MeshArena.CapacityBytes, _order.Count(b => b.Shown != null || b.Coming != null) / (double)Slots), settled);
        foreach (Block b in Blocks.Values) b.Wanted = false;
        double lat = Math.Asin(Math.Clamp(up.Z, -1, 1)) * 180 / Math.PI, lon = Math.Atan2(up.Y, up.X) * 180 / Math.PI;
        if (height < Reach.LandmarkM && Math.Abs(lat) < 84) Want(body, lat, lon, height);

        foreach (Block b in Blocks.Values.Where(b => !b.Wanted).ToList())
        {
            Free(b);
            b.Built = null;
            if (b.Task is { IsCompleted: false }) continue; // forgotten once it has ended
            Blocks.Remove(b.Key);
        }
        _order = [.. Blocks.Values.Where(b => b.Wanted).OrderBy(b => b.Score)];
        // Outwards from the camera, what is in view first; blocks that only want their roofs again come last.
        doubleQuat ccf2Cce = body.GetCcf2Cce();
        foreach (Block b in _order)
        {
            if (b.Shown != null || b.Empty) continue;
            Vec3d o = SurfaceFrame.DirCcf(b.Centre.Lat, b.Centre.Lon) * (cam.Length - height);
            double3 ego = camera.EclToEgo(body.GetPositionEclFromCce(new double3(o.X, o.Y, o.Z).Transform(ccf2Cce)));
            b.Turn = b.Score * Range(b.Key.Quarter) * (camera.IsSphereOutsideFov(ego, 1000) ? 3 : 1);
        }
        _turns = [.. _order.OrderBy(b => b.Shown != null).ThenBy(b => b.Turn)];
        // Landmark blocks reach farthest, so every tile in use has one; its score is the tile's distance.
        RoofTextures.Want(_order.Where(b => b.Key.Quarter == CityGrid.Landmarks && b.Score * Reach.LandmarkM < RoofPhotoRangeM).Select(b => ((b.Key.X, b.Key.Y), b.Score * Reach.LandmarkM)));
        foreach (Block b in _order) // a photo has come: the roofs are made again to show it
            if (b.Shown is { } s && b.Coming == null && s.PaletteRoofs && RoofTextures.Handle(b.Key.X, b.Key.Y) >= 0) b.Stale = true;

        // The ground may have changed under a block (heights that arrived since): look at one block a turn.
        if (_order.Count == 0) return;
        Block check = _order[_probe++ % _order.Count];
        if (check.Shown is not { } shown || check.Coming != null) return;
        Vec3d dir = shown.Frame.Up;
        double was = shown.Frame.OriginCcf.Length - body.MeanRadius;
        if (Math.Abs(body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true) - was) >= 0.3) check.Stale = true;
    }

    private static double Range(int quarter) => quarter == CityGrid.Landmarks ? Reach.LandmarkM : quarter == CityGrid.Large ? Reach.LargeM : Reach.SmallM;

    private static void Free(Block b)
    {
        if (b.Coming != null) MeshArena.Remove(b.Coming.Mesh);
        if (b.Shown != null) MeshArena.Remove(b.Shown.Mesh);
        b.Coming = b.Shown = null;
    }

    private static void Want(Celestial body, double lat, double lon, double height)
    {
        const int n = 1 << CityGrid.Zoom;
        double tileM = 2 * Math.PI * body.MeanRadius * Math.Cos(lat * Math.PI / 180) / n;
        var (cx, cy) = CityGrid.Position(lat, lon);
        int reach = (int)Math.Ceiling(Reach.LandmarkM / tileM) + 1;
        for (int y = Math.Max(0, (int)cy - reach); y <= Math.Min(n - 1, (int)cy + reach); y++)
            for (int x = (int)cx - reach; x <= (int)cx + reach; x++)
            {
                Add(x, y, CityGrid.Landmarks, Reach.LandmarkM);
                Add(x, y, CityGrid.Large, Reach.LargeM);
                if (Distance(x, y, 1) < Reach.SmallM * Hysteresis)
                    for (int q = 0; q < 4; q++) Add(x, y, q, Reach.SmallM);
            }

        double Distance(double left, double top, double size)
        {
            double dx = Math.Max(0, Math.Max(left - cx, cx - (left + size))), dy = Math.Max(0, Math.Max(top - cy, cy - (top + size)));
            return Math.Sqrt((dx * dx + dy * dy) * tileM * tileM + height * height);
        }

        void Add(int x, int y, int q, double range)
        {
            double size = q < 0 ? 1 : 0.5, left = q < 0 ? 0 : (q & 1) * 0.5, top = q < 0 ? 0 : (q >> 1) * 0.5;
            double score = Distance(x + left, y + top, size) / range;
            var key = new Key((x % n + n) % n, y, q);
            bool there = Blocks.TryGetValue(key, out Block? b);
            if (score > (there ? Hysteresis : 1)) return;
            if (!there) Blocks[key] = b = new Block { Key = key, Centre = CityGrid.At(key.X + left + size / 2, y + top + size / 2) };
            b!.Wanted = true;
            b.Score = score;
            b.Far = score * range > (b.Far ? FullWithinM : PlainFromM);
            if (b.Shown is { } s && b.Coming == null && b.Task == null && b.Built == null && s.Far != b.Far) b.Stale = true;
        }
    }

    private static long Later(TimeSpan t) => Stopwatch.GetTimestamp() + (long)(t.TotalSeconds * Stopwatch.Frequency);

    /// <summary>Takes finished meshes and starts new builds, nearest for their range first.</summary>
    private static void Pump(Celestial body)
    {
        int building = 0;
        foreach (Block b in Blocks.Values)
        {
            if (b.Task is not { } task) continue;
            if (!task.IsCompleted)
            {
                building++;
                continue;
            }
            b.Task = null;
            if (task.IsCompletedSuccessfully && task.Result is { } mesh)
            {
                b.Empty = mesh.Indices.Length == 0;
                b.Built = b.Empty ? null : mesh;
                b.Stale = false;
                if (b.Empty) Free(b);
                continue;
            }
            b.NotBefore = Later(task.IsCompletedSuccessfully ? TerrainAfter : RetryAfter);
            if (task.Exception?.InnerException is { } ex and not (SourceUnavailableException or OperationCanceledException or ObjectDisposedException))
                Log.WarnOnce("city-build", $"City: a block could not be built (tried again later): {ex}");
        }

        long now = Stopwatch.GetTimestamp();
        foreach (Block b in _order)
        {
            if (b.Coming is { Mesh.State: MeshArena.BlockState.Live } live)
            {
                if (b.Shown != null) MeshArena.Remove(b.Shown.Mesh);
                else b.Since = now;
                (b.Shown, b.Coming) = (live, null);
            }
            if (b.Built == null || b.Coming != null) continue;
            if (MeshArena.TryAdd(b.Built.Vertices, b.Built.Indices, b.Built.Radius, b.Built.RoofStart) is not { } placed)
            {
                // Full: the block farthest for its range makes room, if it is farther than this one.
                Block? far = _order.LastOrDefault(o => o.Shown != null || o.Coming != null);
                if (far != null && far.Score > b.Score * 1.1)
                {
                    Free(far);
                    far.NotBefore = Later(FullFor);
                    break; // its space is free in a few frames
                }
                b.Built = null;
                b.NotBefore = Later(FullFor);
                continue;
            }
            b.Coming = new Placed(placed, b.Built.Frame, b.Built.Radius, b.Built.HeightM, b.Built.RoofStart < 0, b.Built.Far);
            b.Built = null;
        }

        RoofTextures.Pump(_tiles!);
        _pads ??= FindPads(body);
        foreach (Block b in _turns)
        {
            if (building >= MaxBuilds) break;
            if (!b.Wanted) continue;
            if ((b.Shown != null && !b.Stale) || b.Coming != null || b.Built != null || b.Task != null || b.Empty || b.NotBefore > now) continue;
            b.Task = Start(body, b.Key, b.Centre, _pads, b.Far);
            building++;
        }
        if (_frame % 60 == 0)
            Status = string.Create(CultureInfo.InvariantCulture,
                $"on: {_order.Count(b => b.Shown != null)} of {_order.Count} blocks, {_order.Count(b => b.Empty)} empty, {building} building, {Drawn} drawn, "
                + $"{MeshArena.UsedBytes / 1048576.0:F1} of {MeshArena.CapacityBytes / 1048576.0:F0} MB, out to {Reach.LandmarkM / 1000:F0}/{Reach.LargeM / 1000:F1}/{Reach.SmallM / 1000:F1} km") + (RoofTextures.On ? ", " + RoofTextures.Status : "");
        if (_config.PredictTelemetry && _frame % 600 == 0) Log.Info($"City: {Status}; MB landmarks {Mb(CityGrid.Landmarks):F1}, large {Mb(CityGrid.Large):F1}, small {Mb(0):F1}");
        double Mb(int kind) => _order.Where(b => b.Shown != null && Math.Min(b.Key.Quarter, 0) == kind).Sum(b => b.Shown!.Mesh.Bytes) / 1048576.0;
    }

    // ---- building a block (bake threads) ----

    private static Task<CityBlockMesh?> Start(Celestial body, Key key, LatLon centre, List<(Vec3d Dir, double KeepM)> pads, bool far)
    {
        OnDemandCache cache = OnDemandRuntime.Cache!;
        var photo = new PhotoColours(cache.Pages, [.. OnDemandRuntime.Sources.Select(s => s.Layer)]);
        (int, int)? photoTile = RoofTextures.Handle(key.X, key.Y) >= 0 ? (key.X, key.Y) : null;
        double meanRadius = body.MeanRadius;
        double lowest = Heights.HeightRuntime.Armed ? BasePlacement.MinBaseHeightsM : BasePlacement.MinBaseM;
        var done = new TaskCompletionSource<CityBlockMesh?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = BakeThreads.Shared.Front.Run(async () =>
        {
            try
            {
                using var mine = photo;
                var all = await _tiles!.BuildingsAsync(key.X, key.Y, url => cache.OpenSource(MapTiles.CacheGroup, url), CancellationToken.None);
                var here = CityGrid.Select(all, key.X, key.Y, key.Quarter)
                    .Where(b => !BuildingRuntime.Covers(b.Centre) && !NearPad(b)).ToList();
                // No building gives an empty mesh; null means the terrain is not there yet.
                done.SetResult(here.Count == 0 ? new CityBlockMesh([], [], default, 0, 0, 0)
                    : CityMesh.Build(here, centre, meanRadius, dir => body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true),
                        photo.RoofCell, lowest, photoTile, far));
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return done.Task;

        bool NearPad(CityBuilding b)
        {
            Vec3d dir = SurfaceFrame.DirCcf(b.Centre.Lat, b.Centre.Lon);
            double size = Math.Sqrt(b.AreaM2);
            foreach (var (pad, keep) in pads)
                if ((dir - pad).Length * meanRadius < keep + size) return true;
            return false;
        }
    }

    private static List<(Vec3d, double)> FindPads(Celestial body)
    {
        var pads = new List<(Vec3d, double)>();
        foreach (LocationReference loc in body.BodyTemplate.Locations)
        {
            if (!loc.ShowGroundMarker || loc.GetStaticObject() is not { } pad) continue;
            double3 d = loc.ForwardCcf;
            pads.Add((new Vec3d(d.X, d.Y, d.Z).Normalized(), pad.FootprintRadius + PadMarginM));
        }
        Log.Info($"City: {pads.Count} launch pads kept clear.");
        return pads;
    }

    /// <summary>The colour of the ground photo at a building, from pages already in the cache (nothing is fetched for it).</summary>
    internal sealed class PhotoColours(PageCache pages, IOnDemandLayer[] layers) : IDisposable
    {
        private readonly Dictionary<(string, ulong), byte[]?> _open = [];

        /// <summary>Gives the page memory back; every block would otherwise make megabytes of garbage.</summary>
        public void Dispose()
        {
            foreach (byte[]? page in _open.Values)
                if (page != null) System.Buffers.ArrayPool<byte>.Shared.Return(page);
            _open.Clear();
        }

        public int RoofCell(CityBuilding b)
        {
            uint roll = CityTiles.Hash(b.Id);
            return Colour(b.Centre) is { } c ? CityGrid.NearestRoof(c.R, c.G, c.B) : b.Gable ? 8 + (int)(roll % 8) : 1 + (int)(roll % 6);
        }

        private (int R, int G, int B)? Colour(LatLon at)
        {
            int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(at.Lat, at.Lon), out double u, out double v);
            foreach (var layer in layers.Where(l => l.CacheGroup is "aerials" or "worldcover").OrderByDescending(l => l.Priority))
            {
                int level = Math.Min(15, layer.MaxLevel), reach = level >= 15 ? 1 : 0; // a coarse texel stands alone
                PageKey key = PageKey.FromFaceUv(face, u, v, level);
                if (Page(layer, key) is not { } rgba) continue;
                double n = key.PagesPerEdge;
                int x = PageLayout.Gutter + (int)((u * n - key.X) * PageLayout.PayloadSize), y = PageLayout.Gutter + (int)((v * n - key.Y) * PageLayout.PayloadSize);
                int r = 0, g = 0, blue = 0, count = 0;
                for (int dy = -reach; dy <= reach; dy++)
                    for (int dx = -reach; dx <= reach; dx++)
                    {
                        int t = ((y + dy) * PageLayout.PageSize + x + dx) * 4;
                        if (rgba[t + 3] < 200) continue;
                        (r, g, blue, count) = (r + rgba[t], g + rgba[t + 1], blue + rgba[t + 2], count + 1);
                    }
                if (count > 0) return (r / count, g / count, blue / count);
            }
            return null;
        }

        private byte[]? Page(IOnDemandLayer layer, PageKey key)
        {
            if (_open.TryGetValue((layer.Name, key.Value), out var open)) return open;
            byte[]? rgba = null;
            if (pages.TryGet(layer.Name, key, layer.BakeVersion, out var page) == PageCacheStatus.Hit)
            {
                rgba = System.Buffers.ArrayPool<byte>.Shared.Rent(PageLayout.PageBytes);
                try { PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba); }
                catch (InvalidDataException)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rgba);
                    rgba = null;
                }
            }
            return _open[(layer.Name, key.Value)] = rgba;
        }
    }
}

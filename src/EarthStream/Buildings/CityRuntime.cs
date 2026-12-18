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
using EarthStream.Core.Props;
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
/// <para>Parked cars and landmarks (pylons, wind turbines, masts, water towers) are blocks of their own kinds in the same
/// memory (<see cref="PropKinds"/>). Buildings come first: props are built after them and have a small share of the space.</para>
/// <para>Own site sets win: <see cref="BuildingRuntime.Covers"/>. Launch pads stay clear. Any error in a hook switches
/// this off for the session and leaves the rest of the game alone.</para>
/// </remarks>
internal static class CityRuntime
{
    private const string HarmonyId = "earthstream.city";
    private const double Hysteresis = 1.12;
    /// <summary>Roofs show their photo this far out; their memory is their own.</summary>
    private const double RoofPhotoRangeM = 8000, RoofPaletteFromM = 8800, RoofPhotoKeptM = 10000;
    /// <summary>Blocks farther than the first get plain meshes, nearer than the second the full ones again.</summary>
    private const double PlainFromM = 5500, FullWithinM = 4500;
    /// <summary>The same for small buildings: boxes, and boxes without the smallest.</summary>
    private const double BoxesFromM = 2600, NoBoxesWithinM = 2200, FewFromM = 4600, AllWithinM = 4000;
    /// <summary>A tile this near has its small buildings in quarters; from the second on they are one block.</summary>
    private const double QuartersWithinM = 2200, WholeFromM = 2700;
    private const int PlanEveryFrames = 12, MaxBuilds = 2, Slots = 512;
    private const double PadMarginM = 5;
    /// <summary>A new block dissolves in over this time, or rises out of the ground when the part shader is not ours.</summary>
    private const double FadeSeconds = 0.8, RiseSeconds = 1.2;
    /// <summary>A block is not begun while the camera would cross its whole range in this time, nor built again in another shape above this speed.</summary>
    private const double CrossedS = 2, ReshapeBelowMps = 1500;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(20), TerrainAfter = TimeSpan.FromSeconds(2), FullFor = TimeSpan.FromSeconds(5);

    private readonly record struct Key(int X, int Y, int Quarter, bool Site = false); // as CityGrid.Select, or PropKinds

    /// <summary>Blocks of props: a tile's far and near landmarks, and the cars of a quarter (4..7).</summary>
    private static class PropKinds
    {
        public const int FarLandmarks = -4, NearLandmarks = -3, Cars = 4;
        public const double FarLandmarksM = 10000, NearLandmarksM = 5000, CarsM = 1500;
        /// <summary>Their part of the arena, and how full it may be for more of them.</summary>
        public const double Share = 1.0 / 12, UntilFull = 0.9;
        /// <summary>While the photo of a car park is still to come it stays empty; asked often at first, then less.</summary>
        public const int PhotoTurns = 15;
        public static readonly TimeSpan PhotoLater = TimeSpan.FromSeconds(10);

        public static bool Is(int quarter) => quarter is FarLandmarks or NearLandmarks or >= Cars;

        /// <summary>Where the plain version takes over, and where it gives way again.</summary>
        public static (double PlainFrom, double FullWithin) Detail(int quarter) => quarter >= Cars ? (450, 300) : (900, 700);
    }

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
        public int Level;                     // what is enough at this distance (CityMesh.Full and on)
        public int EmptyLevel;                // Empty was found at this level; a fuller one may have buildings
        public float? Light;                  // NASA's light here, 0..1
        public long NotBefore;
        public bool Grounded;                 // the ground under it has come (once true, it stays)
        public Task? Fetch;                   // its map tile, fetched while the ground is on its way
        public int Waited;                    // cars: turns without the ground photo
    }

    private sealed record Placed(MeshArena.Block Mesh, SurfaceFrame Frame, double Radius, double HeightM, bool PaletteRoofs, int Level);

    /// <summary>Drawn once more on its way out: solid until <see cref="At"/>, then dissolving.</summary>
    private sealed record Leaving(Key Key, Placed Was, float Light, long At);

    private static Harmony? _harmony;
    private static EarthStreamConfig _config = new();
    private static CityTiles? _tiles;
    private static SiteTiles? _sites;
    private static Key[] _siteKeys = [];

    // Separate mesh jobs keep the bundled scenery independent of map and photo requests.
    private static Key[] SiteKeys(EarthStreamConfig config)
    {
        var keys = new HashSet<Key>();
        void Include(LatLon at, int kind)
        {
            var (x, y) = CityGrid.Position(at.Lat, at.Lon);
            if (kind == PropKinds.Cars) kind += ((int)(2 * x) & 1) + 2 * ((int)(2 * y) & 1);
            keys.Add(new Key((int)x, (int)y, kind, true));
        }
        if (config.Landmarks)
        {
            foreach (var tower in LaunchSites.WaterTowers) Include(tower.At, tower.Far ? PropKinds.FarLandmarks : PropKinds.NearLandmarks);
            foreach (var light in LaunchSites.Lights) Include(light.At, PropKinds.NearLandmarks);
        }
        if (config.ParkedCars)
        {
            foreach (var park in LaunchSites.Parks) Include(park.Centre, PropKinds.Cars);
            foreach (var prop in LaunchSites.Props) Include(prop.At, PropKinds.Cars);
            foreach (var fence in LaunchSites.FencePieces) Include(Middle(fence), PropKinds.Cars);
        }
        return [.. keys];
    }

    private static LatLon Middle(IReadOnlyList<LatLon> f) => new((f[0].Lat + f[^1].Lat) / 2, (f[0].Lon + f[^1].Lon) / 2);
    private static string _textures = "";
    private static bool _failed;
    private static int _frame, _probe;
    private static readonly CityReach Reach = new();
    private static double _height;
    private static readonly Dictionary<Key, Block> Blocks = [];
    private static readonly List<Leaving> Gone = [];
    private static int _evicted;                // the frame a block last had to make room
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
        _siteKeys = SiteKeys(config);
        _textures = Path.Combine(modDir, "Textures");
        _tiles = new CityTiles(config.MapRoot.Length == 0 ? null : config.MapRoot, OnDemandCache.CitiesFolder(config.CacheRootPath));
        if (config.ParkedCars || config.Landmarks) _sites = new SiteTiles(config.MapRoot.Length == 0 ? null : config.MapRoot);
        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(bind, prefix: new HarmonyMethod(typeof(CityRuntime), nameof(BindPrefix)));
        _harmony.Patch(update, postfix: new HarmonyMethod(typeof(CityRuntime), nameof(UpdateRenderDataPostfix)));
        Shader.PartGlowHook.Install(_harmony);
        Shader.BuildingShadowHook.Install(_harmony);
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
            Night.PadLights.Frame(body, viewport, camera, cam, night);
        }

        int drawn = 0;
        doubleQuat ccf2Cce = body.GetCcf2Cce();
        long now = Stopwatch.GetTimestamp();
        bool fades = Shader.PartGlowHook.On;
        foreach (Block b in _order)
        {
            if (b.Shown is not { } shown) continue;
            if (Lit(b.Key, shown.Frame.Up)) b.Light ??= Night.NightRuntime.LightAt(b.Centre);
            Draw(b.Key, shown, b.Light ?? 0, Stopwatch.GetElapsedTime(b.Since, now).TotalSeconds);
        }
        for (int i = Gone.Count - 1; i >= 0; i--)
        {
            Leaving g = Gone[i];
            double there = g.At > now ? 1 : 1 - Stopwatch.GetElapsedTime(g.At, now).TotalSeconds / FadeSeconds;
            if (there > 0) Draw(g.Key, g.Was, g.Light, there * FadeSeconds);
            else if (main)
            {
                MeshArena.Remove(g.Was.Mesh);
                Gone.RemoveAt(i);
            }
        }
        if (main) Drawn = drawn;

        void Draw(Key key, Placed shown, float light, double shownS)
        {
            if (!BuildingLod.AboveHorizon(cam, shown.Frame.OriginCcf, shown.Radius, body.MeanRadius)) return;
            // Near blocks are never culled: their shadows may fall into view.
            if ((cam - shown.Frame.OriginCcf).Length > shown.Radius + 300)
            {
                Vec3d o = shown.Frame.OriginCcf;
                double3 ego = camera.EclToEgo(body.GetPositionEclFromCce(new double3(o.X, o.Y, o.Z).Transform(ccf2Cce)));
                if (camera.IsSphereOutsideFov(ego, shown.Radius)) return;
            }
            SurfaceFrame frame = shown.Frame;
            if (key.Site) shownS = RiseSeconds;
            double risen = shownS / RiseSeconds;
            int fade = fades ? Shader.PartGlowPatch.Faded(shownS / FadeSeconds) : 0;
            if (!fades && risen < 1) frame = frame with { OriginCcf = frame.OriginCcf - frame.Up * (shown.HeightM * Math.Pow(1 - Math.Max(0, risen), 3)) };
            float4x4 model = BuildingRuntime.ModelMatrix(body, camera, ccf2Cce, frame);
            bool lit = Lit(key, shown.Frame.Up);
            uint street = (uint)(255 * Math.Clamp(light * Night.NightRuntime.Gain, 0, 1));
            shown.Mesh.Model.AddInstance(new PartModel.PerInstanceData
            {
                ModelMatrix = model, StateBitFlag = (lit ? Shader.PartGlowPatch.StateBit : NoGlow) | fade, EmissiveColor = street * 0x01010101u,
            }, viewport, frameIndex);
            if (shown.Mesh.Roofs is { } roofs && RoofTextures.Handle(key.X, key.Y) is >= 0 and var photo)
            {
                shown.Mesh.RoofTexture = photo;
                roofs.AddInstance(new PartModel.PerInstanceData { ModelMatrix = model, StateBitFlag = NoGlow | fade }, viewport, frameIndex);
            }
            drawn++;
        }
    }

    /// <summary>Takes a block's mesh off the screen: solid until <paramref name="at"/>, then it dissolves. At once when nothing can fade.</summary>
    private static void Leave(Block b, long at)
    {
        if (b.Coming != null) MeshArena.Remove(b.Coming.Mesh);
        if (b.Shown is { } shown)
        {
            if (!b.Key.Site && Shader.PartGlowHook.On && Enabled) Gone.Add(new Leaving(b.Key, shown, b.Light ?? 0, at));
            else MeshArena.Remove(shown.Mesh);
        }
        b.Coming = b.Shown = null;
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

    /// <summary>The camera over the ground between the last two plans, m/s: swung round, it goes tens of kilometres a second.</summary>
    private static double _speed;
    private static Vec3d _cam;
    private static long _planned;

    /// <summary>Gone by before it would stand: making it would only take the cores and the collector's time.</summary>
    private static bool RacesPast(Block b) => _speed * CrossedS > Range(b.Key.Quarter) || (b.Shown != null && _speed > ReshapeBelowMps);

    /// <summary>Scores every block in reach, adds the new ones, forgets the far ones.</summary>
    private static void Plan(Celestial body, Vec3d cam, Camera camera)
    {
        Vec3d up = cam.Normalized();
        double height = Math.Max(0, cam.Length - body.MeanRadius - body.GetTerrainHeightFromDirCcf(new double3(up.X, up.Y, up.Z), accurate: false));
        _height = height;
        _speed = _planned == 0 ? 0 : (cam - _cam).Length / Math.Max(1e-3, Stopwatch.GetElapsedTime(_planned).TotalSeconds);
        (_cam, _planned) = (cam, Stopwatch.GetTimestamp());
        bool settled = _order.Count > 0 && _order.All(b => PropKinds.Is(b.Key.Quarter) || b.Empty || b.Shown != null || b.NotBefore > Stopwatch.GetTimestamp());
        // What is on its way out is not counted: the range would shrink further for it.
        Reach.Step(Math.Max(MeshArena.Fill(Gone.Sum(g => g.Was.Mesh.Bytes)), _order.Count(b => b.Shown != null || b.Coming != null) / (double)Slots), settled);
        foreach (Block b in Blocks.Values) b.Wanted = false;
        double lat = Math.Asin(Math.Clamp(up.Z, -1, 1)) * 180 / Math.PI, lon = Math.Atan2(up.Y, up.X) * 180 / Math.PI;
        if (height < Reach.LandmarkM && Math.Abs(lat) < 84) Want(body, lat, lon, height);

        foreach (Block b in Blocks.Values.Where(b => !b.Wanted).ToList())
        {
            Leave(b, HandedOver(b.Key));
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
            b.Turn = b.Score * Range(b.Key.Quarter) * (camera.IsSphereOutsideFov(ego, 1000) ? 3 : 1) * (PropKinds.Is(b.Key.Quarter) ? 2 : 1);
        }
        _turns = [.. _order.OrderByDescending(b => b.Key.Site).ThenBy(b => b.Shown != null).ThenBy(b => b.Turn)];
        // Landmark blocks reach farthest, so every tile in use has one; its score is the tile's distance.
        RoofTextures.Want(_order.Where(b => b.Key.Quarter == CityGrid.Landmarks && b.Score * Reach.LandmarkM < (RoofTextures.Handle(b.Key.X, b.Key.Y) >= 0 ? RoofPhotoKeptM : RoofPhotoRangeM)).Select(b => ((b.Key.X, b.Key.Y), b.Score * Reach.LandmarkM)));
        foreach (Block b in _order) // a photo has come: the roofs are made again to show it
        {
            if (b.Shown is not { } s || b.Coming != null || PropKinds.Is(b.Key.Quarter)) continue;
            // Far out they go back to plain colours, before the photo is given up: without it they would not be drawn.
            if (s.PaletteRoofs ? HasPhoto(b, RoofPhotoRangeM) : !HasPhoto(b, RoofPaletteFromM)) b.Stale = true;
        }

        // The ground may have changed under a block (heights that arrived since): look at one block a turn.
        if (_order.Count == 0) return;
        Block check = _order[_probe++ % _order.Count];
        if (check.Shown is not { } shown || check.Coming != null) return;
        Vec3d dir = shown.Frame.Up;
        double was = shown.Frame.OriginCcf.Length - body.MeanRadius;
        if (Math.Abs(body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true) - was) >= 0.3) check.Stale = true;
    }

    private static bool HasPhoto(Block b, double within) => b.Score * Range(b.Key.Quarter) < within && RoofTextures.Handle(b.Key.X, b.Key.Y) >= 0;

    private static double Range(int quarter) => quarter >= PropKinds.Cars ? PropKinds.CarsM : quarter == PropKinds.FarLandmarks ? PropKinds.FarLandmarksM
        : quarter == PropKinds.NearLandmarks ? PropKinds.NearLandmarksM : quarter == CityGrid.Landmarks ? Reach.LandmarkM : quarter == CityGrid.Large ? Reach.LargeM : Reach.SmallM;

    private static bool Ready(int x, int y, int quarter) => Blocks.TryGetValue(new Key(x, y, quarter), out Block? b) && (b.Shown != null || b.Empty);

    /// <summary>
    /// When a block may start to dissolve: small buildings change between quarters and a whole tile, and what takes over comes
    /// in over what is there, so that no ground shows through.
    /// </summary>
    private static long HandedOver(Key key)
    {
        long now = Stopwatch.GetTimestamp(), since = 0;
        if (key.Quarter is >= 0 and < 4) Look(CityGrid.SmallTile);
        else if (key.Quarter == CityGrid.SmallTile) for (int q = 0; q < 4; q++) Look(q);
        return Math.Max(now, since + (long)(FadeSeconds * Stopwatch.Frequency));

        void Look(int q)
        {
            if (Blocks.TryGetValue(key with { Quarter = q }, out Block? b) && b.Wanted && b.Shown != null) since = Math.Max(since, b.Since);
        }
    }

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
                Small(x, y);
                if (_config.Landmarks)
                {
                    Add(x, y, PropKinds.FarLandmarks, PropKinds.FarLandmarksM);
                    Add(x, y, PropKinds.NearLandmarks, PropKinds.NearLandmarksM);
                }
                if (_config.ParkedCars)
                    for (int q = 0; q < 4; q++) Add(x, y, PropKinds.Cars + q, PropKinds.CarsM);
            }

        foreach (Key site in _siteKeys) Add(site.X, site.Y, site.Quarter, Range(site.Quarter), true);

        // Near: quarters. Far: the whole tile in one, for fewer draws. What was there stays until the other is.
        void Small(int x, int y)
        {
            int column = (x % n + n) % n;
            double away = Distance(x, y, 1);
            if (away > Reach.SmallM * Hysteresis) return;
            bool quarters = Enumerable.Range(0, 4).Any(q => Blocks.ContainsKey(new Key(column, y, q))), whole = Blocks.ContainsKey(new Key(column, y, CityGrid.SmallTile));
            bool near = away < (quarters && !whole ? WholeFromM : QuartersWithinM);
            if (near || (quarters && !Ready(column, y, CityGrid.SmallTile)))
                for (int q = 0; q < 4; q++) Add(x, y, q, Reach.SmallM);
            if (!near || (whole && Enumerable.Range(0, 4).Any(q => !Ready(column, y, q) && Distance(x + (q & 1) * 0.5, y + (q >> 1) * 0.5, 0.5) < Reach.SmallM))) Add(x, y, CityGrid.SmallTile, Reach.SmallM);
        }

        double Distance(double left, double top, double size)
        {
            double dx = Math.Max(0, Math.Max(left - cx, cx - (left + size))), dy = Math.Max(0, Math.Max(top - cy, cy - (top + size)));
            return Math.Sqrt((dx * dx + dy * dy) * tileM * tileM + height * height);
        }

        void Add(int x, int y, int q, double range, bool site = false)
        {
            // The bits of a quarter are the same for small buildings (0..3) and cars (4..7).
            double size = q < 0 ? 1 : 0.5, left = q < 0 ? 0 : (q & 1) * 0.5, top = q < 0 ? 0 : (q >> 1 & 1) * 0.5;
            double score = Distance(x + left, y + top, size) / range;
            var key = new Key((x % n + n) % n, y, q, site);
            bool there = Blocks.TryGetValue(key, out Block? b);
            if (score > (there ? Hysteresis : 1)) return;
            if (!there) Blocks[key] = b = new Block { Key = key, Centre = CityGrid.At(key.X + left + size / 2, y + top + size / 2) };
            b!.Wanted = true;
            b.Score = score;
            double away = score * range;
            if (q is CityGrid.SmallTile or >= 0 and < 4)
            {
                b.Level = away > (b.Level >= CityMesh.FewBoxes ? AllWithinM : FewFromM) ? CityMesh.FewBoxes
                    : away > (b.Level >= CityMesh.Boxes ? NoBoxesWithinM : BoxesFromM) || q < 0 ? CityMesh.Boxes : CityMesh.Full;
            }
            else
            {
                var (plain, full) = PropKinds.Is(q) ? PropKinds.Detail(q) : (PlainFromM, FullWithinM);
                b.Level = away > (b.Level > CityMesh.Full ? full : plain) ? CityMesh.Plain : CityMesh.Full;
            }
            if (b.Shown is { } s && b.Coming == null && b.Task == null && b.Built == null && s.Level != b.Level) b.Stale = true;
            if (b.Empty && b.Level < b.EmptyLevel) b.Empty = false;
        }
    }

    /// <summary>Buildings stand on the ground of the moment they are made: no new ones while it is still on its way under them.</summary>
    private static bool GroundHasCome(Block b)
    {
        double size = b.Key.Quarter < 0 ? 0.45 : 0.22; // from the middle nearly to the corners, in tiles
        var (x, y) = CityGrid.Position(b.Centre.Lat, b.Centre.Lon);
        for (int i = 0; i < 5; i++)
        {
            LatLon at = i == 4 ? b.Centre : CityGrid.At(x + ((i & 1) == 0 ? -size : size), y + (i < 2 ? -size : size));
            if (!Heights.OnDemandHeights.Settled(SurfaceFrame.DirCcf(at.Lat, at.Lon))) return false;
        }
        return true;
    }

    private static long Later(TimeSpan t) => Stopwatch.GetTimestamp() + (long)(t.TotalSeconds * Stopwatch.Frequency);

    /// <summary>Takes finished meshes and starts new builds, nearest for their range first.</summary>
    private static void Pump(Celestial body)
    {
        int building = 0;
        long now = Stopwatch.GetTimestamp();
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
                (b.Empty, b.EmptyLevel) = (mesh.Indices.Length == 0, mesh.Level);
                b.Built = b.Empty ? null : mesh;
                b.Stale = false;
                if (b.Empty) Leave(b, now);
                continue;
            }
            b.Waited++;
            b.NotBefore = Later(!task.IsCompletedSuccessfully ? RetryAfter : b.Key.Quarter >= PropKinds.Cars && b.Waited > PropKinds.PhotoTurns ? PropKinds.PhotoLater : TerrainAfter);
            if (task.Exception?.InnerException is { } ex and not (SourceUnavailableException or OperationCanceledException or ObjectDisposedException))
                Log.WarnOnce("city-build", $"City: a block could not be built (tried again later): {ex}");
        }

        long props = 0;
        foreach (Block b in _order)
            if (PropKinds.Is(b.Key.Quarter)) props += (b.Shown?.Mesh.Bytes ?? 0) + (b.Coming?.Mesh.Bytes ?? 0);
        foreach (Block b in _order)
        {
            if (b.Coming is { Mesh.State: MeshArena.BlockState.Live } live)
            {
                b.Coming = null;
                if (b.Shown == null) b.Since = now;
                else if (b.Shown.Level == live.Level) MeshArena.Remove(b.Shown.Mesh);
                else
                {
                    // Another shape: it dissolves in over the old one, which goes after it.
                    Leave(b, now + (long)(FadeSeconds * Stopwatch.Frequency));
                    b.Since = Shader.PartGlowHook.On ? now : 0;
                }
                b.Shown = live;
            }
            if (b.Built == null || b.Coming != null) continue;
            bool isProp = PropKinds.Is(b.Key.Quarter);
            if (isProp)
            {
                long size = (long)b.Built.Vertices.Length * MeshVertex.Size + (long)b.Built.Indices.Length * sizeof(uint);
                if (props + size > MeshArena.CapacityBytes * PropKinds.Share || MeshArena.UsedBytes + size > MeshArena.CapacityBytes * PropKinds.UntilFull)
                {
                    b.Built = null; // what is drawn of it stays
                    b.NotBefore = Later(FullFor);
                    continue;
                }
                props += size;
            }
            if (MeshArena.TryAdd(b.Built.Vertices, b.Built.Indices, b.Built.Radius, b.Built.RoofStart) is not { } placed)
            {
                // Full: the block farthest for its range makes room, if it is farther than this one. Its space takes a few frames.
                if (_frame - _evicted < 8) break;
                Block? far = isProp ? null : _order.LastOrDefault(o => PropKinds.Is(o.Key.Quarter) && (o.Shown != null || o.Coming != null))
                    ?? _order.LastOrDefault(o => o.Shown != null || o.Coming != null);
                if (far != null && (PropKinds.Is(far.Key.Quarter) || far.Score > b.Score * 1.1))
                {
                    Free(far);
                    far.NotBefore = Later(FullFor);
                    _evicted = _frame;
                    break;
                }
                b.Built = null;
                b.NotBefore = Later(FullFor);
                continue;
            }
            b.Coming = new Placed(placed, b.Built.Frame, b.Built.Radius, b.Built.HeightM, b.Built.RoofStart < 0 && !isProp, b.Built.Level);
            b.Built = null;
        }

        RoofTextures.Pump(_tiles!, _speed * CrossedS < RoofPhotoRangeM);
        _pads ??= FindPads(body);
        foreach (Block b in _turns)
        {
            if (building >= MaxBuilds) break;
            if (!b.Wanted) continue;
            if ((b.Shown != null && !b.Stale) || b.Coming != null || b.Built != null || b.Task != null || b.Empty || b.NotBefore > now || RacesPast(b)) continue;
            if (!b.Key.Site && !b.Grounded && !(b.Grounded = GroundHasCome(b)))
            {
                if (b.Fetch == null && _order.Count(o => o.Fetch is { IsCompleted: false }) < MaxBuilds)
                {
                    OnDemandCache cache = OnDemandRuntime.Cache!;
                    Key key = b.Key;
                    b.Fetch = BakeThreads.Shared.Front.Run(async () =>
                    {
                        try
                        {
                            await _tiles!.BuildingsAsync(key.X, key.Y, url => cache.OpenSource(MapTiles.CacheGroup, url), CancellationToken.None);
                        }
                        catch (Exception)
                        {
                            // The build that follows asks again, and says what is wrong.
                        }
                    });
                }
                continue;
            }
            b.Task = PropKinds.Is(b.Key.Quarter) ? StartProps(body, b.Key, b.Centre, _pads, b.Level > CityMesh.Full) : Start(body, b.Key, b.Centre, _pads, b.Level, HasPhoto(b, RoofPaletteFromM));
            building++;
        }
        if (_frame % 60 == 0)
            Status = string.Create(CultureInfo.InvariantCulture,
                $"on: {_order.Count(b => b.Shown != null)} of {_order.Count} blocks, {_order.Count(b => b.Empty)} empty, {building} building, {Drawn} drawn, "
                + $"{MeshArena.UsedBytes / 1048576.0:F1} of {MeshArena.CapacityBytes / 1048576.0:F0} MB, out to {Reach.LandmarkM / 1000:F0}/{Reach.LargeM / 1000:F1}/{Reach.SmallM / 1000:F1} km") + (RoofTextures.On ? ", " + RoofTextures.Status : "");
        if (_config.PredictTelemetry && _frame % 600 == 0) Log.Info($"City: {Status}; MB landmarks {Mb(CityGrid.Landmarks):F1}, large {Mb(CityGrid.Large):F1}, small {Mb(0):F1} near, {Mb(CityGrid.SmallTile):F1} far, {Gone.Count} leaving"
            + (_sites == null ? "" : $", props {_order.Where(b => b.Shown != null && PropKinds.Is(b.Key.Quarter)).Sum(b => b.Shown!.Mesh.Bytes) / 1048576.0:F1}"));
        double Mb(int kind) => _order.Where(b => b.Shown != null && !PropKinds.Is(b.Key.Quarter) && Math.Min(b.Key.Quarter, 0) == kind).Sum(b => b.Shown!.Mesh.Bytes) / 1048576.0;
    }

    // ---- building a block (bake threads) ----

    private static Task<CityBlockMesh?> Start(Celestial body, Key key, LatLon centre, List<(Vec3d Dir, double KeepM)> pads, int level, bool photoRoofs)
    {
        OnDemandCache cache = OnDemandRuntime.Cache!;
        var photo = new PhotoColours(cache.Pages, [.. OnDemandRuntime.Sources.Select(s => s.Layer)]);
        (int, int)? photoTile = photoRoofs ? (key.X, key.Y) : null;
        double meanRadius = body.MeanRadius;
        double lowest = Heights.HeightRuntime.Armed ? BasePlacement.MinBaseHeightsM : BasePlacement.MinBaseM;
        var done = new TaskCompletionSource<CityBlockMesh?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = BakeThreads.Shared.Front.Run(async () =>
        {
            try
            {
                using var mine = photo;
                IRangeSource Open(string url) => cache.OpenSource(MapTiles.CacheGroup, url);
                Task<IReadOnlyList<Landmark>>? marks = _config.Landmarks ? MarksAsync(key, Open) : null;
                var all = await _tiles!.BuildingsAsync(key.X, key.Y, Open, CancellationToken.None);
                if (marks != null && (await marks) is { Count: > 0 } drawn) all = Landmark.Without(all, drawn);
                var here = CityGrid.Select(all, key.X, key.Y, key.Quarter)
                    .Where(b => !BuildingRuntime.Covers(b.Centre) && !NearPad(pads, b.Centre, Math.Sqrt(b.AreaM2), meanRadius)).ToList();
                // No building gives an empty mesh; null means the terrain is not there yet.
                double Ground(Vec3d dir) => body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true);
                done.SetResult(here.Count == 0 ? new CityBlockMesh([], [], default, 0, 0, 0) { Level = level }
                    : level >= CityMesh.Boxes ? CityMesh.BuildBoxes(here, centre, meanRadius, Ground, photo.RoofCell, lowest, photoTile, level == CityMesh.FewBoxes)
                    : CityMesh.Build(here, centre, meanRadius, Ground, photo.RoofCell, lowest, photoTile, level == CityMesh.Plain));
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return done.Task;
    }

    /// <summary>The landmarks that stand in for a building; none when the map of them does not come, which no building waits for long.</summary>
    private static async Task<IReadOnlyList<Landmark>> MarksAsync(Key key, Func<string, IRangeSource> open)
    {
        try
        {
            SiteTile sites = await _sites!.SitesAsync(key.X, key.Y, open, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
            return sites.Landmarks;
        }
        catch (Exception ex) when (ex is SourceUnavailableException or TimeoutException or InvalidDataException or OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>A launch site's own floodlights in this tile, in place of the plain light masts the map has at the same spots.</summary>
    private static void Floodlights(List<Landmark> here, Key key)
    {
        foreach (var l in LaunchSites.Lights)
        {
            here.RemoveAll(m => m.Kind == LandmarkKind.LightMast && Math.Abs(m.At.Lat - l.At.Lat) < 5e-5 && Math.Abs(m.At.Lon - l.At.Lon) < 5e-5);
            var (x, y) = CityGrid.Position(l.At.Lat, l.At.Lon);
            if (key.Site && (int)x == key.X && (int)y == key.Y) here.Add(new Landmark(LandmarkKind.Floodlight, l.At, l.HeightM, 0, l.Heading, 0));
        }
    }

    private static bool NearPad(List<(Vec3d Dir, double KeepM)> pads, LatLon at, double size, double meanRadius)
    {
        Vec3d dir = SurfaceFrame.DirCcf(at.Lat, at.Lon);
        foreach (var (pad, keep) in pads)
            if ((dir - pad).Length * meanRadius < keep + size) return true;
        return false;
    }

    private static Task<CityBlockMesh?> StartProps(Celestial body, Key key, LatLon centre, List<(Vec3d Dir, double KeepM)> pads, bool far)
    {
        OnDemandCache cache = OnDemandRuntime.Cache!;
        // Only the aerials show a car.
        var photo = new PhotoColours(cache.Pages, [.. OnDemandRuntime.Sources.Select(s => s.Layer).Where(l => l.CacheGroup == "aerials")]);
        double meanRadius = body.MeanRadius;
        double lowest = Heights.HeightRuntime.Armed ? BasePlacement.MinBaseHeightsM : BasePlacement.MinBaseM;
        double Ground(Vec3d dir) => body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true);
        var done = new TaskCompletionSource<CityBlockMesh?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = BakeThreads.Shared.Front.Run(async () =>
        {
            try
            {
                using var mine = photo;
                IRangeSource Open(string url) => cache.OpenSource(MapTiles.CacheGroup, url);
                SiteTile sites = key.Site ? SiteTile.Nothing : await _sites!.SitesAsync(key.X, key.Y, Open, CancellationToken.None);
                var nothing = new CityBlockMesh([], [], default, 0, 0, 0);
                if (key.Quarter < 0)
                {
                    // The own site set's area has its towers from that set or from other mods.
                    IReadOnlyList<CityBuilding> same = sites.Landmarks.Count == 0 ? [] : await _tiles!.BuildingsAsync(key.X, key.Y, Open, CancellationToken.None);
                    var here = sites.Landmarks.Select(l => l.With(same)).Where(l => l.Far == (key.Quarter == PropKinds.FarLandmarks) && !BuildingRuntime.Covers(l.At, landmark: true) && !NearPad(pads, l.At, 10, meanRadius)).ToList();
                    foreach (var tower in LaunchSites.WaterTowers)
                    {
                        here.RemoveAll(m => m.Kind == LandmarkKind.WaterTower && Math.Abs(m.At.Lat - tower.At.Lat) < .0002 && Math.Abs(m.At.Lon - tower.At.Lon) < .0002);
                        if (key.Site && Here(tower.At) && tower.Far == (key.Quarter == PropKinds.FarLandmarks)) here.Add(tower);
                    }
                    if (key.Quarter == PropKinds.NearLandmarks) Floodlights(here, key);
                    done.SetResult(here.Count == 0 ? nothing : PropBlocks.Landmarks(here, centre, meanRadius, Ground, lowest, far));
                    return;
                }
                var parks = (key.Site ? LaunchSites.Parks.Where(p => Here(p.Centre)) : sites.Parks)
                    .Where(p => QuarterOf(p.Centre) == key.Quarter - PropKinds.Cars).ToList();
                var placed = !key.Site ? [] : LaunchSites.Props.Where(p => Here(p.At) && QuarterOf(p.At) == key.Quarter - PropKinds.Cars).ToList();
                var fences = !key.Site ? [] : LaunchSites.FencePieces.Where(f => Middle(f) is var m && Here(m) && QuarterOf(m) == key.Quarter - PropKinds.Cars).ToList();
                if (parks.Count == 0 && placed.Count == 0 && fences.Count == 0)
                {
                    done.SetResult(nothing);
                    return;
                }
                // Cars by chance would not be on those of the photo when it does come: an empty car park is the better wait.
                if (!key.Site && parks.Exists(p => p.Photo && photo.Coming(p.Centre)))
                {
                    done.SetResult(null);
                    return;
                }
                IReadOnlyList<CityBuilding> buildings = key.Site ? [] : await _tiles!.BuildingsAsync(key.X, key.Y, Open, CancellationToken.None);
                done.SetResult(PropBlocks.Cars(parks, buildings, centre, meanRadius, Ground, lowest, far, at => NearPad(pads, at, 3, meanRadius), photo.Sharp, placed, fences));
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return done.Task;


        bool Here(LatLon at)
        {
            var (px, py) = CityGrid.Position(at.Lat, at.Lon);
            return (int)px == key.X && (int)py == key.Y;
        }

        int QuarterOf(LatLon at)
        {
            var (px, py) = CityGrid.Position(at.Lat, at.Lon);
            return (px - key.X >= 0.5 ? 1 : 0) + (py - key.Y >= 0.5 ? 2 : 0);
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
}

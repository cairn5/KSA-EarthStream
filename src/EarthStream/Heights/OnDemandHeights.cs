using System.Globalization;
using System.Reflection;
using Brutal.Numerics;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Heights;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Clutter;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;
using EarthStream.Gpu;
using EarthStream.OnDemand;
using EarthStream.Prediction;
using HarmonyLib;
using KSA;

namespace EarthStream.Heights;

/// <summary>
/// Elevation on demand in the game (design 10 §1 "Elevation", build section 10.8): Copernicus DEM GLO-30 pages baked
/// into the on-demand page cache and switched into the height layer set as an on-demand layer under the hand-baked
/// layers. Only with <c>heights</c>, <c>onDemand</c> and <c>onDemandHeights</c> all true; otherwise nothing here runs
/// and the height layer set is step 1's.
/// </summary>
/// <remarks>
/// <para><b>Threads.</b> <see cref="Configure"/> at install; <see cref="Frame"/> on the main thread from the G6 prefix
/// (after arming, before the vehicle solvers). The bakes run on this class's own <see cref="BakeScheduler"/> (its own
/// workers, writing into the imagery's page cache), so the imagery's camera lane never drops a height bake. Physics,
/// the composer and prewarm read published pages from the page cache on disk through the layer's loader: never from
/// the network, and never a page before it is published.</para>
/// <para><b>The ground never moves under a craft at rest.</b> A baked page is published (stock to real, or a coarser
/// real level to a finer one) only when its footprint is farther than <c>onDemandHeightsGuardM</c> from every craft
/// that is landed, splashed, rolling, or below <c>onDemandHeightsGuardAltitudeM</c> radar altitude, unless that craft
/// stands where a hand-baked layer has full coverage (then no on-demand page can change its ground). Held pages wait
/// and are published once the craft has gone. After a publish the physics terrain tiles of the other craft near the
/// new pages are flushed, and the GPU windows at and below the new level are composed again.</para>
/// <para><b>Saves.</b> Only <see cref="RestoreGround"/> takes pages back: a loaded save gets the ground it was made on.</para>
/// <para><b>Fail-soft.</b> Any exception stops the on-demand heights for the session (one log line): no more bakes or
/// publishes; what is published stays (the ground does not move back). It never freezes or un-arms the heights.</para>
/// </remarks>
internal static class OnDemandHeights
{
    private const int WantsEveryFrames = 15;
    private const int PublishEveryFrames = 30;
    private const int MaxPublishPerBatch = 256;
    private const int StatusEveryFrames = 3600;
    private const int Workers = 4;
    /// <summary>The camera wants levels whose texels are at least altitude / this.</summary>
    private const double AltitudePerTexel = 2000;
    /// <summary>Buildings and plants wait for the ground down to this level (6.5 m); what finer ones change is a few decimetres.</summary>
    private const int SettledLevel = 13;
    /// <summary>Nothing waits longer than this for a page (a slow line, or none).</summary>
    private static readonly TimeSpan SettleWait = TimeSpan.FromSeconds(15);
    /// <summary>A camera that has moved this far since the last look wants its pages at once.</summary>
    private const double JumpM = 3000;
    /// <summary>Offsets (m) round a guarded craft checked for full hand-baked coverage.</summary>
    private const double ShieldProbeM = 100;

    private static EarthStreamConfig _config = new();
    private static DynamicHeightLayer? _layer;
    private static Glo30Layer? _glo;
    /// <summary>Section 10.9: USGS 3DEP 1 m over GLO-30 in the US (onDemandHeights3dep); null when off.</summary>
    private static DynamicHeightLayer? _depLayer;
    private static DynamicHeightLayer? _relief;
    private static int _surveyPages;
    /// <summary>The launch sites' ground that ships with the mod, and those of its layers that are not a streamed one's pages.</summary>
    private static BundledGround? _bundle;
    private static IReadOnlyList<DynamicHeightLayer> _siteLayers = [];
    /// <summary>The list of lidar tiles cannot be read: no new 3DEP pages, but those that came with the mod stay.</summary>
    private static bool _noLidar;
    internal static readonly double CapeDatum = NavdToKsa.OffsetM(28.608299, -80.604127);
    internal static bool FullSurvey => _relief != null && _relief.PublishedCount == _surveyPages;
    internal static bool CapeActive => _relief != null && _relief.IsPublished(
        PageKey.FromDirection(PadGround.CapeDirection, _relief.MaxLevel));
    private static Usgs3depLayer? _dep;
    private static Task<LidarTiles>? _tiles;
    private static BakeScheduler? _scheduler;
    private static OnDemandCache? _cache;
    private static volatile bool _failed;
    private static long _frame;
    /// <summary>Baked pages waiting to be published, by layer name.</summary>
    private static readonly HashSet<(string Layer, PageKey Key)> Pending = new();
    private static readonly List<PageReady> Ready = new();
    private static long _published, _held, _readyEvents;
    /// <summary>What the camera last wanted down to <see cref="SettledLevel"/> (null = not known), and which of it is still on its way, since when.</summary>
    private static HashSet<ulong>? _wanted;
    private static Dictionary<ulong, long> _coming = new(), _late = new();
    private static readonly HashSet<(string, PageKey)> HeldBack = new();
    private static Vec3d _wantedFrom;
    private static long _unknownSince;
    private static FieldInfo? _updateState;

    public static string Status { get; private set; } = "off";

    /// <summary>The on-demand GLO-30 layer for the height layer set, or null (the step 1 set).</summary>
    public static DynamicHeightLayer? Layer => _layer;

    /// <summary>Every on-demand height layer for the set: GLO-30, and 3DEP when <c>onDemandHeights3dep</c> (empty when off).</summary>
    public static IReadOnlyList<DynamicHeightLayer> Layers { get; private set; } = [];
    /// <summary>Those that get new pages.</summary>
    private static IReadOnlyList<DynamicHeightLayer> Streamed => _layer == null ? [] : _depLayer == null || _noLidar ? [_layer] : [_layer, _depLayer];

    private static IEnumerable<DynamicHeightLayer> Dynamics => Layers;

    private static string BundleFolder(string modDir) => Path.Combine(modDir, "Ground");

    /// <summary>The mod came with ground, and the settings let it be used.</summary>
    public static bool HasBundle(EarthStreamConfig config, string modDir) =>
        config is { BundledGround: true, OnDemand: true, OnDemandHeights: true } && BundledGround.Exists(BundleFolder(modDir));

    /// <summary>At install, once the heights are going to load. Creates the layers only when every switch is on.</summary>
    public static void Configure(EarthStreamConfig config, string modDir)
    {
        _config = config;
        if (!config.OnDemandHeights)
        {
            Status = "off (onDemandHeights = false)";
            return;
        }
        if (!config.OnDemand)
        {
            Status = "off (onDemand = false)";
            Log.Info("Heights: onDemandHeights needs onDemand = true; elevation on demand is off.");
            return;
        }
        _layer = new DynamicHeightLayer(Glo30Layer.LayerName, Glo30Layer.DefaultMinLevel, Glo30Layer.DefaultMaxLevel, Glo30Layer.DefaultPriority, _ => null);
        if (config.OnDemandHeights3dep)
        {
            _depLayer = new DynamicHeightLayer(Usgs3depLayer.LayerName, Usgs3depLayer.DefaultMinLevel, Usgs3depLayer.DefaultMaxLevel, Usgs3depLayer.DefaultPriority, _ => null);
            _relief = CapeRelief.Create(Usgs3depLayer.DefaultPriority + 1, CapeDatum);
            _surveyPages = _relief.PublishedCount;
            _tiles = Task.Run(() => LidarTiles.Shipped);
            Log.Info($"Heights: USGS 3DEP 1 m on demand (contiguous US) L{_depLayer.MinLevel}..L{_depLayer.MaxLevel} priority {_depLayer.Priority}, over GLO-30, under the hand-baked layers.");
        }
        if (HasBundle(config, modDir))
            AddBundle(config, BundleFolder(modDir));
        DynamicHeightLayer?[] all = [_layer, _depLayer, _relief, .. _siteLayers];
        Layers = [.. all.OfType<DynamicHeightLayer>()];
        Status = "waiting for the on-demand cache";
        Log.Info($"Heights: elevation on demand (GLO-30) L{_layer.MinLevel}..L{_layer.MaxLevel} priority {_layer.Priority} under the hand-baked layers; "
                 + $"guard {_config.OnDemandHeightsGuardM:0} m round craft at rest or below {_config.OnDemandHeightsGuardAltitudeM:0} m.");
    }

    /// <summary>Before anything reads the layers: the ground that came with the mod is in them from the start.</summary>
    private static void AddBundle(EarthStreamConfig config, string folder)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // A player with the whole hand-made layer keeps it.
        _bundle = BundledGround.Open(folder, name => File.Exists(Path.Combine(config.HeightsPyramidPath, name, LayerInfo.FileName)), m => Log.Warning("Heights: " + m));
        var own = new List<DynamicHeightLayer>();
        foreach (string name in _bundle.Names)
        {
            if (name == Glo30Layer.LayerName) _bundle.AddTo(_layer!);
            else if (name != Usgs3depLayer.LayerName) own.Add(_bundle.CreateLayer(name));
            else if (_depLayer != null) _bundle.AddTo(_depLayer);
        }
        _siteLayers = own;
        Log.Info($"Heights: launch-site ground from {folder}: {string.Join(", ", _bundle.Names.Select(n => $"{n} {_bundle.Keys(n).Count} pages"))}, in place from the start ({sw.ElapsedMilliseconds} ms).");
    }

    /// <summary>Main thread, every armed frame (from the G6 prefix).</summary>
    public static void Frame(HeightField field, Celestial body, double3 cameraCcf)
    {
        if (_layer == null || _failed)
            return;
        try
        {
            _frame++;
            if (_scheduler == null && !TryAttach(body))
                return;
            if (!OnDemandRuntime.Active)
            {
                Stop("the on-demand tier is off");
                return;
            }
            Ready.Clear();
            _scheduler!.DrainReady(Ready);
            foreach (PageReady r in Ready)
            {
                _readyEvents++;
                if (r.HasData && Dynamics.Any(d => d.Name == r.Layer))
                    Pending.Add((r.Layer, r.Key));
            }
            if (_wanted != null && (new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z) - _wantedFrom).Length > Math.Max(JumpM, 0.3 * (cameraCcf.Length() - body.MeanRadius)))
                _wanted = null;
            if (_wanted == null || _frame % WantsEveryFrames == 0)
                UpdateWants(body, cameraCcf);
            if (_frame % PublishEveryFrames == 0 && Pending.Count > 0)
                PublishBatch(field, body);
            if (_frame % StatusEveryFrames == 0)
                Task.Run(() => Log.Info("Heights: " + StatusLine())); // takes the bake threads' locks
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    /// <summary>Nothing is being baked, and what has come is in use (or held back). For the scenario driver.</summary>
    public static bool Idle => _layer == null || _failed || (_scheduler is { IsIdle: true } && _wanted != null && Pending.Count <= HeldBack.Count);

    /// <summary>
    /// False while real ground is on its way to a place near the camera: what is put there now would stand wrong in a moment. True
    /// once it has come, and where none is to come, it is held back for a craft at rest, or it keeps everyone waiting. Main thread.
    /// </summary>
    public static bool Settled(Vec3d dir) => Settled(PageKey.FromDirection(dir, SettledLevel));

    /// <inheritdoc cref="Settled(Vec3d)"/>
    public static bool Settled(PageKey key)
    {
        if (_layer == null || _failed)
            return true;
        if (_wanted is not { } wanted)
        {
            if (_unknownSince == 0) _unknownSince = System.Diagnostics.Stopwatch.GetTimestamp();
            return System.Diagnostics.Stopwatch.GetElapsedTime(_unknownSince) > SettleWait;
        }
        for (int level = key.Level; level >= _layer.MinLevel; level--)
        {
            ulong k = key.AncestorAt(level).Value;
            if (!wanted.Contains(k)) continue;
            if (_coming.ContainsKey(k)) return false;
            if (level <= _layer.MaxLevel) return true; // coarser ground does not show through
        }
        return true;
    }

    public static string StatusLine()
    {
        if (_scheduler is not { } s || _glo is not { } g)
            return $"elevation on demand {Status}";
        BakeCounters c = s.CountersFor(g.Name);
        string dep = "";
        if (_dep is { } d && _depLayer is { } dl)
        {
            BakeCounters e = s.CountersFor(d.Name);
            dep = string.Create(CultureInfo.InvariantCulture, $"; 3DEP published {dl.PublishedCount}, queued {e.Queued} in flight {e.InFlight} baked {e.Baked} nodata {e.NoData} failed {e.Failed}");
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"elevation on demand {Status}: published {_layer?.PublishedCount ?? 0} ({_published} this session), pending {Pending.Count}, held {_held}, "
            + $"queued {c.Queued} in flight {c.InFlight} baked {c.Baked} nodata {c.NoData} failed {c.Failed}{dep}, "
            + $"fetched {(_cache?.BytesFetched(Glo30Layer.Group) ?? 0) / 1048576.0:F1} MB");
    }

    public static void Shutdown()
    {
        try
        {
            _scheduler?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: stopping the elevation bakes failed: {ex.Message}");
        }
        _scheduler = null;
    }

    // ---- attach ----

    private static bool TryAttach(Celestial body)
    {
        OnDemandCache? cache = OnDemandRuntime.Cache;
        if (cache == null || !OnDemandRuntime.Active)
            return false;
        if (_depLayer != null && !_noLidar && !_tiles!.IsCompletedSuccessfully)
        {
            if (!_tiles.IsFaulted)
                return false; // the list is being read
            Log.Warning($"Heights: the list of lidar tiles cannot be read, so there is no 3DEP this session: {_tiles.Exception?.InnerException?.Message}");
            (_noLidar, _tiles) = (true, null);
        }
        var glo = new Glo30Layer();
        var dep = _depLayer != null && !_noLidar ? new Usgs3depLayer() : null;
        IOnDemandLayer[] bakeLayers = dep != null ? [glo, dep] : [glo];
        // WorldCover (the water rule's land map) goes through the imagery's group, so its blocks are fetched once.
        var scheduler = new BakeScheduler(bakeLayers, cache.Pages,
            (group, url) => cache.OpenSource(url.StartsWith(WaterRule.MapUrlRoot, StringComparison.OrdinalIgnoreCase) || url.Contains("esa-worldcover", StringComparison.OrdinalIgnoreCase)
                ? "worldcover" : group, url),
            new BakeSchedulerOptions { Workers = Workers, Log = m => Log.Warning("Heights: elevation on demand: " + m) });
        PageCache pages = cache.Pages;
        int version = glo.BakeVersion;
        // The game's pads stand on level ground (PadGround), in every layer alike. The Cape keeps its surveyed grade.
        var pads = body.BodyTemplate.Locations.Where(l => l.ShowGroundMarker && l.GetStaticObject() != null)
            .Select(l => PadGround.At(new Vec3d(l.ForwardCcf.X, l.ForwardCcf.Y, l.ForwardCcf.Z).Normalized(), l.GetStaticObject()!.FootprintRadius))
            .Where(p => (p.Dir - PadGround.CapeDirection).Length * CubeMap.EarthRadiusMeters > 30).ToList();
        _layer!.Loader = Shipped(Glo30Layer.LayerName, key =>
        {
            if (pages.TryGet(Glo30Layer.LayerName, key, version, out CachedPage page) != PageCacheStatus.Hit)
                return null;
            var rgba = new byte[PageLayout.PageBytes];
            PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba);
            PadGround.Apply(pads, key, rgba, levelledOnly: true);
            return rgba;
        });
        if (dep != null && _depLayer != null)
        {
            int depVersion = dep.BakeVersion;
            // The pages that came with the mod have been in use since the first frame, so they stay as they are.
            _depLayer.Loader = Shipped(Usgs3depLayer.LayerName, key =>
            {
                if (pages.TryGet(Usgs3depLayer.LayerName, key, depVersion, out CachedPage page) != PageCacheStatus.Hit)
                    return null;
                var rgba = new byte[PageLayout.PageBytes];
                PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba);
                PadGround.Apply(pads, key, rgba);
                return rgba;
            });
            Log.Info($"Heights: 3DEP on demand attached. {dep.Attribution}.");
        }
        _dep = dep;
        _glo = glo;
        _cache = cache;
        _scheduler = scheduler;
        Status = "on";
        Log.Info($"Heights: elevation on demand attached to the page cache {cache.Root} ({Workers} bake threads). {glo.Attribution}.");
        return true;
    }

    private static Func<PageKey, byte[]?> Shipped(string layer, Func<PageKey, byte[]?> cached) => _bundle?.Over(layer, cached) ?? cached;

    private static void Stop(string why)
    {
        _failed = true;
        Status = $"off ({why}; published pages stay)";
        Log.Warning($"Heights: elevation on demand stops: {why}. Pages already in use stay, so the ground does not move back.");
        Task.Run(Shutdown);
    }

    private static void Fail(Exception ex)
    {
        if (_failed)
            return;
        Log.Error($"Heights: elevation on demand failed and is off for this session (published pages stay; the heights stay armed): {ex}");
        Stop($"error: {ex.GetType().Name}");
    }

    // ---- what to bake ----

    /// <summary>
    /// The camera lane: per level L5..L11 that the camera's altitude can use, the pages round its ground point (nearer
    /// first); the chain under the camera first; plus the finest level round every craft with a physics bubble and the
    /// predicted impact. Pages already in the cache are queued for publishing instead of baked.
    /// </summary>
    private static void UpdateWants(Celestial body, double3 cameraCcf)
    {
        DynamicHeightLayer layer = _layer!;
        double radius = body.MeanRadius;
        double altitude = Math.Max(0, cameraCcf.Length() - radius);
        var cameraDir = new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z).Normalized();
        var wants = new Dictionary<ulong, float>();
        int finest = Dynamics.Max(d => d.MaxLevel);
        for (int level = layer.MinLevel; level <= finest; level++)
        {
            double texel = CubeMap.TexelSizeAtFaceCentre(level, radius);
            if (level > layer.MinLevel && texel < altitude / AltitudePerTexel)
                break;
            double page = texel * PageLayout.PayloadSize;
            AddDisc(wants, cameraDir, level, 1.5 * page + Math.Min(altitude, 2 * page), page, radius, 1f);
        }
        foreach (Vehicle vehicle in Universe.CurrentSystem!.All.OfType<Vehicle>())
        {
            if (vehicle.HasPhysicsBubble && HeightRuntime.TryGroundDirection(vehicle, body, out double3 p))
            {
                foreach (DynamicHeightLayer d in Streamed)
                {
                    double page = CubeMap.TexelSizeAtFaceCentre(d.MaxLevel, radius) * PageLayout.PayloadSize;
                    AddDisc(wants, new Vec3d(p.X, p.Y, p.Z).Normalized(), d.MaxLevel, page, page, radius, 2f);
                }
            }
        }
        if (PredictorRuntime.LastSet?.ImpactDirection is { } impact)
        {
            foreach (DynamicHeightLayer d in Streamed)
            {
                double page = CubeMap.TexelSizeAtFaceCentre(d.MaxLevel, radius) * PageLayout.PayloadSize;
                AddDisc(wants, impact.Normalized(), d.MaxLevel, page, page, radius, 1.5f);
            }
        }

        var list = new List<(PageKey, PagePriority)>(wants.Count);
        PageCache pages = _cache!.Pages;
        var baked = new List<(string, PageKey)>();
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        var wanted = new HashSet<ulong>();
        var coming = new Dictionary<ulong, long>();
        var late = new Dictionary<ulong, long>();
        foreach (var (k, error) in wants)
        {
            var key = PageKey.FromValue(k);
            bool bake = false, waits = false;
            foreach (DynamicHeightLayer d in Streamed)
            {
                if (key.Level < d.MinLevel || key.Level > d.MaxLevel || d.IsPublished(key))
                    continue;
                IOnDemandLayer source = d == _layer ? _glo! : _dep!;
                // A page that came with the mod and that a loaded save took back: it is here, nothing to bake.
                bool cached = _bundle?.Holds(d.Name, key) == true, noData = false;
                if (!cached && !pages.TryKnown(d.Name, key, source.BakeVersion, d.MinLevel, out cached, out noData))
                    return; // a bake thread holds the index: the next round asks again
                waits |= key.Level <= SettledLevel && !noData && !HeldBack.Contains((d.Name, key)) && (cached || source.MayCover(key));
                if (cached)
                    baked.Add((d.Name, key));   // baked earlier (this session or before): publish, no bake
                else
                    bake = true;
            }
            if (bake)
                list.Add((key, PagePriority.Now(key.Level, error)));
            if (key.Level > SettledLevel)
                continue;
            wanted.Add(k);
            if (!waits)
                continue;
            long since = _coming.TryGetValue(k, out long first) || _late.TryGetValue(k, out first) ? first : now;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(since, now) < SettleWait)
                coming[k] = since;
            else
                late[k] = since;
        }
        (_wanted, _coming, _late) = (wanted, coming, late);
        _wantedFrom = new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z);
        _unknownSince = 0;
        Pending.UnionWith(baked);
        int face = CubeMap.DirectionToFaceUv(cameraDir, out double u, out double v);
        _scheduler!.PostCameraWants(list, (face, u, v));
    }

    /// <summary>The pages of one level whose footprint meets a disc on the ground; error falls with distance in pages.</summary>
    private static void AddDisc(Dictionary<ulong, float> wants, Vec3d centre, int level, double radiusM, double pageM, double bodyRadius, float weight)
    {
        var east = Vec3d.Cross(Math.Abs(centre.Z) < 0.9 ? new Vec3d(0, 0, 1) : new Vec3d(1, 0, 0), centre).Normalized();
        var north = Vec3d.Cross(centre, east);
        double step = 0.5 * pageM / bodyRadius, r = radiusM / bodyRadius;
        int n = (int)Math.Ceiling(r / step);
        for (int j = -n; j <= n; j++)
        for (int i = -n; i <= n; i++)
        {
            double a = i * step, b = j * step, d2 = a * a + b * b;
            if (d2 > (r + step) * (r + step))
                continue;
            var key = PageKey.FromDirection(centre + east * a + north * b, level);
            float error = weight / (1f + (float)(Math.Sqrt(d2) * bodyRadius / pageM));
            if (!wants.TryGetValue(key.Value, out float e) || e < error)
                wants[key.Value] = error;
        }
    }

    // ---- publishing ----

    private static void PublishBatch(HeightField field, Celestial body)
    {
        double radius = body.MeanRadius;
        double guard = _config.OnDemandHeightsGuardM / radius;
        // Per layer: a craft on a higher layer's full ground does not feel the pages of a lower one.
        var guards = Dynamics.ToDictionary(d => d.Name, _ => new List<Vec3d>());
        var others = new List<(Vehicle Vehicle, Vec3d Dir)>();
        foreach (Vehicle vehicle in Universe.CurrentSystem!.All.OfType<Vehicle>())
        {
            if (!HeightRuntime.TryGroundDirection(vehicle, body, out double3 p))
                continue;
            var dir = new Vec3d(p.X, p.Y, p.Z).Normalized();
            if (IsAtRestOrLow(vehicle))
            {
                foreach (DynamicHeightLayer d in Dynamics)
                    if (!field.ShieldedAbove(dir, d.Priority, ShieldProbeM))
                        guards[d.Name].Add(dir);
            }
            else if (vehicle.HasPhysicsBubble)
                others.Add((vehicle, dir));
        }

        var publish = new List<(string Layer, PageKey Key)>();
        int held = 0;
        HeldBack.Clear();
        foreach (var (layerName, key) in Pending.OrderBy(k => k.Key.Level))
        {
            if (publish.Count >= MaxPublishPerBatch)
                break;
            if (Near(key, guards[layerName], guard))
            {
                held++;
                HeldBack.Add((layerName, key));
            }
            else
                publish.Add((layerName, key));
        }
        _held = held;
        if (publish.Count == 0)
            return;
        foreach (var p in publish)
            Pending.Remove(p);
        var added = new List<PageKey>();
        foreach (DynamicHeightLayer d in Dynamics)
            added.AddRange(d.Publish(publish.Where(p => p.Layer == d.Name).Select(p => p.Key)));
        if (added.Count == 0)
            return;
        _published += added.Count;
        HeightRuntime.PagesChanged(added);
        FlushTerrainTiles(others, added);
        if (VtRuntime.Nadir is { Face: >= 0 } nadir)
        {
            Vec3d below = CubeMap.FaceUvToDirection(nadir.Face, nadir.U, nadir.V);
            ClutterRuntime.GroundMoved(added.Min(k => Footprint(k) is var (centre, extent) ? Math.Max(0, Vec3d.AngleBetween(centre, below) - extent) * radius : 0));
        }
    }

    private static bool Near(PageKey key, List<Vec3d> guards, double guard)
    {
        if (guards.Count == 0)
            return false;
        var (centre, extent) = Footprint(key);
        foreach (Vec3d g in guards)
        {
            if (Vec3d.AngleBetween(centre, g) <= extent + guard)
                return true;
        }
        return false;
    }

    // ---- saves ----

    /// <summary>Ground directions of the craft at rest or low whose ground a page of a layer of this priority can change.</summary>
    private static List<Vec3d> Guards(HeightField field, Celestial body, int priority)
    {
        var guards = new List<Vec3d>();
        foreach (Vehicle vehicle in Universe.CurrentSystem!.All.OfType<Vehicle>())
        {
            if (!HeightRuntime.TryGroundDirection(vehicle, body, out double3 p) || !IsAtRestOrLow(vehicle))
                continue;
            var dir = new Vec3d(p.X, p.Y, p.Z).Normalized();
            if (!field.ShieldedAbove(dir, priority, ShieldProbeM))
                guards.Add(dir);
        }
        return guards;
    }

    /// <summary>The published pages round the craft at rest or low: the ground a save made now stands on.</summary>
    public static IReadOnlyList<(string Layer, PageKey Key)> GroundUnderCraft(HeightField field, Celestial body)
    {
        List<Vec3d> guards = Guards(field, body, Dynamics.Max(d => d.Priority));
        double guard = _config.OnDemandHeightsGuardM / body.MeanRadius;
        return Dynamics.SelectMany(d => d.PublishedKeys().Select(k => (d.Name, Key: PageKey.FromValue(k))))
            .Where(p => Near(p.Key, guards, guard)).ToList();
    }

    /// <summary>
    /// Main thread, right after a save's craft were made and before their first step: round its craft at rest or low
    /// exactly the pages of its note are published, so they stand on the ground they were saved on. Pages elsewhere stay.
    /// </summary>
    public static string RestoreGround(HeightField field, Celestial body, IReadOnlyList<(string Layer, PageKey Key)> saved)
    {
        if (_scheduler == null && !_failed)
        {
            if (_tiles != null)
                ((IAsyncResult)_tiles).AsyncWaitHandle.WaitOne(5000); // under the loading screen, and done long before
            TryAttach(body);
        }
        double guard = _config.OnDemandHeightsGuardM / body.MeanRadius;
        var changed = new List<PageKey>();
        int missing = 0, kept = 0, crafts = 0;
        // From the top: a craft that stands on a higher layer's full ground again keeps it whatever lies below, so that stays.
        foreach (DynamicHeightLayer d in Dynamics.OrderByDescending(d => d.Priority))
        {
            List<Vec3d> guards = Guards(field, body, d.Priority);
            crafts = Math.Max(crafts, guards.Count);
            var want = new HashSet<ulong>();
            foreach (var (layer, key) in saved)
            {
                if (layer != d.Name || !Near(key, guards, guard))
                    continue;
                if (d.IsPublished(key) || d.Loader(key) != null)
                    want.Add(key.Value);
                else
                    missing++;
            }
            kept += want.Count;
            List<PageKey> remove = d.PublishedKeys().Where(k => !want.Contains(k)).Select(PageKey.FromValue).Where(k => Near(k, guards, guard)).ToList();
            // Older saves may stand on stock ground. What came with the mod comes back once the craft has gone.
            foreach (PageKey key in remove)
                if (d == _relief || _bundle?.Holds(d.Name, key) == true)
                    Pending.Add((d.Name, key));
            changed.AddRange(d.Replace(remove, want.Select(PageKey.FromValue)));
        }
        if (changed.Count > 0)
        {
            HeightRuntime.PagesChanged(changed);
            _updateState ??= AccessTools.DeclaredField(typeof(Vehicle), "_threadWorkerUpdateState");
            foreach (Vehicle vehicle in Universe.CurrentSystem!.All.OfType<Vehicle>())
                ((_updateState?.GetValue(vehicle) as VehicleUpdateState)?.Bubble)?.TerrainGrid.Invalidate();
        }
        return $"{crafts} craft at rest or low outside the hand-baked ground, {kept} real pages under them, {changed.Count} pages changed"
            + (missing > 0 ? $"; {missing} pages of the save are no longer in the cache, so its craft may stand wrong" : "");
    }

    private static bool IsAtRestOrLow(Vehicle vehicle)
    {
        switch (vehicle.Situation)
        {
            case Situation.Landed:
            case Situation.Rolling:
            case Situation.Floating:
            case Situation.Sailing:
            case Situation.Dragging:
            case Situation.Bottomed:
                return true;
        }
        double radar = vehicle.GetRadarAltitude();
        return !double.IsFinite(radar) || radar < _config.OnDemandHeightsGuardAltitudeM;
    }

    /// <summary>The page's centre direction and the largest angle from it to a payload corner.</summary>
    internal static (Vec3d Centre, double Extent) Footprint(PageKey key)
    {
        double n = key.PagesPerEdge;
        var centre = CubeMap.FaceUvToDirection(key.Face, (key.X + 0.5) / n, (key.Y + 0.5) / n);
        double extent = 0;
        for (int c = 0; c < 4; c++)
        {
            var corner = CubeMap.FaceUvToDirection(key.Face, (key.X + (c & 1)) / n, (key.Y + (c >> 1)) / n);
            extent = Math.Max(extent, Vec3d.AngleBetween(centre, corner));
        }
        return (centre, extent);
    }

    /// <summary>Craft that are not guarded (flying above the guard altitude) re-sample their physics terrain under new pages.</summary>
    private static void FlushTerrainTiles(List<(Vehicle Vehicle, Vec3d Dir)> vehicles, IReadOnlyList<PageKey> added)
    {
        if (vehicles.Count == 0)
            return;
        _updateState ??= AccessTools.DeclaredField(typeof(Vehicle), "_threadWorkerUpdateState");
        if (_updateState == null)
            return;
        var footprints = added.Select(Footprint).ToList();
        foreach (var (vehicle, dir) in vehicles)
        {
            if (!footprints.Any(f => Vec3d.AngleBetween(f.Centre, dir) <= f.Extent + 0.01))
                continue;
            ((_updateState.GetValue(vehicle) as VehicleUpdateState)?.Bubble)?.TerrainGrid.Invalidate();
        }
    }
}

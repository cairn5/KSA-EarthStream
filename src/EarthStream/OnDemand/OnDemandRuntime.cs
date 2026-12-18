using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Net;
using EarthStream.Bake.Schedule;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;
using EarthStream.Prediction;
using EarthStream.Streaming;

namespace EarthStream.OnDemand;

/// <summary>
/// The on-demand tier in the game (design 10 §3, §5, §6): the cache root, the bake scheduler and one
/// <see cref="OnDemandPageSource"/> per layer, registered into the albedo stack when the layers open.
/// </summary>
/// <remarks>
/// <para><b>Threads.</b> <see cref="Start"/> runs on the layer-opening worker (it scans the page cache). Everything the
/// window and the frame prefix call (<see cref="Pump"/>, the delete buttons, the offline toggle) runs on the main thread;
/// deletes do their disk work on a pool task and hand a flush back to the main thread.</para>
/// <para><b>Fail-soft.</b> Any exception from the on-demand path calls <see cref="Fail"/>: one log line, the sources stop
/// answering (no pages), the residency is flushed so everything reloads from the local and stock imagery, and the tier
/// stays off for the session. It never trips EarthStream's global <see cref="FailSoft"/>.</para>
/// </remarks>
internal static class OnDemandRuntime
{
    /// <summary>Local pack layers that an on-demand layer replaces (<c>onDemandReplacesLocal</c>), by the replacing layer.</summary>
    private static readonly Dictionary<string, string> Replaced = new(StringComparer.OrdinalIgnoreCase)
    {
        // gulf_landsat202507 stays: it sits under Sentinel-2 (priority 10 < 50) and only shows where Sentinel-2 fades
        // out at sea, where its depth-darkened sea-bed fill (research 04, 14 Dec sea colour fix) is what should show.
        // Replacing it brought back the sand-coloured sea from 300 m to 15 km (in game 15 Dec 01:56).
        ["starbase_noaa2022"] = "ondemand_aerial",
        ["starbase_naip2024"] = "ondemand_aerial",
    };

    private const string AerialTypeName = "EarthStream.Bake.Layers.AerialLayer";

    private static readonly object Gate = new();
    private static EarthStreamConfig _config = new();
    private static OnDemandCache? _cache;
    private static BakeScheduler? _scheduler;
    private static OnDemandPageSource[] _sources = [];
    private static volatile bool _active;
    private static volatile bool _failed;
    private static volatile bool _flushRequested;
    private static volatile string? _deleting;
    private static PrefetchSet? _lastLookahead;
    private static readonly List<PageReady> Ready = new();
    private static readonly List<(PageKey Key, PagePriority Priority)> Waiting = new();
    private static int _pumpFrame;

    /// <summary>Frames between camera-wants updates to the scheduler (each walks the residency's deferred pages).</summary>
    private const int CameraWantsEveryFrames = 6;

    public static string Status { get; private set; } = "off";

    /// <summary>Warnings about the cache for the window (also logged): too little room on its drive, kept pages over the limit.</summary>
    public static IEnumerable<string> CacheWarnings => new[] { _spaceWarning, _keptWarning }.OfType<string>();
    private static volatile string? _spaceWarning, _keptWarning;

    /// <summary>True while the tier serves pages (started, not failed).</summary>
    public static bool Active => _active;

    public static OnDemandCache? Cache => _cache;

    /// <summary>Where the player's cache sizes are kept (next to the cache lock), for a config.</summary>
    public static string UserSettingsPath(EarthStreamConfig config) => Path.Combine(config.CacheRootPath, UserCacheSettings.FileName);

    /// <summary>mod.toml's config with the player's saved cache sizes laid over it.</summary>
    public static EarthStreamConfig WithUserSettings(EarthStreamConfig config)
    {
        UserCacheSettings user = UserCacheSettings.Load(UserSettingsPath(config));
        return config with
        {
            CacheMaxGB = user.CacheMaxGB ?? config.CacheMaxGB,
            BlockCacheMaxGB = user.BlockCacheMaxGB ?? config.BlockCacheMaxGB,
        };
    }

    /// <summary>
    /// The player's new cache sizes: the page cap applies now (the cache evicts down to it), the block cap when the game
    /// next starts. Saved to the user settings file; false if it could not be saved (the page cap still applies this session).
    /// </summary>
    public static bool SetCacheLimits(double pageGB, double blockGB)
    {
        pageGB = UserCacheSettings.ClampPage(pageGB);
        blockGB = UserCacheSettings.ClampBlock(blockGB);
        EarthStreamConfig config = _config;
        try
        {
            if (_cache is { } cache)
            {
                cache.Pages.SetCapBytes((long)(pageGB * 1024 * 1024 * 1024));
                CheckSpace(cache.Root, cache.Pages.TotalBytes, cache.Pages.CapBytes);
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Cache size: could not apply {pageGB:0.#} GB now: {ex.Message}");
        }
        return new UserCacheSettings(pageGB, blockGB).TrySave(UserSettingsPath(config));
    }

    /// <summary>The settings the tier started with (null before <see cref="Start"/>).</summary>
    public static EarthStreamConfig? Config => _config;
    public static BakeScheduler? Scheduler => _scheduler;
    public static IReadOnlyList<OnDemandPageSource> Sources => _sources;

    /// <summary>The last delete's outcome, for the window.</summary>
    public static string? LastDelete { get; private set; }

    /// <summary>Which delete is running (a group name or "all"), or null.</summary>
    public static string? Deleting => _deleting;

    /// <summary>Ready events applied to the residency this session.</summary>
    public static long ReadyEvents { get; private set; }

    /// <summary>True once the imagery installed with <c>onDemand = true</c>: the on-demand window is shown.</summary>
    public static bool Wanted { get; private set; }

    /// <summary>At install (main thread): remembers the settings; nothing is opened until the layers open.</summary>
    public static void Configure(EarthStreamConfig config)
    {
        _config = config;
        Wanted = config.OnDemand;
        Status = config.OnDemand ? "waiting for the imagery to start (camera near the body)" : "off (onDemand = false)";
    }

    // ---- start ----

    /// <summary>
    /// Opens the cache root and starts the scheduler, once (later calls do nothing). Off-main-thread: the page cache
    /// is scanned here. Never throws; a failure leaves the tier off with one log line. A locked root is waited for
    /// (<see cref="LockWait"/>): a game started right after another was closed finds that one still closing.
    /// </summary>
    public static void Start(EarthStreamConfig config)
    {
        var waited = Stopwatch.StartNew();
        bool told = false;
        while (TryStart(config) is { } locked)
        {
            if (_shut) return;
            if (waited.Elapsed >= LockWait)
            {
                Status = $"off: the cache folder {locked.Root} is in use by another game or the prefetch tool (one at a time per cache folder)";
                Log.Warning($"On-demand imagery is off this session: {locked.Message}");
                return;
            }
            Status = "waiting for another game to let go of the cache folder";
            if (!told) Log.Info($"On-demand: {Status}, {LockWait.TotalSeconds:0} s at most.");
            told = true;
            Thread.Sleep(500);
        }
        if (told && _active) Log.Info($"On-demand: the cache folder came free after {waited.Elapsed.TotalSeconds:0.0} s.");
    }

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Warns (window and log, once per change) when the cache's drive has less room than the cache may still grow by:
    /// free space plus what the pages already take, under the page limit.
    /// </summary>
    private static void CheckSpace(string root, long usedBytes, long capBytes)
    {
        string? warning = null;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            long free = drive.AvailableFreeSpace;
            if (free + usedBytes < capBytes)
                warning = string.Create(CultureInfo.InvariantCulture,
                    $"Cache: drive {drive.Name} has {free / 1073741824.0:0.#} GB free, less than the cache limit of {capBytes / 1073741824.0:0.#} GB needs (the cache takes {usedBytes / 1073741824.0:0.#} GB). ")
                    + "Free some space, lower the limit below, or set cacheRoot to another drive.";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // A network share or something DriveInfo cannot read: no warning.
        }
        if (warning != null && warning != _spaceWarning)
            Log.Warning("On-demand: " + warning);
        _spaceWarning = warning;
    }
    private static volatile bool _shut;

    /// <summary>One try; the exception if the cache root is locked, else null (started, off or failed: see <see cref="Status"/>).</summary>
    private static CacheLockedException? TryStart(EarthStreamConfig config)
    {
        lock (Gate)
        {
            if (_scheduler != null || _failed || _shut) return null;
            _config = config;
            if (!config.OnDemand)
            {
                Status = "off (onDemand = false)";
                return null;
            }
            OnDemandCache? cache = null;
            try
            {
                WaterRule.DefaultStock = OpenStockSea(config);
                var layers = CreateLayers(config);
                // The vegetation layer bakes on its own scheduler (Clutter.VegetationRuntime) but its pages live in this
                // cache, registered so its group can be deleted with the others.
                var cacheLayers = layers.Select(l => new CacheLayer(l.Name, l.CacheGroup, l.CodeVersion)).ToList();
                if (Clutter.VegetationRuntime.Wanted(config))
                    cacheLayers.Add(Clutter.VegetationRuntime.CacheLayer);
                if (Night.NightRuntime.Wanted(config))
                    cacheLayers.AddRange(Night.NightRuntime.CacheLayers);
                cache = OnDemandCache.Open(new OnDemandCacheOptions
                {
                    Root = config.CacheRootPath,
                    OtherLayers = Bake.Heights.Glo30Layer.CacheLayers,
                    PageCapBytes = (long)(config.CacheMaxGB * 1024 * 1024 * 1024),
                    BlockCapBytesPerGroup = (long)(config.BlockCacheMaxGB * 1024 * 1024 * 1024),
                    FetchConcurrency = config.FetchConcurrency,
                    Offline = config.FetchOffline,
                    KeepLevels = config.CacheKeepLevels,
                    Warn = m =>
                    {
                        _keptWarning = "Cache: " + m + ".";
                        Log.Warning("On-demand cache: " + m + ".");
                    },
                }, cacheLayers);
                var scheduler = new BakeScheduler(layers, cache.Pages, cache.OpenSource, new BakeSchedulerOptions
                {
                    Workers = config.BakeThreads,
                    Log = m => Log.Warning("On-demand: " + m),
                });
                _cache = cache;
                _scheduler = scheduler;
                _sources = layers.Select(l => new OnDemandPageSource(l, cache.Pages, scheduler, () => _active, Fail)).ToArray();
                _active = true;
                Status = config.FetchOffline ? "on (offline: cached pages only)" : "on";
                Log.Info(string.Create(CultureInfo.InvariantCulture,
                    $"On-demand imagery: {string.Join(", ", layers.Select(l => $"{l.Name} L{l.MinLevel}..L{l.MaxLevel} priority {l.Priority}"))}; "
                    + $"cache {cache.Root} ({cache.Pages.TotalBytes / 1048576.0:F0} MB of {config.CacheMaxGB:0.#} GB, "
                    + $"{cache.Pages.KeptBytes / 1048576.0:F0} MB of it kept for good: {string.Join(", ", config.CacheKeepLevels.Select(k => $"{k.Key} to L{k.Value}"))}), "
                    + $"{config.BakeThreads} bake threads, {config.FetchConcurrency} fetches per group{(config.FetchOffline ? ", offline" : "")}."));
                CheckSpace(cache.Root, cache.Pages.TotalBytes, cache.Pages.CapBytes);
            }
            catch (CacheLockedException ex)
            {
                cache?.Dispose();
                return ex;
            }
            catch (CacheFolderException ex)
            {
                cache?.Dispose();
                _failed = true;
                Status = $"off: the cache folder {ex.Root} cannot be made or written ({ex.InnerException?.Message}). "
                         + "Set cacheRoot in mod.local.toml (or mod.toml) to a writable folder.";
                Log.Warning($"On-demand imagery is off this session: {ex.Message}");
            }
            catch (Exception ex)
            {
                cache?.Dispose();
                _failed = true;
                Status = $"off (failed to start: {ex.GetType().Name})";
                Log.Error($"On-demand imagery could not start and is off this session; local and stock imagery stay: {ex}");
            }
            return null;
        }
    }

    /// <summary>
    /// The game's own height map for the water rule (<c>onDemandStockSea</c>, review step2-gap-water), opened once per
    /// process and kept (a read-only memory map); null when off or unreadable, which is the old rule.
    /// </summary>
    private static IStockLand? OpenStockSea(EarthStreamConfig config)
    {
        if (!config.OnDemandStockSea)
        {
            Log.Info("On-demand: onDemandStockSea = false: open water fades to stock everywhere (water rule version 1).");
            return null;
        }
        if (_stockSea != null) return _stockSea;
        // The game folder: KSA.dll's (the launcher may host the game, so not necessarily the process's own folder).
        string gameDir = Path.GetDirectoryName(typeof(KSA.Rendering.Water.Rendering.OceanRenderer).Assembly.Location) ?? AppContext.BaseDirectory;
        string path = Path.Combine(gameDir, StockSea.RelativePath);
        if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, StockSea.RelativePath);
        _stockSea = StockSea.TryOpen(path, out string? error);
        if (_stockSea == null)
            Log.Warning($"On-demand: the stock height map could not be read ({error}); open water fades to stock everywhere (water rule version 1).");
        else
            Log.Info($"On-demand: water rule version {WaterRule.StockVersion} with the stock height map {path}.");
        return _stockSea;
    }

    private static StockSea? _stockSea;

    /// <summary>The imagery layers, and the roads over them when <c>onDemandRoads</c>.</summary>
    private static List<IOnDemandLayer> CreateLayers(EarthStreamConfig config)
    {
        var layers = CreateImageryLayers(config);
        if (config.OnDemandRoads)
        {
            string? aerial = layers.Any(l => l.Name == AerialLayer.LayerName) ? AerialLayer.LayerName : null;
            layers.Add(new RoadLayer(layers[0].Name, aerial, config.MapRoot.Length == 0 ? null : config.MapRoot));
        }
        return layers;
    }

    /// <summary>Sentinel-2 always; the aerial layer when <c>onDemandAerials</c> and this build has it (found by name).</summary>
    private static List<IOnDemandLayer> CreateImageryLayers(EarthStreamConfig config)
    {
        // s2Source (section 10.9): WorldCover 2021 (default, cache layer ondemand_s2) or Earth Index V7 (ondemand_s2ei).
        var s2 = new Sentinel2Layer(config.S2Source == Sentinel2Source.EarthIndex ? S2Source.EarthIndex : S2Source.WorldCover);
        if (config.S2Source != Sentinel2Source.WorldCover)
            Log.Info($"On-demand: s2Source = {config.S2Source}: Sentinel-2 10 m from Earth Index V7 at L9..L12 (cache layer {s2.Name}).");
        var layers = new List<IOnDemandLayer> { s2 };
        if (!config.OnDemandAerials)
        {
            Log.Info("On-demand: onDemandAerials = false, no aerial layer.");
            return layers;
        }
        Type? aerial = typeof(Sentinel2Layer).Assembly.GetType(AerialTypeName);
        if (aerial == null || !typeof(IOnDemandLayer).IsAssignableFrom(aerial) || aerial.IsAbstract)
        {
            Log.Info($"On-demand: this build has no {AerialTypeName}; aerials stay off (Sentinel-2 only).");
            return layers;
        }
        try
        {
            // A constructor with no parameters, or whose parameters are all optional.
            ConstructorInfo? ctor = aerial.GetConstructors().OrderBy(c => c.GetParameters().Length)
                .FirstOrDefault(c => c.GetParameters().All(p => p.IsOptional));
            if (ctor == null)
            {
                Log.Warning($"On-demand: {AerialTypeName} has no constructor without required arguments; aerials stay off.");
                return layers;
            }
            // The aerials are matched to the Sentinel-2 layer below them (belowLayer), whichever 10 m source it uses.
            object?[] args = ctor.GetParameters()
                .Select(p => p.Name == "belowLayer" && p.ParameterType == typeof(string) ? s2.Name : p.HasDefaultValue ? p.DefaultValue : null).ToArray();
            layers.Add((IOnDemandLayer)ctor.Invoke(args));
        }
        catch (Exception ex)
        {
            Log.Warning($"On-demand: creating {AerialTypeName} failed, aerials stay off: {(ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message}");
        }
        return layers;
    }

    // ---- registration ----

    /// <summary>The on-demand layers as extra albedo layers for the stack (empty when the tier is off).</summary>
    public static IReadOnlyList<ExtraAlbedoLayer> AlbedoLayers() => !_active ? []
        : _sources.Select(s => new ExtraAlbedoLayer(s.Layer.Name, s, s.Layer.Priority, s.Layer.MinLevel, s.Layer.MaxLevel)).ToArray();

    /// <summary>True if <c>onDemandReplacesLocal</c> leaves this local pack layer out (its on-demand replacement is running).</summary>
    public static bool Replaces(string packLayer) =>
        _active && _config.OnDemandReplacesLocal && Replaced.TryGetValue(packLayer, out string? by) && _sources.Any(s => s.Layer.Name == by);

    // ---- per frame (main thread) ----

    private const int MaxReadyPerFrame = 16;
    private const double CorridorEverySeconds = 4, CoarseFirstAboveM = 30_000;
    private static long _corridorAt;
    private static bool _corridorOn;
    private static long _coverageAt;

    /// <summary>For test flights: the level drawn at rings of distance from the craft's ground point, mean and worst of 12 directions.</summary>
    private static string CoverageLine(StreamingEngine engine, CraftMotion craft)
    {
        Vec3d up = craft.Position.Normalized(), x = Vec3d.Cross(up, craft.Velocity).Normalized(), y = Vec3d.Cross(x, up);
        var rings = new List<string>();
        foreach (double km in new[] { 0.0, 50, 150, 300, 600, 1000 })
        {
            double a = km * 1000 / craft.BodyRadius, sum = 0;
            int worst = 99, stock = 0, n = km == 0 ? 1 : 12;
            for (int i = 0; i < n; i++)
            {
                var (s, c) = Math.SinCos(2 * Math.PI * i / n);
                Vec3d dir = up * Math.Cos(a) + (x * s + y * c) * Math.Sin(a);
                int level = 12;
                while (level >= 5 && !engine.Residency.Pool.IsResident(PageKey.FromDirection(dir, level))) level--;
                if (level < 5) stock++;
                sum += level;
                worst = Math.Min(worst, level);
            }
            rings.Add(string.Create(CultureInfo.InvariantCulture, $"{km:0} km L{sum / n:0.0} (worst {worst}, stock {stock}/{n})"));
        }
        BakeScheduler? scheduler = _scheduler;
        string bakes = scheduler == null ? "" : string.Join(" ", scheduler.Layers.Take(1).Select(l => scheduler.CountersFor(l.Name)).Select(b => $"; S2 made {b.Baked}, none {b.NoData}, waiting {b.Queued}, running {b.InFlight}, dropped {b.Dropped}"));
        return string.Create(CultureInfo.InvariantCulture, $"height {craft.Altitude / 1000:0.0} km, {string.Join(", ", rings)}{bakes}");
    }

    /// <summary>
    /// Main thread, every frame the engine runs: ready events to the residency (each brings its deferred page and
    /// descendants back), a pending flush (after a delete or a failure), every few frames the pages the camera waits on
    /// to the camera lane (<see cref="BakeScheduler.SetCameraWants"/>), and the predictor's newest plan to the
    /// look-ahead lane.
    /// </summary>
    public static void Pump(StreamingEngine engine, CoverageFillSource source, in PrefetchInput prefetch)
    {
        if (_flushRequested)
        {
            _flushRequested = false;
            source.ClearCache();
            engine.Residency.Flush();
            Log.Info("On-demand: imagery residency flushed; pages reload from the cache or bake again.");
        }
        BakeScheduler? scheduler = _scheduler;
        if (scheduler == null || !_active) return;
        try
        {
            Ready.Clear();
            scheduler.DrainReady(Ready, MaxReadyPerFrame); // each one scans the deferred pages
            foreach (PageReady r in Ready) engine.Residency.NotifyReady(r.Key);
            ReadyEvents += Ready.Count;

            // The camera lane follows the view: what the residency waits on now, in its order; the rest is dropped.
            if (++_pumpFrame >= CameraWantsEveryFrames)
            {
                _pumpFrame = 0;
                Waiting.Clear();
                engine.Residency.CollectWaitingOnBakes(Waiting);
                var nadir = Gpu.VtRuntime.Nadir; // last frame's; the chain under the camera bakes first
                scheduler.PostCameraWants(Waiting, nadir.Face >= 0 ? (nadir.Face, nadir.U, nadir.V) : null);
            }

            // From orbit or a fast entry: the ground along the path as well, planned afresh every few seconds.
            CraftMotion? craft = _config.OrbitCorridor && PredictorRuntime.Craft is { } c && c.Altitude > OrbitCorridor.MinAltitudeM
                && c.Velocity.LengthSquared > OrbitCorridor.MinSpeed * OrbitCorridor.MinSpeed ? c : null;
            bool due = craft != null ? Stopwatch.GetElapsedTime(_corridorAt).TotalSeconds > CorridorEverySeconds : _corridorOn;
            if (PredictorRuntime.Craft is { Altitude: > 5_000 } seen && _config.PredictTelemetry && Stopwatch.GetElapsedTime(_coverageAt).TotalSeconds > 5)
            {
                _coverageAt = Stopwatch.GetTimestamp();
                Log.Info("Corridor: " + CoverageLine(engine, seen));
            }
            scheduler.CoarseFirst = craft is { Altitude: > CoarseFirstAboveM } ? 7 : -1;
            if (due)
            {
                _corridorAt = Stopwatch.GetTimestamp();
                _corridorOn = craft != null;
                PrefetchSet? impact = _lastLookahead = prefetch.Set;
                var (nowSim, warp) = (prefetch.NowSim, Math.Max(prefetch.SimSpeed, 1e-3));
                scheduler.PostLookahead(() =>
                {
                    var all = craft is { } m ? OrbitCorridor.Plan(m, OrbitCorridor.Bands(m.Altitude, m.BodyRadius, m.SimSpeed)) : [];
                    if (impact != null)
                        foreach (PrefetchEntry e in impact.Entries) all.Add((e.Key, Math.Max(0, (e.NeedTime - nowSim) / warp)));
                    return all;
                });
            }
            else if (craft != null)
            {
                // The next plan takes the predictor's newest set along.
            }
            else if (prefetch.Set is { } set && !ReferenceEquals(set, _lastLookahead))
            {
                _lastLookahead = set;
                var pages = new List<(PageKey, double)>(set.Count);
                double speed = Math.Max(prefetch.SimSpeed, 1e-3);
                foreach (PrefetchEntry e in set.Entries)
                    pages.Add((e.Key, Math.Max(0, (e.NeedTime - prefetch.NowSim) / speed)));
                scheduler.PostLookahead(pages);
            }
            else if (prefetch.Set == null && _lastLookahead != null)
            {
                _lastLookahead = null;
                scheduler.PostLookahead([]);
            }
        }
        catch (Exception ex)
        {
            Fail("pumping ready events", ex);
        }
    }

    // ---- fail-soft ----

    /// <summary>Switches the tier off for the session: one log line, no more pages from it, a flush so everything reloads.</summary>
    public static void Fail(string where, Exception ex)
    {
        lock (Gate)
        {
            if (_failed) return;
            _failed = true;
            _active = false;
            _flushRequested = true;
            Status = $"off after an error ({where}: {ex.GetType().Name})";
        }
        Clutter.VegetationRuntime.Shutdown("the on-demand tier failed");
        Night.NightRuntime.RequestStop("the on-demand tier failed");
        try
        {
            Log.Error($"On-demand imagery failed ({where}) and is off for this session; local and stock imagery stay: {ex}");
        }
        catch
        {
            // logging must not throw from an IO thread
        }
        // Stop the bake threads off the calling thread (it may be an IO worker or a bake worker).
        Task.Run(() =>
        {
            try { _scheduler?.Dispose(); }
            catch { /* already off */ }
        });
    }

    // ---- window actions (main thread) ----

    public static bool Offline
    {
        get => _cache?.Offline ?? _config.FetchOffline;
        set
        {
            if (_cache == null) return;
            _cache.Offline = value;
            Status = value ? "on (offline: cached pages only)" : "on";
            Log.Info($"On-demand: fetching {(value ? "off (offline)" : "on")}.");
        }
    }

    /// <summary>
    /// Deletes a cache group ("worldcover", "aerials", "vegetation") or everything (null): cancels and holds that group's bakes, deletes
    /// its pages and fetched blocks on a pool task, lets it bake again, then flushes the imagery residency on the next
    /// frame so the affected pages reload (and bake again). False if a delete is already running or the tier is off.
    /// </summary>
    public static bool RequestDelete(string? group)
    {
        OnDemandCache? cache = _cache;
        BakeScheduler? scheduler = _scheduler;
        if (cache == null || scheduler == null || !_active) return false;
        string label = group ?? "all";
        lock (Gate)
        {
            if (_deleting != null) return false;
            _deleting = label;
        }
        string[] groups = group == null ? cache.Groups.ToArray() : [group];
        Log.Info($"On-demand: deleting cache {label} ...");
        Task.Run(() =>
        {
            long freed = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // The vegetation layer's own scheduler holds bakes of its group too.
            BakeScheduler[] schedulers = [.. new[] { scheduler, Clutter.VegetationRuntime.Scheduler }.OfType<BakeScheduler>(), .. Night.NightRuntime.Schedulers];
            try
            {
                foreach (BakeScheduler s in schedulers)
                    foreach (string g in groups) s.PauseGroup(g);
                foreach (BakeScheduler s in schedulers)
                    foreach (string g in groups)
                        if (!s.WaitGroupIdle(g, TimeSpan.FromSeconds(30)))
                            Log.Warning($"On-demand: bakes of {g} did not stop within 30 s; deleting anyway.");
                freed = group == null ? cache.DeleteAll() : cache.DeleteGroup(group);
                freed += Night.NightRuntime.OnCacheDeleted(all: group == null);
                LastDelete = string.Create(CultureInfo.InvariantCulture, $"deleted {label}: {freed / 1048576.0:F1} MB in {sw.Elapsed.TotalSeconds:F1} s");
                Log.Info("On-demand: " + LastDelete + ".");
            }
            catch (Exception ex)
            {
                LastDelete = $"delete {label} failed: {ex.Message}";
                Log.Warning($"On-demand: deleting cache {label} failed (some files may remain): {ex}");
            }
            finally
            {
                foreach (BakeScheduler s in schedulers)
                    foreach (string g in groups)
                    {
                        try { s.ResumeGroup(g); }
                        catch { /* disposed after a failure */ }
                    }
                Clutter.VegetationRuntime.OnCacheDeleted();
                _flushRequested = true;
                _deleting = null;
            }
        });
        return true;
    }

    // ---- driver hook (main thread, called by reflection from EarthStream.Driver) ----

    /// <summary>
    /// Scenario driver commands: "status" (one line of counters), "idle" ("true" when nothing is waiting or baking, vegetation included, and
    /// no delete is running), "delete:worldcover", "delete:aerials", "delete:vegetation", "delete:all" (the window buttons' path; returns
    /// "started" or why not), "offline:true|false", "probe:begin" and "probe:end" (EarthStream's main-thread time per frame in between, as JSON). Never throws.
    /// </summary>
    public static string DriverCommand(string command)
    {
        try
        {
            string c = command.Trim();
            if (c.Equals("status", StringComparison.OrdinalIgnoreCase)) return StatusLine();
            if (c.Equals("idle", StringComparison.OrdinalIgnoreCase))
                return (_scheduler == null || !_active || (_scheduler.IsIdle && (Clutter.VegetationRuntime.Scheduler?.IsIdle ?? true) && Buildings.CityRuntime.Idle && Night.NightRuntime.Idle && Heights.OnDemandHeights.Idle && _deleting == null && !_flushRequested)) ? "true" : "false";
            if (c.StartsWith("delete:", StringComparison.OrdinalIgnoreCase))
            {
                string g = c["delete:".Length..].Trim();
                bool all = g.Equals("all", StringComparison.OrdinalIgnoreCase);
                return RequestDelete(all ? null : g) ? "started" : $"not started (tier {(_active ? "busy" : "off")}, deleting {_deleting ?? "nothing"})";
            }
            if (c.StartsWith("offline:", StringComparison.OrdinalIgnoreCase))
            {
                Offline = bool.Parse(c["offline:".Length..].Trim());
                return "ok";
            }
            if (c.Equals("probe:begin", StringComparison.OrdinalIgnoreCase))
            {
                FrameProbe.BeginCapture();
                return "ok";
            }
            if (c.Equals("probe:end", StringComparison.OrdinalIgnoreCase)) return FrameProbe.EndCapture();
            if (c.StartsWith("arenatest:", StringComparison.OrdinalIgnoreCase)) return Buildings.MeshArenaTest.Command(c["arenatest:".Length..].Trim());
            return $"unknown command '{command}'";
        }
        catch (Exception ex)
        {
            return $"error: {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>One line with every layer's counters (the window's numbers), for logs.</summary>
    public static string StatusLine()
    {
        if (_cache is not { } cache || _scheduler is not { } scheduler) return $"on-demand {Status}";
        var parts = new List<string> { $"on-demand {Status}" };
        foreach (OnDemandPageSource s in _sources)
        {
            IOnDemandLayer l = s.Layer;
            BakeCounters c = scheduler.CountersFor(l.Name);
            PageCacheLayerStats st = cache.Pages.Stats(l.Name);
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"{l.Name}: cached {st.Pages} pages {st.Bytes / 1048576.0:F1} MB nodata {st.NoData}, queued {c.Queued} in flight {c.InFlight} "
                + $"baked {c.Baked} failed {c.Failed} nodata+ {c.NoData} retried {c.Retried}, fetched {cache.BytesFetched(l.CacheGroup) / 1048576.0:F1} MB, "
                + $"hits {s.Hits} deferred {s.Misses}{(LevelsAtNadir(l) is { } lv ? $", {lv}" : "")}"));
        }
        if (Clutter.VegetationRuntime.StatusLine() is { } veg) parts.Add(veg);
        parts.Add($"night lights: {Night.NightRuntime.Status}");
        parts.Add($"ready events {ReadyEvents}");
        if (LastDelete != null) parts.Add(LastDelete);
        return string.Join("; ", parts);
    }

    /// <summary>"cached L.. wants L.." under the camera's nadir for one layer, or null without a camera.</summary>
    public static string? LevelsAtNadir(IOnDemandLayer layer)
    {
        (int finest, int wanted) = Lods(layer);
        if (wanted < 0 && finest < 0) return null;
        return $"cached L{(finest < 0 ? "-" : finest.ToString(CultureInfo.InvariantCulture))} wants L{(wanted < 0 ? "-" : wanted.ToString(CultureInfo.InvariantCulture))}";
    }

    /// <summary>
    /// The finest level of <paramref name="layer"/> cached under the camera's nadir, and the level the camera wants there
    /// clipped to the layer's levels (-1 where none).
    /// </summary>
    public static (int Finest, int Wanted) Lods(IOnDemandLayer layer)
    {
        var nadir = Gpu.VtRuntime.Nadir;
        if (_cache is not { } cache || nadir.Face < 0) return (-1, -1);
        int wanted = Math.Min(Gpu.VtRuntime.NadirWantedLevel, layer.MaxLevel);
        if (wanted < layer.MinLevel) wanted = -1;
        int finest = -1;
        for (int level = layer.MaxLevel; level >= layer.MinLevel; level--)
        {
            PageKey key = PageKey.FromFaceUv(nadir.Face, nadir.U, nadir.V, level);
            if (cache.Pages.Contains(layer.Name, key)) { finest = level; break; }
        }
        return (finest, wanted);
    }

    // ---- shutdown ----

    /// <summary>Stops the bake threads and releases the cache root (StarMap unload, or the imagery stopped for the session).</summary>
    public static void Shutdown()
    {
        OnDemandCache? cache;
        BakeScheduler? scheduler;
        _shut = true;
        lock (Gate)
        {
            _active = false;
            cache = _cache;
            scheduler = _scheduler;
            _cache = null;
            _scheduler = null;
            _sources = [];
            Status = "off (stopped)";
        }
        // All at once, so that they share one wait; they all go before the cache closes.
        scheduler?.BeginStop();
        Clutter.VegetationRuntime.Scheduler?.BeginStop();
        foreach (BakeScheduler s in Night.NightRuntime.Schedulers) s.BeginStop();
        Clutter.VegetationRuntime.Shutdown("the on-demand tier stopped");
        Night.NightRuntime.Shutdown("the on-demand tier stopped");
        try { scheduler?.Dispose(); }
        catch (Exception ex) { Log.Warning($"On-demand: stopping the bake threads failed: {ex.Message}"); }
        try { cache?.Dispose(); }
        catch (Exception ex) { Log.Warning($"On-demand: closing the cache failed: {ex.Message}"); }
    }
}

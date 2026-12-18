using System.Diagnostics;
using System.Globalization;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Clutter;
using EarthStream.Core.Sites;
using EarthStream.Core.Streaming;
using EarthStream.Gpu;
using EarthStream.OnDemand;

namespace EarthStream.Clutter;

/// <summary>
/// The on-demand vegetation tier (design 08 §1, "canopy height map, about 1 m"): keeps the L13 canopy pages of a square
/// window round the camera's nadir baked (<see cref="VegetationLayer"/>, cache group "vegetation"), composes them into
/// one clutter mask and hands it to <see cref="ClutterRuntime"/> as a region under the hand-baked site masks. Stock trees
/// then stand only where the canopy map has trees, everywhere the window reaches.
/// </summary>
/// <remarks>
/// Where a page is still on its way nothing grows, so plants come up once and in their places: the game's own used to stand
/// there first and then jump. Pages that turn out to have no data get the game's plants. The same goes for a page whose ground is
/// still on its way (<see cref="Heights.OnDemandHeights.Settled(PageKey)"/>), unless its plants are up already.
/// Bakes run on this class's own <see cref="BakeScheduler"/> (two workers) over the on-demand cache, as the elevation
/// tier does, so the imagery scheduler's camera and lookahead wants never drop them. A window change that reaches into an
/// ecotype's range regenerates that ecotype, so updates are rationed: the window recentres only when the nadir has moved
/// two pages or changed face, and a new mask is composed when the window's bakes have settled, or after
/// <see cref="MaxWait"/> while they have not, and never more often than <see cref="MinInterval"/>. Main thread only,
/// except the compose, which runs on the bake threads.
/// </remarks>
internal static class VegetationRuntime
{
    /// <summary>Directory priority: under the site masks (NOAA 100, NAIP 90, site windows lifted to 51), above the
    /// regional Landsat mask (10).</summary>
    public const int Priority = 50;

    /// <summary>With biome plants over the site masks too: no spruces there, and the shader reads the photos for what is still green.</summary>
    public const int BiomePriority = 1000;

    public const int Workers = 2;
    private const int RecentreDistance = 2;
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(8);

    private static EarthStreamConfig? _config;
    private static VegetationLayer? _layer;
    private static BakeScheduler? _scheduler;
    /// <summary>Plants measured round the launch sites, laid over the streamed map. Read on the first compose.</summary>
    private static Lazy<IReadOnlyList<ClutterMask>> _sites = new(() => []);
    private static bool _stopped;
    private static volatile bool _replan;                 // set by a cache delete (pool thread)
    private static VegetationWindowPlan? _plan;           // the window being baked
    private static VegetationWindowPlan? _shown;          // the window last handed to the clutter mask
    private static Task<(ClutterMask Mask, HashSet<PageKey> Present, HashSet<PageKey> Bare, VegetationWindowPlan Plan)>? _compose;
    private static HashSet<PageKey> _shownPages = [];      // the pages with data in _shown
    private static HashSet<PageKey> _shownBare = [];       // the pages in _shown that are kept empty, on their way
    private static readonly HashSet<PageKey> NoData = [];
    private static PageKey[] _held = [];                   // pages of the last compose that wait for their ground
    private static bool _first;                           // a window far from the one shown: say at once where nothing is known
    private static byte[]? _pixels;                       // the window's texels, reused (23 MB); owned by the compose, then by the upload
    private static bool _dirty;                           // pages of _plan arrived since the last compose
    private static long _dirtySince;                      // Stopwatch ticks of the first unapplied arrival
    private static long _lastApply;
    private static readonly List<PageReady> Ready = new();

    public static CacheLayer CacheLayer => new(VegetationLayer.LayerName, VegetationLayer.Group, VegetationLayer.Code);

    /// <summary>Its scheduler, for the on-demand delete (paused with the imagery's).</summary>
    public static BakeScheduler? Scheduler => _scheduler;

    public static string Status { get; private set; } = "off";

    /// <summary>The source's attribution line (CC BY 4.0), once the tier has started.</summary>
    public static string? Attribution => _layer?.Attribution;
    public static int PagesPresent { get; private set; }
    public static int Updates { get; private set; }

    /// <summary>On in config, and everything it needs is on too.</summary>
    public static bool Wanted(EarthStreamConfig config) => config.OnDemandVegetation && config.ClutterMask && config.OnDemand;

    /// <summary>Once per frame after the on-demand pump: moves the window, requests its pages, applies new masks.</summary>
    public static void Pump()
    {
        if (_stopped)
            return;
        try
        {
            PumpCore();
        }
        catch (Exception ex)
        {
            Shutdown($"failed ({ex.GetType().Name})");
            Log.Warning($"Vegetation on demand stopped after an error; stock trees stay where its mask is not: {ex}");
        }
    }

    /// <summary>Records the window's GPU work into the frame, before its clutter dispatches. An error stops only this tier.</summary>
    public static void Record(Brutal.VulkanApi.CommandBuffer commandBuffer, int frameIndex)
    {
        try
        {
            ClutterRuntime.RecordFrame(commandBuffer, frameIndex);
        }
        catch (Exception ex)
        {
            Shutdown($"failed ({ex.GetType().Name})");
            Log.WarnOnce("vegetation-record", $"Vegetation on demand stopped after an error while updating its window: {ex}");
        }
    }

    private static void PumpCore()
    {
        if (_scheduler == null && !TryAttach())
            return;
        EarthStreamConfig config = _config!;
        if (_replan)
        {
            _replan = false;
            _plan = null;
        }

        // Arrivals of the window's pages.
        Ready.Clear();
        _scheduler!.DrainReady(Ready);
        foreach (PageReady r in Ready)
        {
            if (!r.HasData) NoData.Add(r.Key);
            if (_plan is { } p && p.Contains(r.Key) && r.HasData && !_dirty)
            {
                _dirty = true;
                _dirtySince = Stopwatch.GetTimestamp();
            }
        }

        // A finished compose: hand it over.
        if (_compose is { IsCompleted: true } done)
        {
            _compose = null;
            if (done.IsCompletedSuccessfully)
            {
                var (mask, present, bare, plan) = done.Result;
                PagesPresent = present.Count;
                if (!present.SetEquals(_shownPages) || !bare.SetEquals(_shownBare) || _shown != plan)
                {
                    ClutterRuntime.SetVegetationMask(mask, Math.Min(ChangeDistance(_shownPages, present), ChangeDistance(_shownBare, bare)));
                    _shown = plan;
                    _shownPages = present;
                    _shownBare = bare;
                    _lastApply = Stopwatch.GetTimestamp();
                    Updates++;
                }
            }
            else
            {
                Log.WarnOnce("vegetation-compose", $"Vegetation on demand: composing the window failed: {done.Exception?.InnerException?.Message}");
            }
        }

        // Where the window should be.
        VtRuntime.NadirPoint nadir = VtRuntime.Nadir;
        double heightKm = VtRuntime.CameraHeightKm;
        bool high = !(heightKm <= config.VegetationMaxAltitudeKm); // NaN = not over the body
        if (nadir.Face < 0 || high)
        {
            if (_plan != null)
                _scheduler.PostCameraWants([]);
            _plan = null;
            Status = nadir.Face < 0 ? "waiting (camera not over Earth)" : string.Create(CultureInfo.InvariantCulture, $"paused above {config.VegetationMaxAltitudeKm:0.#} km");
            return;
        }
        var want = VegetationWindow.Plan(nadir.Face, nadir.U, nadir.V, config.VegetationWindowPages);
        if (_plan is not { } current || current.Distance(want) >= RecentreDistance)
        {
            _plan = want;
            NoData.Clear();
            _first = _shown is not { } last || last.Distance(want) > config.VegetationWindowPages / 2;
            RequestWindow(want, nadir);
            _dirty = true; // compose the new window from what the cache already has
            _dirtySince = Stopwatch.GetTimestamp();
        }

        if (!_dirty && _compose == null && _held.Length > 0 && _statusFrame % 15 == 0 && _held.Any(Heights.OnDemandHeights.Settled))
        {
            _dirty = true;
            _dirtySince = Stopwatch.GetTimestamp();
        }

        // Compose when the window's bakes have settled, or it has waited long enough, rationed.
        if (_dirty && _compose == null && _plan is { } plan2)
        {
            long now = Stopwatch.GetTimestamp();
            bool settled = _scheduler.TryState(VegetationLayer.LayerName, out bool idle, out _) && idle;
            bool waited = Stopwatch.GetElapsedTime(_dirtySince, now) >= MaxWait;
            bool rested = _lastApply == 0 || Stopwatch.GetElapsedTime(_lastApply, now) >= MinInterval;
            if ((_first || (settled || waited) && rested) && ClutterRuntime.Enabled && ClutterRuntime.HasGpu && !ClutterRuntime.VegetationBusy)
            {
                HashSet<PageKey> held = [.. plan2.Keys().Where(k => !_shownPages.Contains(k) && !Heights.OnDemandHeights.Settled(k))];
                _held = [.. held];
                _dirty = _first; // once more when there is something to show
                _dirtySince = now;
                _first = false;
                PageKey[] none = [.. NoData];
                PageCache pages = OnDemandRuntime.Cache!.Pages;
                byte[] pixels = _pixels ??= new byte[VegetationWindow.ByteCount(plan2)];
                _compose = BakeThreads.Shared.Run(() =>
                {
                    var bare = new HashSet<PageKey>();
                    var (mask, present) = VegetationWindow.Compose(pages, plan2, pixels,
                        bare: key => !settled && !none.Contains(key) && bare.Add(key),
                        hold: key => held.Contains(key) && bare.Add(key));
                    foreach (ClutterMask site in _sites.Value)
                        SitePlants.Lay(mask, site, (x, y) => new PageKey(plan2.Face, plan2.Level, x, y) is var key && (present.Contains(key) || none.Contains(key)));
                    return (mask, present, bare, plan2);
                });
            }
        }
        if (++_statusFrame % 30 != 0)
            return;
        if (!_scheduler.TryState(VegetationLayer.LayerName, out _, out BakeCounters c))
            return;
        Status = string.Create(CultureInfo.InvariantCulture,
            $"window {_plan?.Pages}x{_plan?.Pages} L{VegetationLayer.Level} on face {_plan?.Face}, {PagesPresent} page(s) shown, {c.Queued + c.InFlight} baking, "
            + $"{c.Baked} baked, {c.NoData} no data, {c.Failed} failed, {Updates} update(s)");
    }

    private static int _statusFrame;

    /// <summary>The clutter renderer was built anew, without a window: compose it again from the cache.</summary>
    public static void OnClutterRebuilt()
    {
        _shown = null;
        _shownPages = [];
        _shownBare = [];
        _replan = true;
    }

    /// <summary>Metres from the nadir to the nearest page that is in only one of the two sets (a page's content never changes).</summary>
    private static double ChangeDistance(HashSet<PageKey> before, HashSet<PageKey> after)
    {
        VtRuntime.NadirPoint nadir = VtRuntime.Nadir;
        double nearest = double.PositiveInfinity;
        // 0.6: pages shrink towards the cube's corners, and a change must never look farther than it is.
        double page = CubeMap.TexelSizeAtFaceCentre(VegetationLayer.Level, CubeMap.EarthRadiusMeters) * PageLayout.PayloadSize * 0.6;
        int edge = 1 << VegetationLayer.Level;
        foreach (PageKey key in before.Except(after).Concat(after.Except(before)))
        {
            if (key.Face != nadir.Face) continue;
            double dx = Math.Max(0, Math.Abs(key.X + 0.5 - nadir.U * edge) - 0.5), dy = Math.Max(0, Math.Abs(key.Y + 0.5 - nadir.V * edge) - 0.5);
            nearest = Math.Min(nearest, Math.Sqrt(dx * dx + dy * dy) * page);
        }
        return nearest;
    }

    /// <summary>The window's pages, nearest the nadir first (the planner drops the cached ones).</summary>
    private static void RequestWindow(VegetationWindowPlan plan, VtRuntime.NadirPoint nadir)
    {
        int edge = 1 << plan.Level;
        double cx = nadir.U * edge, cy = nadir.V * edge;
        var list = new List<(PageKey Key, PagePriority Priority)>();
        foreach (PageKey key in plan.Keys())
        {
            double d = Math.Max(Math.Abs(key.X + 0.5 - cx), Math.Abs(key.Y + 0.5 - cy));
            list.Add((key, PagePriority.Now(key.Level, (float)(1000.0 / (1.0 + d)))));
        }
        _scheduler!.PostCameraWants(list, (nadir.Face, nadir.U, nadir.V));
    }

    private static bool TryAttach()
    {
        OnDemandCache? cache = OnDemandRuntime.Cache;
        EarthStreamConfig? config = OnDemandRuntime.Config;
        if (cache == null || config == null || !OnDemandRuntime.Active)
            return false;
        if (!Wanted(config) || !ClutterRuntime.Installed)
        {
            _stopped = true;
            Status = !config.OnDemandVegetation ? "off (onDemandVegetation = false)"
                : !config.ClutterMask ? "off (needs clutterMask = true)"
                : "off (the clutter mask hooks are not installed)";
            return false;
        }
        _config = config;
        _layer = new VegetationLayer();
        _sites = new(() => SitePlants.Find(config.SiteRoots, m => Log.Warning("Launch site plants left out: " + m)));
        _scheduler = new BakeScheduler([_layer], cache.Pages, cache.OpenSource,
            new BakeSchedulerOptions { Workers = Workers, Log = m => Log.Warning("Vegetation on demand: " + m) });
        Status = "on";
        Log.Info(string.Create(CultureInfo.InvariantCulture,
            $"Vegetation on demand: {VegetationLayer.LayerName} L{VegetationLayer.Level}, window {config.VegetationWindowPages}x{config.VegetationWindowPages} pages "
            + $"(about {config.VegetationWindowPages * 1.1:0} km), below {config.VegetationMaxAltitudeKm:0.#} km, {Workers} bake threads. {_layer.Attribution}"));
        return true;
    }

    /// <summary>After a cache delete: forget what is shown, so the window recomposes (and re-requests) from the cache.</summary>
    public static void OnCacheDeleted()
    {
        _replan = true; // the next pump re-plans, requests and recomposes
    }

    /// <summary>Stops the bakes (before the cache closes) and removes the window from the clutter mask.</summary>
    public static void Shutdown(string why)
    {
        if (_stopped && _scheduler == null)
            return;
        _stopped = true;
        try
        {
            _scheduler?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Vegetation on demand: stopping the bakes failed: {ex.Message}");
        }
        _scheduler = null;
        _plan = null;
        if (_shown != null)
            ClutterRuntime.RemoveVegetationMask();
        _shown = null;
        _shownPages = [];
        _shownBare = [];
        Status = $"off ({why})";
    }

    /// <summary>One line for the on-demand status, or null when the tier is off by config.</summary>
    public static string? StatusLine() =>
        _scheduler == null && Status.StartsWith("off (onDemandVegetation", StringComparison.Ordinal) ? null
        : _scheduler == null && Status == "off" ? null
        : $"vegetation: {Status}";
}

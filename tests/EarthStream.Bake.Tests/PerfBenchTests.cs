using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Core;
using EarthStream.Core.Packs;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;

namespace EarthStream.Bake.Tests;

/// <summary>
/// ES_LIVE=1: the on-demand tier against a replayed camera on a COLD cache (performance pass, 15 Dec). A camera over a
/// site, either descending (ES_PERF_MODE=descent: 50 km to 1 km over ES_PERF_DESCENT_S seconds, then holding) or
/// arriving at a fixed height (teleport: ES_PERF_ALT_KM, default 2), drives the real page selector, residency manager,
/// page loader, bake scheduler, layers, range fetchers and page cache in a temporary cache root, frame by frame at 60 Hz
/// of wall time. Reports the time until the page under the camera is cached at the level the camera wants, bytes
/// fetched per baked page per level (first read of each exact range, attributed to the bake that made it), pages per
/// second and CPU use. Network is used; ES_PERF_MAX_MB (default 120) and ES_PERF_MAX_S (default 240) cap each run.
/// <list type="bullet">
/// <item>ES_PERF_SITES: comma list of geneva, starbase (default both).</item>
/// <item>ES_BAKE_THREADS (default 2), ES_FETCH (fetch concurrency per group, default 6).</item>
/// <item>ES_PERF_ROOT: cache root to use (kept); with ES_PERF_COLD_PAGES=1 its page cache is emptied first, so the
/// run bakes everything again from fetched blocks already on disk (CPU only, no network).</item>
/// </list>
/// </summary>
public static class PerfBenchTests
{
    private sealed record Site(string Name, double Lat, double Lon, double GroundM);

    private static readonly Site[] Sites =
    [
        new("geneva", 46.25, 6.15, 400),
        new("starbase", LayerLiveTests.OlmLat, LayerLiveTests.OlmLon, 0),
    ];

    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
    private static double EnvD(string name, double fallback) => double.Parse(Env(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

    [Test]
    public static void PerfDescentLive()
    {
        if (Environment.GetEnvironmentVariable("ES_LIVE") != "1") { Console.WriteLine("      ES_LIVE is not 1: skipped"); return; }
        foreach (string name in Env("ES_PERF_SITES", "geneva,starbase").Split(','))
        {
            var site = Sites.First(s => s.Name == name.Trim());
            Run(site);
        }
    }

    /// <summary>
    /// ES_PERF_PREVIEW=&lt;cache root of a kept run&gt;: bakes Sentinel-2 pages round Geneva (land north of the city) at
    /// L10 and L12 OFFLINE from the blocks that run fetched (no network) and writes raw RGBA plus a list under
    /// ES_PERF_PREVIEW_DIR (default D:\KSAData\previews\perf\raw); pages whose blocks are not there are skipped.
    /// </summary>
    [Test]
    public static void PerfPreviewsOffline()
    {
        string? root = Environment.GetEnvironmentVariable("ES_PERF_PREVIEW");
        if (root is not { Length: > 0 }) { Console.WriteLine("      ES_PERF_PREVIEW is not set: skipped"); return; }
        string outDir = Env("ES_PERF_PREVIEW_DIR", @"D:\KSAData\previews\perf\raw");
        Directory.CreateDirectory(outDir);
        var s2 = new Sentinel2Layer();
        using var cache = OnDemandCache.Open(new OnDemandCacheOptions { Root = root, Offline = true }, [new CacheLayer(s2.Name, s2.CacheGroup, s2.BakeVersion)]);
        var ctx = new LayerTestContext(u => cache.OpenSource(s2.CacheGroup, u));
        var site = Sites[0];
        foreach (int level in new[] { 10, 12 })
        {
            var c = LayerLiveTests.PageAt(level, site.Lat, site.Lon);
            const int r = 1;
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    var k = new PageKey(c.Face, level, c.X + dx, c.Y + dy);
                    try
                    {
                        var page = s2.BakeAsync(k, ctx, default).GetAwaiter().GetResult();
                        if (page == null) { Console.WriteLine($"      {k}: no data"); continue; }
                        File.WriteAllBytes(Path.Combine(outDir, $"L{level}_{dx + r}_{dy + r}.rgba"), page.Rgba);
                        Console.WriteLine($"      {k}: written");
                    }
                    catch (SourceUnavailableException e) { Console.WriteLine($"      {k}: not in the cache ({e.Message[..Math.Min(60, e.Message.Length)]})"); }
                }
        }
    }

    /// <summary>Counts the first read of each exact range (what a cold exact-range cache fetches), per bake level.</summary>
    private sealed class ByteLedger
    {
        public static readonly AsyncLocal<(string Layer, int Level)?> Current = new();
        private readonly ConcurrentDictionary<(string, long, int), byte> _seen = new();
        public readonly ConcurrentDictionary<(string Layer, int Level), long> Bytes = new();
        public readonly ConcurrentDictionary<(string Layer, int Level), long> MapBytes = new();
        public long Total;

        public void Read(string url, long offset, int length)
        {
            if (!_seen.TryAdd((url, offset, length), 0)) return;
            Interlocked.Add(ref Total, length);
            var who = Current.Value ?? ("other", -1);
            Bytes.AddOrUpdate(who, length, (_, b) => b + length);
            if (url.Contains("_Map.tif", StringComparison.Ordinal)) MapBytes.AddOrUpdate(who, length, (_, b) => b + length);
        }
    }

    private sealed class CountingSource(IRangeSource inner, ByteLedger ledger) : IRangeSource
    {
        public string Id => inner.Id;
        public long? Length => inner.Length;

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
        {
            var m = await inner.ReadAsync(offset, length, ct).ConfigureAwait(false);
            ledger.Read(inner.Id, offset, m.Length);
            return m;
        }
    }

    /// <summary>A layer that marks its bakes for the ledger and times them.</summary>
    private sealed class MeteredLayer(IOnDemandLayer inner) : IOnDemandLayer
    {
        public readonly ConcurrentDictionary<int, (int Pages, double Seconds)> PerLevel = new();
        public string Name => inner.Name;
        public string CacheGroup => inner.CacheGroup;
        public int MinLevel => inner.MinLevel;
        public int MaxLevel => inner.MaxLevel;
        public int Priority => inner.Priority;
        public string Attribution => inner.Attribution;
        public int BakeVersion => inner.BakeVersion;
        public bool MayCover(PageKey key) => inner.MayCover(key);

        public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
        {
            ByteLedger.Current.Value = (inner.Name, key.Level);
            var sw = Stopwatch.StartNew();
            var page = await inner.BakeAsync(key, context, ct).ConfigureAwait(false);
            PerLevel.AddOrUpdate(key.Level, (1, sw.Elapsed.TotalSeconds), (_, v) => (v.Pages + 1, v.Seconds + sw.Elapsed.TotalSeconds));
            return page;
        }
    }

    /// <summary>The mod's on-demand page source and stack in miniature: every covering layer cached, else a bake and Deferred.</summary>
    private sealed class BenchSource(IReadOnlyList<IOnDemandLayer> layers, PageCache cache, BakeScheduler scheduler) : IPageSource
    {
        public bool HasPage(PageKey key) => layers.Any(l => l.MayCover(key) && !cache.IsNoData(l.Name, key, l.BakeVersion));

        public bool MayHaveData(PageKey key) => layers.Any(l => key.Level < l.MinLevel || (key.Level <= l.MaxLevel && l.MayCover(key)));

        public PageLoadStatus Load(PageKey key, Span<byte> rgba)
        {
            bool any = false, deferred = false;
            foreach (var l in layers)
            {
                if (!l.MayCover(key)) continue;
                var st = cache.TryGet(l.Name, key, l.BakeVersion, out _);
                if (st == PageCacheStatus.Hit) { any = true; continue; }
                if (st == PageCacheStatus.NoData || scheduler.IsFailed(l.Name, key)) continue;
                var p = PageLoader.CurrentLoadPriority;
                bool ahead = p.DueSeconds > 0 && double.IsFinite(p.DueSeconds);
                scheduler.Request(l.Name, key, ahead ? BakeLane.Lookahead : BakeLane.Camera, ahead ? p.DueSeconds : 0, p.ScreenError); // AFTER-ONLY
                // BEFORE: scheduler.Request(l.Name, key, ahead ? BakeLane.Lookahead : BakeLane.Camera, ahead ? p.DueSeconds : 0);
                deferred = true;
            }
            if (deferred) return PageLoadStatus.Deferred;
            if (!any) return PageLoadStatus.Missing;
            rgba[..PageLayout.PageBytes].Clear();
            return PageLoadStatus.Loaded;
        }

        /// <summary>True when every layer that covers the page has it cached or knows it has no data.</summary>
        public bool Ready(PageKey key) => layers.All(l => !l.MayCover(key) || cache.Contains(l.Name, key) || cache.IsNoData(l.Name, key, l.BakeVersion) || scheduler.IsFailed(l.Name, key));
    }

    private static void Run(Site site)
    {
        string mode = Env("ES_PERF_MODE", "descent");
        int threads = (int)EnvD("ES_BAKE_THREADS", 2), fetch = (int)EnvD("ES_FETCH", 6);
        double maxMb = EnvD("ES_PERF_MAX_MB", 120), maxS = EnvD("ES_PERF_MAX_S", 240), descentS = EnvD("ES_PERF_DESCENT_S", 60), holdKm = EnvD("ES_PERF_ALT_KM", 2);
        string? keepRoot = Environment.GetEnvironmentVariable("ES_PERF_ROOT");
        string root = keepRoot is { Length: > 0 } ? Path.Combine(keepRoot, site.Name) : Path.Combine(Path.GetTempPath(), $"es-perf-{site.Name}-{Guid.NewGuid():N}");
        if (Environment.GetEnvironmentVariable("ES_PERF_COLD_PAGES") == "1" && Directory.Exists(Path.Combine(root, "pages")))
            Directory.Delete(Path.Combine(root, "pages"), true);

        var ledger = new ByteLedger();
        var metered = new IOnDemandLayer[] { new Sentinel2Layer(), new AerialLayer() }.Select(l => new MeteredLayer(l)).ToArray();
        IOnDemandLayer[] layers = metered;
        using var cache = OnDemandCache.Open(new OnDemandCacheOptions { Root = root, FetchConcurrency = fetch },
            layers.Select(l => new CacheLayer(l.Name, l.CacheGroup, l.BakeVersion)));
        long fetched0 = cache.BytesFetched();
        var log = new ConcurrentQueue<string>();
        using var scheduler = new BakeScheduler(layers, cache.Pages, (g, u) => new CountingSource(cache.OpenSource(g, u), ledger),
            new BakeSchedulerOptions { Workers = threads, Log = log.Enqueue });
        var source = new BenchSource(layers, cache.Pages, scheduler);
        var loader = new PageLoader(source, 2, 1024);
        using var residency = new ResidencyManager(source, loader, new ResidencySettings { SlotCount = 1024, UploadBudgetPerFrame = 32 }, ownsLoader: true);
        var selection = residency.FitSelection(new SelectionSettings { MaxPages = 640, MaxPixelsPerTexel = 1.0, MaxLevel = 18 });
        var wanted = new WantedSet();
        var ready = new List<PageReady>();
        var waiting = new List<(PageKey, PagePriority)>(); // AFTER-ONLY
        var readyByLevel = new SortedDictionary<int, int>();

        Vec3d dir = CubeMap.LatLonToDirection(site.Lat, site.Lon);
        int face = CubeMap.DirectionToFaceUv(dir, out double nu, out double nv);
        double fov = 60.0 * Math.PI / 180.0;
        var proc = Process.GetCurrentProcess();
        TimeSpan cpu0 = proc.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        long frame = 0;
        double nextReport = 0, firstAtWanted = -1, arrival = mode == "descent" ? descentS : 0;
        int lastWantedNadir = -1;
        var reached = new SortedDictionary<int, double>(); // nadir level -> first time cached
        Console.WriteLine($"      {site.Name} ({site.Lat:F4}, {site.Lon:F4}) {mode}, {threads} bake threads, fetch {fetch}, root {root}");
        while (true)
        {
            double t = sw.Elapsed.TotalSeconds;
            double altKm = mode == "descent" ? (t < descentS ? 50.0 * Math.Pow(1.0 / 50.0, t / descentS) : 1.0) : holdKm;
            var camera = new CameraView(dir * (CubeMap.EarthRadiusMeters + site.GroundM + altKm * 1000.0), fov, 1440, site.GroundM);

            ready.Clear();
            scheduler.DrainReady(ready);
            foreach (var r in ready)
            {
                residency.NotifyReady(r.Key);
                if (r.HasData) readyByLevel[r.Key.Level] = readyByLevel.GetValueOrDefault(r.Key.Level) + 1;
            }
            // AFTER-ONLY-BEGIN
            if (frame % 6 == 0)
            {
                waiting.Clear();
                residency.CollectWaitingOnBakes(waiting);
                scheduler.SetCameraWants(waiting, Environment.GetEnvironmentVariable("ES_PERF_NO_FOCUS") == "1" ? null : (face, nu, nv));
            }
            // AFTER-ONLY-END

            wanted.Clear();
            PageSelector.SelectFromCamera(camera, selection, source, wanted);
            var update = residency.Update(wanted);
            foreach (var u in update.Uploads) u.Page.Release();

            int wantedNadir = -1;
            for (int lv = 18; lv >= 0; lv--)
                if (wanted.Contains(PageKey.FromFaceUv(face, nu, nv, lv))) { wantedNadir = lv; break; }
            int cachedNadir = -1;
            for (int lv = 5; lv <= Math.Max(wantedNadir, 5); lv++)
            {
                var k = PageKey.FromFaceUv(face, nu, nv, lv);
                if (!source.Ready(k)) break;
                cachedNadir = lv;
            }
            if (cachedNadir >= 0 && !reached.ContainsKey(cachedNadir)) reached[cachedNadir] = t;
            if (t >= arrival && wantedNadir >= 0 && cachedNadir >= wantedNadir && firstAtWanted < 0) firstAtWanted = t;
            lastWantedNadir = wantedNadir;

            double mb = (cache.BytesFetched() - fetched0) / 1e6;
            if (t >= nextReport)
            {
                nextReport += 5;
                var c = Enumerable.Range(0, layers.Length).Select(i => scheduler.CountersFor(layers[i].Name)).ToArray();
                double cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"        t {t,5:F0} s  alt {altKm,5:F1} km  nadir wants L{wantedNadir} cached L{cachedNadir}  wanted {wanted.Count}  deferred {residency.DeferredCount}  queued {c.Sum(x => x.Queued)} in flight {c.Sum(x => x.InFlight)}  baked {c.Sum(x => x.Baked)} nodata {c.Sum(x => x.NoData)} failed {c.Sum(x => x.Failed)}  {mb:F1} MB  cpu {cpu / Math.Max(t, 1e-3) * 100:F0}%"));
            }
            bool done = t >= arrival && firstAtWanted >= 0 && t > firstAtWanted + 5;
            if (done || mb > maxMb || t > maxS) break;
            frame++;
            double next = frame / 60.0;
            double sleep = next - sw.Elapsed.TotalSeconds;
            if (sleep > 0) Thread.Sleep(TimeSpan.FromSeconds(sleep));
        }
        double wall = sw.Elapsed.TotalSeconds;
        double cpuS = (proc.TotalProcessorTime - cpu0).TotalSeconds;
        var counters = layers.Select(l => (l.Name, C: scheduler.CountersFor(l.Name))).ToArray();
        long baked = counters.Sum(x => x.C.Baked), nodata = counters.Sum(x => x.C.NoData);
        double mbAll = (cache.BytesFetched() - fetched0) / 1e6;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"      RESULT {site.Name} {mode}: nadir at wanted L{lastWantedNadir} {(firstAtWanted < 0 ? "NOT reached" : $"after {firstAtWanted - arrival:F1} s from arrival (t {firstAtWanted:F1} s)")}; "
            + $"{wall:F0} s, {baked} pages baked + {nodata} no data ({(baked + nodata) / wall:F2} pages/s), {mbAll:F1} MB fetched ({mbAll / Math.Max(1, baked):F2} MB/page), "
            + $"CPU {cpuS:F0} s = {cpuS / wall / threads * 100:F0}% of {threads} bake threads ({cpuS / wall * 100:F0}% of one core)"));
        Console.WriteLine("      nadir level first cached at: " + string.Join(", ", reached.Select(kv => string.Create(CultureInfo.InvariantCulture, $"L{kv.Key} {kv.Value:F1} s"))));
        foreach (var m in metered)
            foreach (var (lv, (pages, secs)) in m.PerLevel.OrderBy(kv => kv.Key))
            {
                long bytes = ledger.Bytes.GetValueOrDefault((m.Name, lv)), map = ledger.MapBytes.GetValueOrDefault((m.Name, lv));
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"        {m.Name} L{lv}: {pages} bakes, {bytes / 1e6 / pages:F2} MB/bake (first reads; water map {map / 1e6 / pages:F2}), {secs / pages:F2} s/bake wall"));
            }
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        ledger {ledger.Total / 1e6:F1} MB first reads, other {ledger.Bytes.GetValueOrDefault(("other", -1)) / 1e6:F1} MB"));
        foreach (var l in log.Take(10)) Console.WriteLine("        log: " + l);
        scheduler.Dispose();
        cache.Dispose();
        if (keepRoot is not { Length: > 0 })
            try { Directory.Delete(root, true); } catch (IOException) { }
    }
}

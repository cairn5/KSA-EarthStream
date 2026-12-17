using System.Diagnostics;
using System.Globalization;
using EarthStream.Bake;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Maps;
using EarthStream.Bake.Net;
using EarthStream.Bake.Schedule;
using EarthStream.Core;
using EarthStream.Core.Buildings;

namespace EarthStream.Prefetch;

public static class Cli
{
    public const int ExitOk = 0, ExitUsage = 1, ExitLocked = 2, ExitCap = 3, ExitFailed = 4, ExitStopped = 130;

    /// <summary>Test seams: the HTTP handler under the fetchers, the progress interval, the bake worker retry delay.</summary>
    public sealed class Hooks
    {
        public Func<HttpMessageHandler>? HandlerFactory { get; init; }
        public TimeSpan ProgressEvery { get; init; } = TimeSpan.FromSeconds(5);
        public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>Replaces the real layers (tests); null = Sentinel-2 and aerials.</summary>
        public Func<IReadOnlyList<IOnDemandLayer>>? Layers { get; init; }
    }

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct, Hooks? hooks = null)
    {
        hooks ??= new Hooks();
        output = TextWriter.Synchronized(output);
        error = TextWriter.Synchronized(error);
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help" or "/?")
            {
                output.WriteLine(Parser.Usage);
                return args.Length == 0 ? ExitUsage : ExitOk;
            }
            if (args[0] == "bundle") return await Bundle.RunAsync(args[1..], DefaultGameDir, output, ct).ConfigureAwait(false);
            var a = Parser.Parse(args);
            ModSettings settings;
            try { settings = ModSettings.Load(a.ModToml); }
            catch (IOException e) { throw new UsageException($"cannot read --mod-toml: {e.Message}"); }
            string root = Path.GetFullPath(a.CacheRoot ?? settings.CacheRootPath);
            double capGb = a.CacheMaxGB ?? settings.CacheMaxGB;
            return a.Command switch
            {
                CommandKind.Status => Status(root, capGb, output),
                CommandKind.Delete => Delete(a, root, settings, capGb, output, hooks),
                _ => await PrefetchAsync(a, root, settings, capGb, output, error, ct, hooks).ConfigureAwait(false),
            };
        }
        catch (UsageException e)
        {
            error.WriteLine("error: " + e.Message);
            error.WriteLine();
            error.WriteLine(Parser.Usage);
            return ExitUsage;
        }
        catch (CacheLockedException e)
        {
            error.WriteLine("error: " + e.Message);
            error.WriteLine("The game (or another prefetch run) is using this cache. Only one process may use a cache folder at a time: close it, or pass --cache-root with another folder.");
            return ExitLocked;
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("stopped.");
            return ExitStopped;
        }
    }

    /// <summary>The game's layers: Sentinel-2 with the mod.toml's s2Source (section 10.9), the aerials matched to it, and the
    /// vegetation (tree mask) layer, whose pages the game uses when onDemandVegetation is on.</summary>
    private static IReadOnlyList<IOnDemandLayer> MakeLayers(PrefetchArgs a, Hooks hooks, ModSettings settings, bool needStock = false)
    {
        if (hooks.Layers?.Invoke() is { } fake) return fake;
        // As OnDemandRuntime does: the water rule is part of the pages' version, and the
        // game deletes pages of another version (until 15 Dec it threw away everything this tool baked).
        IStockLand? stock = null;
        if (needStock && settings.StockSea)
        {
            string map = Path.Combine(a.GameDir ?? DefaultGameDir, StockSea.RelativePath);
            stock = StockSea.TryOpen(map, out string? why) ?? throw new UsageException($"the game's height map could not be read ({why}); without it the game would throw these pages away. Pass --game-dir <the game's folder>.");
        }
        var s2 = new Sentinel2Layer(settings.S2Source) { Water = new WaterRule { Stock = stock } };
        return [s2, new AerialLayer(belowLayer: s2.Name) { Water = new WaterRule { Stock = stock } }, new VegetationLayer(), new RoadLayer(s2.Name, mapRoot: settings.MapRoot.Length == 0 ? null : settings.MapRoot)];
    }

    private const string DefaultGameDir = @"C:\Program Files\Ahwoo\Games\Kitten Space Agency";

    private static LayerChoice Choice(IOnDemandLayer l) => l.Name switch
    {
        AerialLayer.LayerName => LayerChoice.Aerial,
        VegetationLayer.LayerName => LayerChoice.Vegetation,
        RoadLayer.LayerName => LayerChoice.Roads,
        _ => LayerChoice.S2,
    };

    private static CacheLayer[] CacheLayers(IEnumerable<IOnDemandLayer> layers) =>
        layers.Select(l => new CacheLayer(l.Name, l.CacheGroup, l.CodeVersion)).ToArray();

    private static int Status(string root, double capGb, TextWriter output)
    {
        output.Write(CacheInspector.FormatStatus(root, CacheInspector.Scan(root), CacheInspector.NetBytes(root), CacheInspector.IsLocked(root), capGb));
        return ExitOk;
    }

    private static int Delete(PrefetchArgs a, string root, ModSettings settings, double capGb, TextWriter output, Hooks hooks)
    {
        // The same calls as the in-game buttons (OnDemandRuntime.RequestDelete): DeleteGroup per group, DeleteAll for all.
        var layers = MakeLayers(a, hooks, settings);
        using var cache = OnDemandCache.Open(new OnDemandCacheOptions
        {
            Root = root,
            PageCapBytes = (long)(capGb * 1073741824.0),
            BlockCapBytesPerGroup = (long)(settings.BlockCacheMaxGB * 1073741824.0),
            HandlerFactory = hooks.HandlerFactory,
        }, CacheLayers(layers));
        // The cache reports pages as indexed and fetched blocks only if this process opened a fetcher, so count the blocks from disk first.
        var net = CacheInspector.NetBytes(root);
        long blocks = a.Group == "all" ? net.Values.Sum() : net.GetValueOrDefault(a.Group!);
        var sw = Stopwatch.StartNew();
        long freed = a.Group == "all" ? cache.DeleteAll() : cache.DeleteGroup(a.Group!);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"deleted {a.Group}: {Math.Max(0, freed) / 1048576.0:F1} MB reported freed, fetched blocks on disk were {blocks / 1048576.0:F1} MB, in {sw.Elapsed.TotalSeconds:F1} s ({root})"));
        return ExitOk;
    }

    private static async Task<int> PrefetchAsync(PrefetchArgs a, string root, ModSettings settings, double capGb, TextWriter output, TextWriter error,
        CancellationToken ct, Hooks hooks)
    {
        var ci = CultureInfo.InvariantCulture;
        long capBytes = (long)(capGb * 1073741824.0);
        var all = MakeLayers(a, hooks, settings, needStock: !a.DryRun);

        // Layers in the plan: Sentinel-2 first (the aerial bake matches against it).
        var chosen = all.Where(l => a.Layers.Contains(Choice(l))
                                     || hooks.Layers != null).ToList();
        var planLayers = new List<PlanLayer>();
        var ranges = new List<(int Min, int Max)?>();
        foreach (var l in chosen)
        {
            bool aerial = l.Name == AerialLayer.LayerName;
            var pl = new PlanLayer(l.Name, l.CacheGroup, l.MinLevel, l.MaxLevel, l.MayCover, l.BakeVersion);
            int max = aerial && !a.MaxLevelGiven ? 16 : a.MaxLevel;
            planLayers.Add(pl);
            // The tree mask has one level (L13), wanted whatever the imagery levels are.
            ranges.Add(Choice(l) == LayerChoice.Vegetation ? (l.MinLevel, l.MaxLevel) : PagePlan.LevelRange(pl, a.MinLevel, max));
        }
        for (int i = 0; i < planLayers.Count; i++)
            if (ranges[i] == null) error.WriteLine($"note: {planLayers[i].Name} has no levels in {a.MinLevel}..{(a.MaxLevelGiven ? a.MaxLevel.ToString(ci) : "default")} (its own range is L{planLayers[i].MinLevel}..L{planLayers[i].MaxLevel}); skipped.");

        // Take the cache lock before anything long, so a running game is found out at once.
        OnDemandCache? cache = null;
        if (!a.DryRun)
        {
            cache = OnDemandCache.Open(new OnDemandCacheOptions
            {
                Root = root,
                PageCapBytes = capBytes,
                BlockCapBytesPerGroup = (long)(settings.BlockCacheMaxGB * 1073741824.0),
                FetchConcurrency = settings.FetchConcurrency,
                HandlerFactory = hooks.HandlerFactory,
            }, CacheLayers(all));
        }
        try
        {
            string what = a.Command == CommandKind.Area
                ? string.Create(ci, $"area: {a.RadiusKm:0.###} km around {a.Points[0].Lat:0.#####}, {a.Points[0].Lon:0.#####}")
                : string.Create(ci, $"route: {a.Points.Count} points, corridor {a.RadiusKm:0.###} km each side");
            output.WriteLine($"cache root: {root}{(a.DryRun ? " (dry run: nothing is fetched or written)" : "")}");
            output.WriteLine(what + "; " + string.Join(", ", planLayers.Select((p, i) => ranges[i] is { } r ? $"{p.Name} L{r.Min}..L{r.Max}" : $"{p.Name} (none)")));
            int soFar = ExitOk;
            if (a.Layers.Contains(LayerChoice.Buildings) && cache != null && !await FetchBuildingsAsync(a, cache, settings, output, error, ct).ConfigureAwait(false))
                soFar = ExitFailed;
            if (planLayers.Count == 0) return soFar;
            output.WriteLine("planning pages ...");
            var sw = Stopwatch.StartNew();
            var plan = PagePlan.Build(a.Points, a.RadiusKm, planLayers, ranges, ct);
            output.WriteLine(string.Create(ci, $"{plan.Count} pages in {sw.Elapsed.TotalSeconds:F1} s"));

            Func<PlanEntry, bool> cached;
            long currentBytes;
            if (cache != null)
            {
                // Read, not only looked up: a page of an older version does not count (and goes).
                cached = e => cache.Pages.TryGet(planLayers[e.Layer].Name, e.Key, planLayers[e.Layer].BakeVersion, out _) != PageCacheStatus.Miss;
                currentBytes = cache.Pages.TotalBytes;
            }
            else
            {
                // Dry run: no lock, no scan; page files are looked up by the documented layout (marker files are not counted).
                cached = e => File.Exists(Path.Combine(root, "pages", planLayers[e.Layer].Name, "f" + e.Key.Face.ToString(ci), "L" + e.Key.Level.ToString(ci),
                    e.Key.Y.ToString(ci), e.Key.X.ToString(ci) + PageCache.PageExtension));
                currentBytes = CacheInspector.Scan(root).Sum(s => s.Bytes);
            }
            output.Write(Estimate.Report(planLayers, plan, cached, capBytes, currentBytes, out _, out double estNetMb, out _));
            if (a.DryRun)
            {
                output.WriteLine("Fetch MB: the per-page figures from the review notes. Large areas cost less per page (neighbours share source blocks); a small cold request costs more (the first page at each level reads whole blocks: 2 km at Geneva, L5-L11, measured 28.7 MB against 10.4 estimated). Aerial figures are unmeasured.");
                return ExitOk;
            }

            var todo = plan.Where(e => !cached(e)).ToList();
            output.WriteLine(string.Create(ci, $"{todo.Count} pages to bake, {plan.Count - todo.Count} already cached (skipped). Ctrl+C stops cleanly; rerun to resume."));
            if (todo.Count == 0) return soFar;
            int baked = await RunBakesAsync(a, cache!, all, planLayers, todo, capBytes, settings, output, error, ct, hooks).ConfigureAwait(false);
            return baked == ExitOk ? soFar : baked;
        }
        finally
        {
            cache?.Dispose();
        }
    }

    /// <summary>Reads every building tile within the radius once, which leaves its blocks in the cache. False = some failed.</summary>
    private static async Task<bool> FetchBuildingsAsync(PrefetchArgs a, OnDemandCache cache, ModSettings settings, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var tiles = new HashSet<(int X, int Y)>();
        const int n = 1 << CityGrid.Zoom;
        foreach (var (lat, lon) in Corridor.Dense(a.Points, 1.0))
        {
            if (Math.Abs(lat) > 84) continue;
            double tileKm = 2 * Math.PI * CubeMap.EarthRadiusMeters / 1000 * Math.Cos(lat * Math.PI / 180) / n;
            var (cx, cy) = CityGrid.Position(lat, lon);
            double r = a.RadiusKm / tileKm;
            for (int y = Math.Max(0, (int)(cy - r)); y <= Math.Min(n - 1, (int)(cy + r)); y++)
                for (int x = (int)Math.Floor(cx - r); x <= (int)(cx + r); x++)
                    tiles.Add(((x % n + n) % n, y));
        }
        var city = new CityTiles(settings.MapRoot.Length == 0 ? null : settings.MapRoot, OnDemandCache.CitiesFolder(cache.Root));
        int failed = 0;
        long buildings = 0;
        await Parallel.ForEachAsync(tiles, new ParallelOptions { MaxDegreeOfParallelism = a.Threads ?? settings.BakeThreads, CancellationToken = ct }, async (t, c) =>
        {
            try
            {
                var found = await city.BuildingsAsync(t.X, t.Y, url => cache.OpenSource(MapTiles.CacheGroup, url), c).ConfigureAwait(false);
                Interlocked.Add(ref buildings, found.Count);
            }
            catch (Exception ex) when (ex is SourceUnavailableException or InvalidDataException)
            {
                if (Interlocked.Increment(ref failed) == 1) error.WriteLine("  building tiles: " + ex.Message);
            }
        }).ConfigureAwait(false);
        output.WriteLine($"buildings: {tiles.Count - failed} of {tiles.Count} map tiles, {buildings} buildings");
        return failed == 0;
    }

    private static async Task<int> RunBakesAsync(PrefetchArgs a, OnDemandCache cache, IReadOnlyList<IOnDemandLayer> layers, List<PlanLayer> planLayers,
        List<PlanEntry> todo, long capBytes, ModSettings settings, TextWriter output, TextWriter error, CancellationToken ct, Hooks hooks)
    {
        var ci = CultureInfo.InvariantCulture;
        using var scheduler = new BakeScheduler(layers, cache.Pages, cache.OpenSource, new BakeSchedulerOptions
        {
            Workers = a.Threads ?? settings.BakeThreads,
            Cpu = new BakeThreads(Environment.ProcessorCount, ThreadPriority.BelowNormal), // no game to make room for
            BaseRetryDelay = hooks.RetryDelay,
            Log = m => error.WriteLine("  " + m),
        });
        const int Window = 128;
        const int GiveUpStreak = 24;
        var inflight = new Dictionary<(string, ulong), PlanEntry>();
        var ready = new List<PageReady>();
        var readySet = new HashSet<(string, ulong)>();
        var pending = new HashSet<(string, ulong)>();
        int next = 0, done = 0, gaveUp = 0, refused = 0, streak = 0;
        bool capReached = false, abortedNetwork = false;
        var clock = Stopwatch.StartNew();
        var lastProgress = TimeSpan.Zero;
        long stopAtBytes = (long)(capBytes * 0.98);
        long layersBaked() => layers.Sum(l => scheduler.CountersFor(l.Name).Baked);
        string Layer(PlanEntry e) => planLayers[e.Layer].Name;
        long startBytes = cache.Pages.TotalBytes;
        long baked = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Top up the window in plan order (coarse first); the scheduler's queue is bounded, so work is fed, not dumped.
                while (inflight.Count < Window && next < todo.Count && !capReached)
                {
                    var e = todo[next];
                    string ln = Layer(e);
                    // Keep what is in flight within the cap: the cache evicts its least recently used pages when full, which
                    // would throw away pages this run just baked. Page size: the mean so far, else the estimate with margin.
                    double per = baked > 0 ? Math.Max(1, (cache.Pages.TotalBytes - startBytes) / (double)baked) * 1.1 : Estimate.DiskBytes(ln) * 1.5;
                    if (cache.Pages.TotalBytes + (inflight.Count + 1) * per > capBytes)
                    {
                        if (inflight.Count == 0) capReached = true;
                        break;
                    }
                    next++;
                    if (cache.Pages.Contains(ln, e.Key) || cache.Pages.IsNoData(ln, e.Key, planLayers[e.Layer].BakeVersion)) { done++; continue; } // baked as a dependency meanwhile
                    if (scheduler.Request(ln, e.Key, BakeLane.External, e.OrderKm)) inflight[(ln, e.Key.Value)] = e;
                    else refused++;
                }

                baked = layersBaked();
                // Snapshot who is still pending BEFORE draining: a job's ready event is queued before it leaves the job table,
                // so a key that was not pending in the snapshot has its event in the drain below if it had one.
                pending.Clear();
                foreach (var k in inflight.Keys) if (scheduler.IsPending(k.Item1, PageKey.FromValue(k.Item2))) pending.Add(k);
                ready.Clear();
                scheduler.DrainReady(ready);
                readySet.Clear();
                foreach (var r in ready) readySet.Add((r.Layer, r.Key.Value));
                foreach (var k in inflight.Keys.ToList())
                {
                    if (readySet.Contains(k)) { done++; streak = 0; inflight.Remove(k); }
                    else if (!pending.Contains(k)) { gaveUp++; streak++; inflight.Remove(k); }
                }

                if (capReached || cache.Pages.TotalBytes >= stopAtBytes) { capReached = true; break; }
                if (streak >= GiveUpStreak) { abortedNetwork = true; break; }
                if (next >= todo.Count && inflight.Count == 0) break;

                if (clock.Elapsed - lastProgress >= hooks.ProgressEvery)
                {
                    lastProgress = clock.Elapsed;
                    output.WriteLine(ProgressLine(clock.Elapsed, done, gaveUp + refused, todo.Count, cache.BytesFetched(), cache.Pages.TotalBytes));
                }
                try { await Task.Delay(100, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            scheduler.Dispose(); // cancels running bakes at their next check; a page is written atomically, so none is left half done
        }

        long nodata = 0, failed = 0;
        baked = 0;
        foreach (var l in layers)
        {
            var c = scheduler.CountersFor(l.Name);
            baked += c.Baked; nodata += c.NoData; failed += c.Failed;
        }
        output.WriteLine(ProgressLine(clock.Elapsed, done, gaveUp + refused, todo.Count, cache.BytesFetched(), cache.Pages.TotalBytes));
        output.WriteLine(string.Create(ci,
            $"finished in {clock.Elapsed:hh\\:mm\\:ss}: {baked} pages baked (dependencies included), {nodata} without data, {failed} failed or given up, {cache.BytesFetched() / 1048576.0:F1} MB fetched, cache now {cache.Pages.TotalBytes / 1048576.0:F1} MB."));
        if (ct.IsCancellationRequested)
        {
            output.WriteLine("stopped by Ctrl+C; rerun the same command to resume (cached pages are skipped).");
            return ExitStopped;
        }
        if (capReached)
        {
            error.WriteLine(string.Create(ci, $"stopped: the page cache is at its cap ({capBytes / 1048576.0:F0} MB); more pages would evict the ones just baked. Raise cacheMaxGB (or --cache-max-gb), or delete layers."));
            return ExitCap;
        }
        if (abortedNetwork)
        {
            error.WriteLine($"stopped: {GiveUpStreak} pages in a row failed after retries with none succeeding; the network or a source looks down. Rerun later to resume.");
            return ExitFailed;
        }
        if (gaveUp + refused > 0 || failed > 0)
        {
            error.WriteLine($"{gaveUp + refused + failed} pages were not baked (errors or transient failures after retries, listed above); rerun to try them again (permanent errors will repeat).");
            return ExitFailed;
        }
        return ExitOk;
    }

    internal static string ProgressLine(TimeSpan elapsed, int done, int notDone, int total, long bytesFetched, long cacheBytes)
    {
        var ci = CultureInfo.InvariantCulture;
        double secs = Math.Max(elapsed.TotalSeconds, 1e-3);
        double rate = done / secs;
        int remaining = Math.Max(0, total - done - notDone);
        string eta = rate > 0 && remaining > 0 ? TimeSpan.FromSeconds(remaining / rate).ToString(@"hh\:mm\:ss", ci) : remaining == 0 ? "done" : "?";
        return string.Create(ci,
            $"[{elapsed:hh\\:mm\\:ss}] {done}/{total} pages ({(total == 0 ? 100.0 : 100.0 * done / total):F1} %), {bytesFetched / 1048576.0:F1} MB fetched, {rate:F2} pages/s, ETA {eta}{(notDone > 0 ? $", {notDone} not baked" : "")}");
    }
}

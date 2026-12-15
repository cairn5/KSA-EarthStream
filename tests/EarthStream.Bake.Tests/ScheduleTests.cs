using System.Collections.Concurrent;
using System.Diagnostics;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Core;
using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;

namespace EarthStream.Bake.Tests;

/// <summary>An on-demand layer with no network: pages are a constant colour; behaviour per key is scripted.</summary>
internal sealed class FakeLayer(string name, string group = "g", int minLevel = 5, int maxLevel = 12) : IOnDemandLayer
{
    public string Name => name;
    public string CacheGroup => group;
    public int MinLevel => minLevel;
    public int MaxLevel => maxLevel;
    public int Priority => 50;
    public string Attribution => "test";
    public int BakeVersion { get; set; } = 1;

    public ConcurrentQueue<PageKey> Baked { get; } = new();
    public ConcurrentDictionary<ulong, int> Calls { get; } = new();
    /// <summary>Keys with no data (bake returns null).</summary>
    public HashSet<ulong> Empty { get; } = new();
    /// <summary>Keys that fail transiently this many times before succeeding.</summary>
    public ConcurrentDictionary<ulong, int> TransientFailures { get; } = new();
    /// <summary>Keys that throw a non-network error.</summary>
    public HashSet<ulong> Broken { get; } = new();
    /// <summary>Per key: a page of another layer to fetch first (layer, key).</summary>
    public Dictionary<ulong, (string Layer, PageKey Key)> Needs { get; } = new();
    /// <summary>When set, bakes wait on it (cancellable).</summary>
    public ManualResetEventSlim? Gate { get; set; }
    public SemaphoreSlim Started { get; } = new(0);
    public ConcurrentQueue<BakedPage?> Dependencies { get; } = new();

    public bool MayCover(PageKey key) => key.Level >= MinLevel && key.Level <= MaxLevel;

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        Calls.AddOrUpdate(key.Value, 1, (_, n) => n + 1);
        Started.Release();
        if (Gate != null)
            await Task.Run(() => Gate.Wait(ct), ct);
        ct.ThrowIfCancellationRequested();
        if (Needs.TryGetValue(key.Value, out var dep))
            Dependencies.Enqueue(await context.GetPageAsync(dep.Layer, dep.Key, ct));
        if (Broken.Contains(key.Value)) throw new InvalidDataException("broken source");
        if (TransientFailures.TryGetValue(key.Value, out int left) && left > 0)
        {
            TransientFailures[key.Value] = left - 1;
            throw new SourceUnavailableException("fake://" + key, false, "network down");
        }
        if (Empty.Contains(key.Value)) return null;
        Baked.Enqueue(key);
        byte[] rgba = new byte[PageLayout.PageBytes];
        return new BakedPage(key, rgba, PackFormat.ConstantBlob((byte)key.X, (byte)key.Y, (byte)key.Level, 255), true);
    }
}

public static class ScheduleTests
{
    private static string TempRoot() => Path.Combine(Path.GetTempPath(), "es-sched-" + Guid.NewGuid().ToString("N"));
    private static void Cleanup(string root) { try { Directory.Delete(root, true); } catch (IOException) { } }

    private static BakeSchedulerOptions Fast(int workers = 1) => new()
    {
        Workers = workers, BaseRetryDelay = TimeSpan.FromMilliseconds(5), MaxRetryDelay = TimeSpan.FromMilliseconds(50), MaxAttempts = 3,
    };

    private static void WaitFor(Func<bool> done, string what, int ms = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > ms) Assert.Fail("timed out waiting for " + what);
            Thread.Sleep(2);
        }
    }

    private static List<PageReady> Drain(BakeScheduler s)
    {
        var list = new List<PageReady>();
        s.DrainReady(list);
        return list;
    }

    [Test]
    public static void ScheduleBakesCachesAndAnnounces()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var layer = new FakeLayer("s2", minLevel: 9); // no ancestor chain below L9
            var empty = new PageKey(1, 9, 3, 3);
            layer.Empty.Add(empty.Value);
            using var s = new BakeScheduler([layer], cache, null, Fast());
            var page = new PageKey(1, 9, 2, 3);
            Assert.True(s.Request("s2", page, BakeLane.Camera));
            Assert.True(s.Request("s2", page, BakeLane.Camera), "a second request is merged");
            Assert.True(s.Request("s2", empty, BakeLane.Camera));
            Assert.False(s.Request("s2", new PageKey(1, 14, 0, 0), BakeLane.Camera), "outside the layer");
            Assert.False(s.Request("nope", page, BakeLane.Camera));
            WaitFor(() => s.IsIdle, "idle");

            Assert.Equal(PageCacheStatus.Hit, cache.TryGet("s2", page, 1, out var hit));
            Assert.True(hit.IsConstant);
            Assert.True(cache.IsNoData("s2", empty, 1), "no-data marker persisted");
            var ready = Drain(s);
            Assert.True(ready.Contains(new PageReady("s2", page, true)));
            Assert.True(ready.Contains(new PageReady("s2", empty, false)));
            var c = s.CountersFor("s2");
            Assert.Equal((0, 0, 1L, 0L, 1L), (c.Queued, c.InFlight, c.Baked, c.Failed, c.NoData));
            Assert.Equal(1, layer.Calls[page.Value], "baked once");

            // Already cached: a request is announced again without baking.
            s.Request("s2", page, BakeLane.Camera);
            WaitFor(() => s.IsIdle, "idle");
            Assert.Equal(1, layer.Calls[page.Value]);
            Assert.True(Drain(s).Contains(new PageReady("s2", page, true)));
        }
        finally { Cleanup(root); }
    }

    /// <summary>A bake that does not notice the stop: several schedulers share one wait, and its page is thrown away.</summary>
    [Test]
    public static void SchedulersStopTogetherAndDropLatePages()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            using var go = new ManualResetEventSlim();
            var slow = new DeafLayer(go);
            var all = Enumerable.Range(0, 4).Select(_ => new BakeScheduler([slow], cache, null, Fast())).ToList();
            var page = new PageKey(1, 9, 2, 3);
            all[0].Request(slow.Name, page, BakeLane.Camera);
            WaitFor(() => slow.Started, "the bake runs");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var s in all) s.BeginStop();
            foreach (var s in all) s.Dispose();
            Assert.True(sw.Elapsed < BakeScheduler.StopWait + TimeSpan.FromSeconds(1), $"stopped in {sw.Elapsed.TotalSeconds:0.0} s");
            go.Set();
            Thread.Sleep(300);
            Assert.False(cache.Contains(slow.Name, page), "a page finished after the stop is not stored");
        }
        finally { Cleanup(root); }
    }

    private sealed class DeafLayer(ManualResetEventSlim go) : IOnDemandLayer
    {
        public volatile bool Started;
        public string Name => "deaf";
        public string CacheGroup => "deaf";
        public int MinLevel => 9;
        public int MaxLevel => 9;
        public int Priority => 0;
        public int BakeVersion => 1;
        public int CodeVersion => 1;
        public string Attribution => "";
        public bool MayCover(PageKey key) => key.Level == 9;

        public Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
        {
            Started = true;
            go.Wait(CancellationToken.None);
            var rgba = new byte[PageLayout.PageBytes];
            var (blob, constant) = PageBaker.Blob(rgba);
            return Task.FromResult<BakedPage?>(new BakedPage(key, rgba, blob, constant));
        }
    }

    [Test]
    public static void SentinelStaysWithinItsLatitudes()
    {
        var layer = new Sentinel2Layer();
        foreach (int level in new[] { 5, 8, 12 })
            foreach (var (lat, lon, covered) in new[] { (-89.9, 10.0, false), (-75, 40, false), (-66, 100, false), (-54.4, -36.7, true), (28.5, -80.6, true), (71, 25, true), (82, -60, true), (89.9, 0, false) })
            {
                int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(lat, lon), out double u, out double v);
                var key = PageKey.FromFaceUv(face, u, v, level);
                Assert.Equal(covered, layer.MayCover(key), $"L{level} at {lat}, {lon}");
                if (!covered) Assert.False(WaterRule.Reaches(PageFootprint.LatLonBounds(key)), $"nothing is lost at L{level} {lat}, {lon}");
            }
    }

    [Test]
    public static void ScheduleOrderIsLaneThenErrorThenNeed()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var layer = new FakeLayer("s2") { Gate = new ManualResetEventSlim(false) };
            using var s = new BakeScheduler([layer], cache, null, Fast(workers: 1));
            var blocker = new PageKey(0, 5, 0, 0);
            s.Request("s2", blocker, BakeLane.Camera);
            Assert.True(layer.Started.Wait(5000), "the worker is busy with the blocker");

            var ext = new PageKey(0, 6, 63, 0);
            var lookFine = new PageKey(0, 12, 4095, 0);
            var lookLate = new PageKey(0, 8, 255, 1);
            var lookSoon = new PageKey(0, 8, 255, 2);
            var camFine = new PageKey(0, 11, 2047, 2047);
            var camCoarse = new PageKey(0, 7, 0, 0);
            s.RequestExternal([ext]);
            s.SetLookahead([(lookFine, 1.0), (lookLate, 30.0), (lookSoon, 5.0)]);
            s.Request("s2", camFine, BakeLane.Camera, 0, 1f);
            s.Request("s2", camCoarse, BakeLane.Camera, 0, 5f);
            layer.Gate.Set();
            WaitFor(() => s.IsIdle, "idle");
            var order = layer.Baked.ToArray();
            Assert.Equal(blocker, order[0]);
            // Camera: larger screen error first, each page after its uncached ancestors (coarse to fine; the blocker
            // is camCoarse's L5 ancestor, already baking). Then look-ahead coarse first, then by need; then external.
            var camFineChain = Enumerable.Range(5, 7).Select(camFine.AncestorAt);
            var expected = new[] { camCoarse.AncestorAt(6), camCoarse }.Concat(camFineChain).Concat([lookSoon, lookLate, lookFine, ext]);
            Assert.Equal(expected.Select(k => k.ToString()).Aggregate((a, b) => a + " " + b),
                order.Skip(1).Select(k => k.ToString()).Aggregate((a, b) => a + " " + b));
        }
        finally { Cleanup(root); }
    }

    /// <summary>
    /// Camera bakes go by screen error, largest first, and only a page's own ancestor chain is forced ahead of it
    /// (coarse to fine), not every coarse page wanted elsewhere (performance pass, 15 Dec).
    /// </summary>
    [Test]
    public static void ScheduleCameraByErrorWithAncestorChainOnly()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var layer = new FakeLayer("s2", minLevel: 9, maxLevel: 12) { Gate = new ManualResetEventSlim(false) };
            using var s = new BakeScheduler([layer], cache, null, Fast(workers: 1));
            var blocker = new PageKey(0, 9, 0, 0);
            s.Request("s2", blocker, BakeLane.Camera, 0, 100f);
            Assert.True(layer.Started.Wait(5000));

            var far = new PageKey(3, 9, 5, 5);      // a coarse page at the horizon: small error
            var under = new PageKey(1, 12, 40, 40); // the page under the camera: large error
            var side = new PageKey(2, 12, 7, 7);    // a page beside it
            cache.Put("s2", under.AncestorAt(10), 1, [1, 2, 3, 4], true); // one ancestor already cached
            s.Request("s2", far, BakeLane.Camera, 0, 0.5f);
            s.Request("s2", side, BakeLane.Camera, 0, 2f);
            s.Request("s2", under, BakeLane.Camera, 0, 6f);
            layer.Gate.Set();
            WaitFor(() => s.IsIdle, "idle");
            var order = layer.Baked.Skip(1).Select(k => k.ToString()).ToArray();
            var expected = new[] { under.AncestorAt(9), under.AncestorAt(11), under, side.AncestorAt(9), side.AncestorAt(10), side.AncestorAt(11), side, far }
                .Select(k => k.ToString()).ToArray();
            Assert.Equal(string.Join(" ", expected), string.Join(" ", order));
        }
        finally { Cleanup(root); }
    }

    /// <summary>
    /// <see cref="BakeScheduler.SetCameraWants"/>: the camera lane becomes what the camera waits on now (clipped to the
    /// layer's levels, with uncached ancestors); waiting camera bakes no longer wanted are dropped; look-ahead bakes of
    /// wanted pages move up; pages due later are left to the look-ahead lane.
    /// </summary>
    [Test]
    public static void ScheduleCameraWantsTrackTheView()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var layer = new FakeLayer("s2", minLevel: 10, maxLevel: 12) { Gate = new ManualResetEventSlim(false) };
            using var s = new BakeScheduler([layer], cache, null, Fast(workers: 1)) { CameraGrace = TimeSpan.Zero };
            s.Request("s2", new PageKey(0, 10, 0, 0), BakeLane.Camera, 0, 100f);
            Assert.True(layer.Started.Wait(5000));

            var left = new PageKey(1, 12, 8, 8);     // where the camera was
            var now = new PageKey(2, 14, 64, 64);    // where it is: finer than the layer, so its L12 ancestor
            var ahead = new PageKey(4, 11, 3, 3);    // looked ahead, then wanted now
            var later = new PageKey(5, 12, 1, 1);    // wanted, but due later
            s.Request("s2", left, BakeLane.Camera, 0, 3f);
            s.SetLookahead([(ahead, 10.0)]);
            Assert.True(s.IsPending("s2", left) && s.IsPending("s2", left.AncestorAt(10)));

            s.SetCameraWants([(now, PagePriority.Now(14, 4f)), (ahead, PagePriority.Now(11, 1f)), (later, new PagePriority(5, 12, 9f))]);
            Assert.False(s.IsPending("s2", left), "the camera moved away: dropped");
            Assert.False(s.IsPending("s2", left.AncestorAt(11)), "its chain too");
            Assert.True(s.IsPending("s2", now.AncestorAt(12)) && s.IsPending("s2", now.AncestorAt(10)), "clipped to L12, with ancestors");
            Assert.False(s.IsPending("s2", later), "due later: the look-ahead lane's business");
            Assert.True(s.CountersFor("s2").Dropped >= 3);

            layer.Gate.Set();
            WaitFor(() => s.IsIdle, "idle");
            var order = layer.Baked.Skip(1).ToList();
            Assert.True(order.IndexOf(now.AncestorAt(12)) < order.IndexOf(ahead), "error 4 before error 1");
            Assert.True(order.IndexOf(now.AncestorAt(10)) < order.IndexOf(now.AncestorAt(12)), "chain coarse to fine");
        }
        finally { Cleanup(root); }
    }

    /// <summary>With a focus point (the camera's nadir), the wanted chain under it bakes first, coarse to fine.</summary>
    [Test]
    public static void ScheduleCameraFocusFirst()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var layer = new FakeLayer("s2", minLevel: 10, maxLevel: 12) { Gate = new ManualResetEventSlim(false) };
            using var s = new BakeScheduler([layer], cache, null, Fast(workers: 1));
            s.Request("s2", new PageKey(0, 10, 0, 0), BakeLane.Camera, 0, 100f);
            Assert.True(layer.Started.Wait(5000));
            var ring = new PageKey(1, 10, 100, 100);  // large error, not under the camera
            var under = new PageKey(1, 12, 900, 900); // small error, under the camera
            double u = (under.X + 0.5) / under.PagesPerEdge, v = (under.Y + 0.5) / under.PagesPerEdge;
            var wants = new List<(PageKey, PagePriority)> { (ring, PagePriority.Now(10, 9f)), (under, PagePriority.Now(12, 1f)) };
            for (int lv = 10; lv < 12; lv++) wants.Add((under.AncestorAt(lv), PagePriority.Now(lv, 2f)));
            s.SetCameraWants(wants, (under.Face, u, v));
            layer.Gate.Set();
            WaitFor(() => s.IsIdle, "idle");
            var order = layer.Baked.Skip(1).Select(k => k.ToString());
            Assert.Equal(string.Join(" ", new[] { under.AncestorAt(10), under.AncestorAt(11), under, ring }.Select(k => k.ToString())), string.Join(" ", order));
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void ScheduleLookaheadIsReplacedAndCameraUpgrades()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var layer = new FakeLayer("s2") { Gate = new ManualResetEventSlim(false) };
            using var s = new BakeScheduler([layer], cache, null, Fast(workers: 1));
            s.Request("s2", new PageKey(0, 5, 0, 0), BakeLane.Camera);
            Assert.True(layer.Started.Wait(5000));
            var a = new PageKey(2, 10, 1, 1);
            var b = new PageKey(2, 10, 2, 1);
            var cached = new PageKey(2, 10, 3, 1);
            cache.Put("s2", cached, 1, [1, 2, 3, 4], true);
            s.SetLookahead([(a, 3), (b, 4), (cached, 1)]);
            Assert.True(s.IsPending("s2", a) && s.IsPending("s2", b));
            Assert.False(s.IsPending("s2", cached), "cached pages are not looked ahead");
            s.SetLookahead([(b, 2)]);
            Assert.False(s.IsPending("s2", a), "dropped from the new set");
            Assert.Equal(1L, s.CountersFor("s2").Dropped);
            // A camera request for b moves it up; a later look-ahead set without b does not drop it.
            s.Request("s2", b, BakeLane.Camera);
            s.SetLookahead([]);
            Assert.True(s.IsPending("s2", b), "camera bakes are not demoted");
            layer.Gate.Set();
            WaitFor(() => s.IsIdle, "idle");
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void ScheduleQueueIsBounded()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            // Coarsest level 9: a camera request at L9 has no ancestor chain to queue.
            var layer = new FakeLayer("s2", minLevel: 9) { Gate = new ManualResetEventSlim(false) };
            using var s = new BakeScheduler([layer], cache, null, new BakeSchedulerOptions { Workers = 1, Capacity = 3 });
            s.Request("s2", new PageKey(1, 9, 0, 0), BakeLane.Camera);
            Assert.True(layer.Started.Wait(5000));
            for (int i = 0; i < 3; i++) Assert.True(s.Request("s2", new PageKey(0, 12, i, 0), BakeLane.External));
            Assert.False(s.Request("s2", new PageKey(0, 12, 9, 0), BakeLane.External), "full of equally urgent work");
            Assert.True(s.Request("s2", new PageKey(0, 9, 0, 0), BakeLane.Camera), "more urgent: displaces the least urgent");
            var c = s.CountersFor("s2");
            Assert.Equal(3, c.Queued);
            Assert.Equal(1L, c.Dropped);
            Assert.False(s.IsPending("s2", new PageKey(0, 12, 2, 0)), "the last external one went");
            layer.Gate.Set();
            WaitFor(() => s.IsIdle, "idle");
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void ScheduleRetriesTransientAndRemembersErrors()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var layer = new FakeLayer("s2");
            var flaky = new PageKey(4, 9, 1, 1);
            var down = new PageKey(4, 9, 2, 1);
            var broken = new PageKey(4, 9, 3, 1);
            layer.TransientFailures[flaky.Value] = 2;  // succeeds on the third attempt
            layer.TransientFailures[down.Value] = 99;  // never within MaxAttempts = 3
            layer.Broken.Add(broken.Value);
            var log = new ConcurrentQueue<string>();
            using var s = new BakeScheduler([layer], cache, null, new BakeSchedulerOptions
            {
                Workers = 2, MaxAttempts = 3, BaseRetryDelay = TimeSpan.FromMilliseconds(5), Log = log.Enqueue,
            });
            s.Request("s2", flaky, BakeLane.Camera);
            s.Request("s2", down, BakeLane.Camera);
            s.Request("s2", broken, BakeLane.Camera);
            WaitFor(() => s.IsIdle, "idle");

            Assert.True(cache.Contains("s2", flaky), "retried until it worked");
            Assert.Equal(3, layer.Calls[flaky.Value]);
            Assert.Equal(3, layer.Calls[down.Value], "gave up after MaxAttempts");
            Assert.False(cache.Contains("s2", down) || cache.IsNoData("s2", down, 1), "no marker for a network failure");
            Assert.False(s.IsFailed("s2", down), "asked again later");
            Assert.True(s.IsFailed("s2", broken), "an error is remembered for the session");
            Assert.False(s.Request("s2", broken, BakeLane.Camera));
            var c = s.CountersFor("s2");
            Assert.Equal((2L, 4L), (c.Failed, c.Retried));
            Assert.True(Drain(s).Contains(new PageReady("s2", broken, false)), "the engine stops waiting for a failed page");
            Assert.True(log.Any(m => m.Contains("broken source")));
            Assert.True(s.Request("s2", down, BakeLane.Camera), "a transient give-up can be asked again");
            WaitFor(() => s.IsIdle, "idle");
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void ScheduleDependenciesBakeFirstWithCycleProtection()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var s2 = new FakeLayer("s2", "worldcover");
            var aerial = new FakeLayer("aerial", "aerials", 11, 18);
            var fine = new PageKey(3, 14, 100, 100);
            var coarse = fine.AncestorAt(11);
            aerial.Needs[fine.Value] = ("s2", coarse);
            using var s = new BakeScheduler([s2, aerial], cache, null, Fast());
            s.Request("aerial", fine, BakeLane.Camera);
            WaitFor(() => s.IsIdle, "idle");
            Assert.True(cache.Contains("s2", coarse), "the dependency was baked and cached first");
            Assert.True(cache.Contains("aerial", fine));
            Assert.True(aerial.Dependencies.TryDequeue(out var dep) && dep != null && dep.Key == coarse);
            var ready = Drain(s);
            Assert.True(ready.Contains(new PageReady("s2", coarse, true)), "the dependency is announced too");
            Assert.Equal(1L, s.CountersFor("s2").Baked);

            // From the cache the second time.
            var fine2 = new PageKey(3, 14, 101, 100);
            aerial.Needs[fine2.Value] = ("s2", coarse);
            s.Request("aerial", fine2, BakeLane.Camera);
            WaitFor(() => s.IsIdle, "idle");
            Assert.Equal(1, s2.Calls[coarse.Value], "not baked again");

            // A cycle fails the page instead of hanging.
            var x = new PageKey(3, 11, 5, 5);
            var y = new PageKey(3, 11, 6, 5);
            s2.Needs[x.Value] = ("aerial", y);
            aerial.Needs[y.Value] = ("s2", x);
            s.Request("s2", x, BakeLane.Camera);
            WaitFor(() => s.IsIdle, "idle");
            Assert.True(s.IsFailed("s2", x), "cycle detected");
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void SchedulePauseGroupCancelsAndHolds()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var s2 = new FakeLayer("s2", "worldcover") { Gate = new ManualResetEventSlim(false) };
            var aerial = new FakeLayer("aerial", "aerials", 11, 18);
            using var s = new BakeScheduler([s2, aerial], cache, null, Fast(workers: 2));
            var running = new PageKey(0, 9, 0, 0);
            var waiting = new PageKey(0, 9, 1, 0);
            s.Request("s2", running, BakeLane.Camera);
            Assert.True(s2.Started.Wait(5000));
            s.Request("s2", waiting, BakeLane.External);

            s.PauseGroup("worldcover");
            Assert.True(s.WaitGroupIdle("worldcover", TimeSpan.FromSeconds(5)), "the running bake was cancelled");
            Assert.False(s.IsPending("s2", waiting), "waiting bakes dropped");
            Assert.False(s.Request("s2", waiting, BakeLane.Camera), "refused while paused");
            Assert.False(cache.Contains("s2", running), "a cancelled bake writes nothing");
            Assert.True(s.Request("aerial", new PageKey(0, 12, 0, 0), BakeLane.Camera), "other groups carry on");

            // A dependency bake of the paused group run by another group's job is refused too (transient).
            var fine = new PageKey(0, 13, 0, 0);
            aerial.Needs[fine.Value] = ("s2", fine.AncestorAt(9));
            s.Request("aerial", fine, BakeLane.Camera);
            WaitFor(() => !s.IsPending("aerial", fine) || s.CountersFor("aerial").Retried > 0, "dependency refused");
            Assert.False(cache.Contains("s2", fine.AncestorAt(9)));

            s.ResumeGroup("worldcover");
            s2.Gate.Set();
            Assert.True(s.Request("s2", waiting, BakeLane.Camera));
            WaitFor(() => s.IsIdle, "idle");
            Assert.True(cache.Contains("s2", waiting));
        }
        finally { Cleanup(root); }
    }
}

using System.Diagnostics;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Tests;

public static class ResidencyTests
{
    /// <summary>Runs frames until <paramref name="done"/> or a frame limit; checks per-frame invariants on the way.</summary>
    private static int RunFrames(ResidencyManager rm, Func<WantedSet> wanted, Func<bool> done, int maxFrames = 2000,
        Action<FrameUpdate>? check = null)
    {
        var sw = Stopwatch.StartNew();
        for (int frame = 0; frame < maxFrames; frame++)
        {
            var update = rm.Update(wanted());
            Assert.AtMost(rm.Settings.UploadBudgetPerFrame, update.Uploads.Count, "upload budget");
            foreach (var u in update.Uploads)
            {
                Assert.Equal(u.Key.Value, SyntheticSource.KeyIn(u.Page.Rgba), "upload carries its own page");
                Assert.True(rm.TryGetResident(u.Key, out int slot, out _) && slot == u.Slot, "upload slot is the resident slot");
                u.Page.Release();
            }
            check?.Invoke(update);
            if (done()) return frame + 1;
            Thread.Sleep(1); // a "frame" of wall time for the IO workers
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), "timed out");
        }
        Assert.Fail($"condition not reached in {maxFrames} frames");
        return -1;
    }

    private static bool AllResident(ResidencyManager rm, WantedSet wanted)
    {
        foreach (var (k, _) in wanted) if (!rm.Pool.IsResident(k) && !rm.IsKnownMissing(k)) return false;
        return true;
    }

    [Test]
    public static void StreamsTheWantedSetWithinBudget()
    {
        var source = new SyntheticSource(18);
        var settings = new ResidencySettings { SlotCount = 2048, UploadBudgetPerFrame = 8, PinnedMaxLevel = 2 };
        // One worker, so completion order is exactly priority order and the pinned-first check is deterministic.
        using var rm = new ResidencyManager(source, new PageLoader(source, 1), settings, ownsLoader: true);
        rm.PinCoarseLevels();
        Assert.Equal(6 * (1 + 4 + 16), rm.PinnedTargetCount);

        var wanted = new WantedSet();
        PageSelector.SelectFromCamera(SelectionTests.CameraAbove(SelectionTests.Starbase, 50), new SelectionSettings(), source, wanted);
        int needed = wanted.Count + rm.PinnedTargetCount;
        int frames = RunFrames(rm, () => wanted, () => rm.PinnedComplete && AllResident(rm, wanted));
        Assert.True(frames >= needed / 8, $"{needed} pages cannot arrive in {frames} frames at 8 per frame");
        Assert.True(rm.PinnedComplete);

        // Pinned pages arrived before any camera page: every L0..L2 page has an upload frame no later than any finer one.
        long latestPinned = 0, earliestOther = long.MaxValue;
        foreach (var (k, _) in wanted)
        {
            rm.TryGetResident(k, out _, out long up);
            if (k.Level <= 2) latestPinned = Math.Max(latestPinned, up);
            else earliestOther = Math.Min(earliestOther, up);
        }
        Assert.True(latestPinned <= earliestOther, $"pinned done at frame {latestPinned}, first detail at {earliestOther}");

        // Once streamed, nothing else happens while the camera holds still.
        var idle = rm.Update(wanted);
        Assert.Equal((0, 0), (idle.Uploads.Count, idle.NewRequests));
    }

    /// <summary>While pages stream in, the page table never has a hole once the pinned levels are resident.</summary>
    [Test]
    public static void NoHolesWhileStreaming()
    {
        var source = new SyntheticSource(18);
        var settings = new ResidencySettings { SlotCount = 4096, UploadBudgetPerFrame = 16, PinnedMaxLevel = 4 };
        using var rm = new ResidencyManager(source, new PageLoader(source, 2), settings, ownsLoader: true);
        rm.PinCoarseLevels();
        RunFrames(rm, () => new WantedSet(), () => rm.PinnedComplete);

        var wanted = new WantedSet();
        PageSelector.SelectFromCamera(SelectionTests.CameraAbove(SelectionTests.Starbase, 30), new SelectionSettings { MaxPages = 2000 }, source, wanted);
        CubeMap.DirectionToFaceUv(SelectionTests.Starbase, out double u, out double v);
        var table = new uint[64 * 64];
        RunFrames(rm, () => wanted, () => AllResident(rm, wanted), check: _ =>
        {
            foreach (int level in new[] { 6, 12, 18 })
            {
                var window = PageTableWindow.CenteredOn(3, level, u, v, 64);
                PageTableBuilder.Build(rm, window, table, rm.Frame, 8);
                foreach (uint e in table) Assert.True(new PageTableEntry(e).IsValid, $"hole at L{level}");
            }
        });

        // At the end, the nadir entry at L18 is served by an L18 page.
        var final = PageTableBuilder.Resolve(rm, PageKey.FromDirection(SelectionTests.Starbase, 18));
        Assert.Equal(18, final.Level);
    }

    /// <summary>A small pool, a camera hopping between two places: eviction keeps up, pins survive, slots stay unique.</summary>
    [Test]
    public static void EvictsUnderPressure()
    {
        var source = new SyntheticSource(16);
        var settings = new ResidencySettings
        {
            SlotCount = 400, UploadBudgetPerFrame = 32, PinnedMaxLevel = 2, HysteresisFrames = 2, CancelAfterFrames = 2,
        };
        using var rm = new ResidencyManager(source, new PageLoader(source, 2), settings, ownsLoader: true);
        rm.PinCoarseLevels();
        var selection = new SelectionSettings { MaxPages = 250 };
        var places = new[] { SelectionTests.Starbase, CubeMap.LatLonToDirection(48.85, 2.35), CubeMap.LatLonToDirection(-33.9, 151.2) };
        int evictions = 0;
        foreach (var place in places.Concat(places))
        {
            var wanted = new WantedSet();
            PageSelector.SelectFromCamera(SelectionTests.CameraAbove(place, 100), selection, source, wanted);
            RunFrames(rm, () => wanted, () => AllResident(rm, wanted), check: u =>
            {
                evictions += u.Evictions.Count;
                foreach (var e in u.Evictions) Assert.True(e.Key.Level > 2, $"pinned {e.Key} evicted");
            });
        }
        Assert.True(evictions > 0, "the pool was too big to test eviction");
        Assert.Equal(126, rm.Pool.PinnedCount);

        var seen = new HashSet<ulong>();
        for (int s = 0; s < rm.Pool.SlotCount; s++)
            if (rm.Pool.KeyInSlot(s) is { } k) Assert.True(seen.Add(k.Value), $"{k} in two slots");
    }

    /// <summary>
    /// The shipped defaults, end to end: the camera budget is derived from the pool, so 100 m over Starbase
    /// streams down to L18 at the nadir with nothing held back and nothing over capacity.
    /// </summary>
    [Test]
    public static void DefaultSettingsStreamTheCameraSelection()
    {
        var source = new SyntheticSource(18);
        var log = new List<string>();
        var settings = new ResidencySettings { Log = log.Add };
        using var rm = new ResidencyManager(source, new PageLoader(source, 4), settings, ownsLoader: true);
        rm.PinCoarseLevels();
        Assert.Equal(6 * (1 + 4 + 16 + 64), rm.PinnedTargetCount, "full-coverage L0..L3 fits the default pin budget");
        Assert.True(log.Count == 1 && log[0].Contains("stops at L3"), string.Join(" | ", log));
        Assert.Equal(settings.SlotCount - rm.PinnedTargetCount - settings.ReserveSlots, rm.CameraPageBudget);

        var selection = rm.FitSelection(new SelectionSettings());
        var wanted = new WantedSet();
        PageSelector.SelectFromCamera(SelectionTests.CameraAbove(SelectionTests.Starbase, 100), selection, source, wanted);
        int deferred = 0, overCapacity = 0;
        RunFrames(rm, () => wanted, () => rm.PinnedComplete && AllResident(rm, wanted), check: u =>
        {
            deferred += u.Deferred;
            overCapacity += u.OverCapacity;
        });
        Assert.Equal(0, deferred, "no page was held back");
        Assert.Equal(0, overCapacity, "the selection fits the pool");
        Assert.True(rm.Pool.IsResident(PageKey.FromDirection(SelectionTests.Starbase, 18)), "nadir at L18");
    }

    /// <summary>
    /// More wanted pages than slots (the old 1024-slot default with an unclamped 640-page budget): the pool keeps
    /// the most important pages, so the finest pages under the camera are resident and the least visible are
    /// not, and a new place still streams in rather than stalling behind pages that never fit.
    /// </summary>
    [Test]
    public static void OverloadKeepsTheMostImportantPages()
    {
        var source = new SyntheticSource(18);
        var settings = new ResidencySettings { SlotCount = 1024, HysteresisFrames = 30 };
        using var rm = new ResidencyManager(source, new PageLoader(source, 4), settings, ownsLoader: true);
        rm.PinCoarseLevels();
        Assert.Equal(510, rm.PinnedTargetCount);
        var selection = new SelectionSettings { MaxPages = 640 }; // deliberately not FitSelection'd

        foreach (var place in new[] { SelectionTests.Starbase, CubeMap.LatLonToDirection(48.85, 2.35) })
        {
            var wanted = new WantedSet();
            PageSelector.SelectFromCamera(SelectionTests.CameraAbove(place, 100), selection, source, wanted);
            int unpinned = 0;
            foreach (var (k, _) in wanted) if (k.Level > 3) unpinned++;
            Assert.True(unpinned > rm.StreamingCapacity, $"the test needs an overload ({unpinned} wanted, {rm.StreamingCapacity} slots)");

            int lastOver = 0, lastDeferred = 0;
            // The finest page the selection wants under the camera (L18 at Starbase; the budget cut may stop
            // higher elsewhere).
            var nadir = PageKey.FromDirection(place, 0);
            for (int level = 18; level > 0; level--)
                if (wanted.Contains(PageKey.FromDirection(place, level))) { nadir = PageKey.FromDirection(place, level); break; }
            Assert.True(nadir.Level >= 16, $"nadir wanted at L{nadir.Level}");
            RunFrames(rm, () => wanted, () => ResidentWanted(rm, wanted) == rm.StreamingCapacity && rm.Pool.IsResident(nadir),
                maxFrames: 1000, check: u => { lastOver = u.OverCapacity; lastDeferred = u.Deferred; });
            Assert.True(lastOver > 0, "pages beyond the capacity are not requested");
            Assert.Equal(0, lastDeferred, "nothing is held back once settled");

            // The resident set is exactly the most important wanted pages: every resident unpinned wanted page
            // ranks above every non-resident one.
            var resident = new List<PagePriority>();
            var absent = new List<PagePriority>();
            foreach (var (k, p) in wanted)
            {
                if (k.Level <= 3) continue;
                (rm.Pool.IsResident(k) ? resident : absent).Add(p);
            }
            var worstResident = resident.Aggregate((a, b) => PagePriority.CompareImportance(a, b) >= 0 ? a : b);
            var bestAbsent = absent.Aggregate((a, b) => PagePriority.CompareImportance(a, b) <= 0 ? a : b);
            Assert.True(PagePriority.CompareImportance(worstResident, bestAbsent) <= 0,
                $"worst resident {worstResident} ranks above best absent {bestAbsent}");
            for (int level = 0; level <= nadir.Level; level++)
                Assert.True(rm.Pool.IsResident(nadir.AncestorAt(level)), $"nadir chain resident at L{level}");
        }
    }

    private static int ResidentWanted(ResidencyManager rm, WantedSet wanted)
    {
        int n = 0;
        foreach (var (k, _) in wanted) if (k.Level > 3 && rm.Pool.IsResident(k)) n++;
        return n;
    }

    /// <summary>The camera budget follows the pool; FitSelection clamps it and does not allocate when unchanged.</summary>
    [Test]
    public static void SelectionBudgetFollowsThePool()
    {
        var source = new SyntheticSource(18);
        var settings = new ResidencySettings { SlotCount = 1024, ReserveSlots = 100 };
        using var rm = new ResidencyManager(source, new PageLoader(source, 1), settings, ownsLoader: true);
        Assert.Equal(1024 - 100, rm.CameraPageBudget);
        rm.PinCoarseLevels();
        Assert.Equal(1024 - 510 - 100, rm.CameraPageBudget, "pinned pages count before they arrive");

        var selection = new SelectionSettings { MaxPages = 640 };
        var fitted = rm.FitSelection(selection);
        Assert.Equal(414, fitted.MaxPages);
        Assert.True(ReferenceEquals(fitted, rm.FitSelection(selection)), "cached");
        var small = new SelectionSettings { MaxPages = 300 };
        Assert.True(ReferenceEquals(small, rm.FitSelection(small)), "already within budget: unchanged");

        // A referenced unpinned page takes its slot out of the budget.
        var wanted = new WantedSet();
        var key = new PageKey(2, 9, 1, 1);
        wanted.Add(key, PagePriority.Now(9, 1));
        RunFrames(rm, () => wanted, () => rm.PinnedComplete && rm.Pool.IsResident(key));
        rm.AddRef(key);
        Assert.Equal(413, rm.CameraPageBudget);
        rm.Release(key);
        Assert.Equal(414, rm.CameraPageBudget);
    }

    /// <summary>
    /// A regional layer (no L0..L4) pins its coarsest data level, so its coverage has no holes; a layer whose
    /// coarsest level is too large for the pin budget pins nothing and says so.
    /// </summary>
    [Test]
    public static void PinsTheCoarsestDataLevelOfARegionalLayer()
    {
        var box = PageKey.FromDirection(SelectionTests.Starbase, 10);
        var regional = new PrunedSource(new SyntheticSource(18, k => k.Level >= 11 && box.IsAncestorOrSelfOf(k)),
            k => k.IsAncestorOrSelfOf(box) || box.IsAncestorOrSelfOf(k));
        using (var rm = new ResidencyManager(regional, new PageLoader(regional, 1), new ResidencySettings(), ownsLoader: true))
        {
            rm.PinCoarseLevels();
            Assert.Equal(4, rm.PinnedTargetCount, "the four L11 pages under the L10 box");
            RunFrames(rm, () => new WantedSet(), () => rm.PinnedComplete);
            for (int i = 0; i < 4; i++) Assert.True(rm.Pool.IsPinned(box.Child(i)));
            Assert.True(regional.MayHaveDataCalls < 200, $"the search is pruned ({regional.MayHaveDataCalls} probes)");
        }
        using (var rm = new ResidencyManager(regional, new PageLoader(regional, 1), new ResidencySettings { PinCoarsestDataLevel = false }, ownsLoader: true))
        {
            rm.PinCoarseLevels();
            Assert.Equal(0, rm.PinnedTargetCount);
        }

        var log = new List<string>();
        var global = new SyntheticSource(10, k => k.Level >= 5); // full coverage from L5: 6144 pages
        using (var rm = new ResidencyManager(global, new PageLoader(global, 1), new ResidencySettings { SlotCount = 1024, Log = log.Add }, ownsLoader: true))
        {
            rm.PinCoarseLevels();
            Assert.Equal(0, rm.PinnedTargetCount);
            Assert.True(log.Count == 1 && log[0].Contains("nothing pinned") && log[0].Contains("L5"), string.Join(" | ", log));
        }
    }

    /// <summary>A source whose MayHaveData is narrowed by a predicate (SyntheticSource answers by level only).</summary>
    private sealed class PrunedSource(SyntheticSource inner, Func<PageKey, bool> mayHaveData) : IPageSource
    {
        public int MayHaveDataCalls;
        public bool HasPage(PageKey key) => inner.HasPage(key);
        public bool MayHaveData(PageKey key)
        {
            MayHaveDataCalls++;
            return inner.MayHaveData(key) && mayHaveData(key);
        }
        public PageLoadStatus Load(PageKey key, Span<byte> rgba) => inner.Load(key, rgba);
    }

    [Test]
    public static void MissingPagesAreNotRequestedAgain()
    {
        // HasPage says yes but Load says Missing for x = 1: one request, then negative-cached.
        var source = new FlakySource(new SyntheticSource(10, k => !(k.Level == 10 && k.X == 2)));
        var settings = new ResidencySettings { SlotCount = 64, PinnedMaxLevel = -1 };
        using var rm = new ResidencyManager(source, new PageLoader(source, 1), settings, ownsLoader: true);
        var wanted = new WantedSet();
        for (int x = 0; x < 4; x++) wanted.Add(new PageKey(0, 10, x, 0), PagePriority.Now(10, 1));

        RunFrames(rm, () => wanted, () => AllResident(rm, wanted));
        Assert.True(rm.IsKnownMissing(new PageKey(0, 10, 1, 0)), "load said missing");
        Assert.True(rm.IsKnownMissing(new PageKey(0, 10, 2, 0)), "catalog said missing");
        int loads = source.Inner.LoadCount;
        for (int i = 0; i < 20; i++) rm.Update(wanted);
        Assert.Equal(loads, source.Inner.LoadCount, "no further loads");
        Assert.Equal(3, loads, "x=2 was never loaded: the catalog already knew");
    }

    /// <summary>Requests that stop being wanted are cancelled after the debounce, and never uploaded.</summary>
    [Test]
    public static void StaleRequestsAreCancelled()
    {
        var source = new SyntheticSource(12) { Gate = new ManualResetEventSlim(false) };
        var settings = new ResidencySettings { SlotCount = 256, PinnedMaxLevel = -1, CancelAfterFrames = 3 };
        using var loader = new PageLoader(source, 1);
        using var rm = new ResidencyManager(source, loader, settings);
        var wanted = new WantedSet();
        for (int x = 0; x < 30; x++) wanted.Add(new PageKey(1, 12, x, 5), PagePriority.Now(12, 0));
        Assert.Equal(30, rm.Update(wanted).NewRequests);
        Assert.Equal(30, rm.OutstandingCount);

        var empty = new WantedSet();
        int cancelled = 0;
        for (int i = 0; i < 3; i++) cancelled += rm.Update(empty).Cancelled;
        Assert.Equal(0, cancelled, "debounced");
        cancelled += rm.Update(empty).Cancelled;
        Assert.Equal(30, cancelled);
        Assert.Equal(0, rm.OutstandingCount);

        source.Gate.Set();
        Thread.Sleep(100);
        for (int i = 0; i < 5; i++) Assert.Equal(0, rm.Update(empty).Uploads.Count);
        Assert.True(source.LoadCount <= 1, "at most the in-flight request was read");
    }

    [Test]
    public static void OutstandingRequestsAreBounded()
    {
        var source = new SyntheticSource(12) { Gate = new ManualResetEventSlim(false) };
        var settings = new ResidencySettings { SlotCount = 256, PinnedMaxLevel = -1, MaxOutstandingRequests = 10 };
        using var rm = new ResidencyManager(source, new PageLoader(source, 1), settings, ownsLoader: true);
        var wanted = new WantedSet();
        for (int x = 0; x < 50; x++) wanted.Add(new PageKey(1, 12, x, 5), new PagePriority(0, 12, x));
        rm.Update(wanted);
        Assert.Equal(10, rm.OutstandingCount);
        source.Gate.Set();
        RunFrames(rm, () => wanted, () => AllResident(rm, wanted));
        // The most urgent (largest error) pages were requested first.
        Assert.True(source.LoadOrder.Take(10).All(k => k.X >= 40), string.Join(" ", source.LoadOrder.Take(10)));
    }

    [Test]
    public static void ReferencedPagesSurvive()
    {
        var source = new SyntheticSource(12);
        var settings = new ResidencySettings { SlotCount = 4, PinnedMaxLevel = -1, HysteresisFrames = 0, UploadBudgetPerFrame = 4 };
        using var rm = new ResidencyManager(source, new PageLoader(source, 1), settings, ownsLoader: true);
        var first = new WantedSet();
        for (int x = 0; x < 4; x++) first.Add(new PageKey(1, 12, x, 0), PagePriority.Now(12, 0));
        RunFrames(rm, () => first, () => AllResident(rm, first));
        var held = new PageKey(1, 12, 2, 0);
        Assert.True(rm.AddRef(held));

        var second = new WantedSet();
        for (int x = 10; x < 13; x++) second.Add(new PageKey(1, 12, x, 0), PagePriority.Now(12, 0));
        RunFrames(rm, () => second, () => AllResident(rm, second));
        Assert.True(rm.Pool.IsResident(held), "referenced page kept");
        Assert.True(rm.Release(held));
    }

    /// <summary>Wraps a source so that Load reports Missing for x = 1 although HasPage says the page exists.</summary>
    private sealed class FlakySource(SyntheticSource inner) : IPageSource
    {
        public SyntheticSource Inner { get; } = inner;
        public bool HasPage(PageKey key) => Inner.HasPage(key);
        public bool MayHaveData(PageKey key) => Inner.MayHaveData(key);
        public PageLoadStatus Load(PageKey key, Span<byte> rgba)
        {
            var status = Inner.Load(key, rgba);
            return key.X == 1 ? PageLoadStatus.Missing : status;
        }
    }
}

using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Tests;

/// <summary>Research 07 §7.1: PrefetchSet, PrefetchMerger, the budget floor and the residency prefetch lane.</summary>
public static class PrefetchTests
{
    private static readonly Vec3d Starbase = SelectionTests.Starbase;

    private static PrefetchRequest Landing(Vec3d dir, double texel, double seconds, double radius) =>
        new(new ExternalRequest(dir, texel, seconds, radius), PrefetchKind.Landing);

    [Test]
    public static void SetHasAbsoluteNeedTimesAndAncestors()
    {
        var settings = new SelectionSettings();
        var set = PrefetchSet.Build([Landing(Starbase, 0.3, 40, 0)], referenceTime: 1000, settings, catalog: null, maxPages: 10_000);
        var main = PageKey.FromDirection(Starbase, MainLevel(set));
        Assert.True(main.Level >= 17, $"0.3 m texels at L{main.Level}");
        // The main page and every ancestor down to L0, all due at 1040.
        Assert.Equal(main.Level + 1, set.Count);
        foreach (var e in set.Entries)
        {
            Assert.Near(1040, e.NeedTime, 1e-9);
            Assert.True(e.Key.IsAncestorOrSelfOf(main), $"{e.Key} is not on the path to {main}");
            Assert.Equal(e.Key.Level, (int)e.Level);
            Assert.Equal(1f, e.Proximity);
        }
        // Sorted coarse first within the same need time.
        for (int i = 1; i < set.Count; i++) Assert.True(set.Entries[i - 1].Level < set.Entries[i].Level);
        Assert.Equal(1000.0, set.ReferenceTime);
    }

    private static int MainLevel(PrefetchSet set)
    {
        int max = -1;
        foreach (var e in set.Entries) max = Math.Max(max, e.Level);
        return max;
    }

    [Test]
    public static void WalksUpToPagesThatExist()
    {
        // Data only down to L14: a 0.3 m request (about L18) lands on the L14 page.
        var source = new SyntheticSource(maxLevel: 14);
        var set = PrefetchSet.Build([Landing(Starbase, 0.3, 5, 200)], 0, new SelectionSettings(), source, 10_000);
        Assert.Equal(14, MainLevel(set));
        foreach (var e in set.Entries) Assert.True(source.HasPage(e.Key));
    }

    [Test]
    public static void ProximityFallsTowardsTheRim()
    {
        var set = PrefetchSet.Build([Landing(Starbase, 2.0, 10, 3000)], 0, new SelectionSettings(), null, 10_000);
        int level = MainLevel(set);
        var centre = PageKey.FromDirection(Starbase, level);
        float centreProx = -1, minProx = 2;
        int sameLevel = 0;
        foreach (var e in set.Entries)
        {
            if (e.Level != level) continue;
            sameLevel++;
            if (e.Key == centre) centreProx = e.Proximity;
            minProx = Math.Min(minProx, e.Proximity);
        }
        Assert.True(sameLevel > 9, $"footprint has only {sameLevel} pages");
        Assert.Equal(1f, centreProx);
        Assert.True(minProx < 0.6f, $"rim proximity {minProx}");
        Assert.True(minProx >= 0f);
    }

    [Test]
    public static void CapCutsCoarseFirstThenByNeedAndStaysClosedUnderAncestors()
    {
        var far = CubeMap.LatLonToDirection(26.3, -97.5);
        PrefetchRequest[] requests =
        [
            Landing(Starbase, 0.5, 60, 600),
            Landing(far, 0.5, 10, 600),
        ];
        var full = PrefetchSet.Build(requests, 0, new SelectionSettings(), null, 100_000);
        var cut = PrefetchSet.Build(requests, 0, new SelectionSettings(), null, 150);
        Assert.Equal(150, cut.Count);
        Assert.Equal(full.Count, cut.PlannedPages);
        // Everything coarser than the coarsest dropped level is kept.
        var kept = new HashSet<ulong>();
        foreach (var e in cut.Entries) kept.Add(e.Key.Value);
        int coarsestDropped = int.MaxValue;
        foreach (var e in full.Entries) if (!kept.Contains(e.Key.Value)) coarsestDropped = Math.Min(coarsestDropped, e.Level);
        foreach (var e in full.Entries) if (e.Level < coarsestDropped) Assert.True(kept.Contains(e.Key.Value));
        // Closed under ancestors.
        foreach (var e in cut.Entries)
            if (e.Level > 0) Assert.True(kept.Contains(e.Key.Parent.Value), $"{e.Key} kept without its parent");
        // At the cut level the sooner request won.
        foreach (var e in cut.Entries)
            if (e.Level == coarsestDropped) Assert.Near(10, e.NeedTime, 1e-9);
    }

    [Test]
    public static void BuildIsDeterministicAndSafeFromTwoThreads()
    {
        PrefetchRequest[] requests =
        [
            Landing(Starbase, 0.3, 20, 400),
            Landing(CubeMap.LatLonToDirection(26.0, -97.3), 5, 5, 8000),
            new(new ExternalRequest(CubeMap.LatLonToDirection(26.2, -96.0), 50, 1, 20_000), PrefetchKind.Track),
        ];
        var source = new SyntheticSource(18);
        string Signature(PrefetchSet s) => string.Join(";", s.Entries.ToArray().Select(e => $"{e.Key.Value:x}:{e.NeedTime}:{e.Proximity}"));
        string reference = Signature(PrefetchSet.Build(requests, 7, new SelectionSettings(), source, 400));
        var results = new string[8];
        Parallel.For(0, results.Length, i => results[i] = Signature(PrefetchSet.Build(requests, 7, new SelectionSettings(), source, 400)));
        foreach (var r in results) Assert.Equal(reference, r);
    }

    [Test]
    public static void MalformedRequestsAreCountedNotThrown()
    {
        var set = PrefetchSet.Build(
            [Landing(new Vec3d(double.NaN, 0, 0), 1, 1, 0), Landing(Starbase, -1, 1, 0), Landing(Starbase, 1, 1, 0)],
            0, new SelectionSettings(), null, 1000);
        Assert.Equal(2, set.RejectedRequests);
        Assert.True(set.Count > 0);
    }

    // ---- Merger ----

    private static PrefetchSet OneEntrySet(PageKey key, double need, long sequence = 1, float proximity = 1)
    {
        // A set holding exactly one page: request it at its own level with no footprint, no catalog ancestors.
        var source = new SyntheticSource(18, k => k == key);
        var dir = PageGeometry.GetBounds(key).CentreDirection;
        double texel = CubeMap.TexelSize(key.Level, 0.5, 0.5) * 0.999;
        var set = PrefetchSet.Build([Landing(dir, texel, need, 0)], 0, new SelectionSettings(), source, 1000, sequence: sequence);
        Assert.Equal(1, set.Count);
        return set;
    }

    [Test]
    public static void SlackUsesSimSpeedAndLatency()
    {
        var merger = new PrefetchMerger();
        var key = PageKey.FromDirection(Starbase, 16);
        var e = new PrefetchEntry(key, NeedTime: 100, Level: 16, Proximity: 1, PrefetchKind.Landing);
        Assert.True(merger.TryPriority(e, nowSim: 60, simSpeed: 4, latency: 0.5, maxPixelsPerTexel: 1, out var p, out bool inLead));
        Assert.Near(40.0 / 4 - 0.5, p.DueSeconds, 1e-9);
        Assert.True(inLead);
        Assert.True(p.ScreenError < 1f);
        // Due already: clamped to 0.
        Assert.True(merger.TryPriority(e, 100.5, 1, 0.5, 1, out p, out _));
        Assert.Equal(0.0, p.DueSeconds);
    }

    [Test]
    public static void LeadSkipsFinePagesButNeverCoarseOnes()
    {
        var merger = new PrefetchMerger();
        var fine = new PrefetchEntry(PageKey.FromDirection(Starbase, 15), 1000, 15, 1, PrefetchKind.Track);
        var coarse = new PrefetchEntry(PageKey.FromDirection(Starbase, 12), 1000, 12, 1, PrefetchKind.Track);
        Assert.False(merger.TryPriority(fine, 0, 1, 0, 1, out _, out bool fineIn));
        Assert.False(fineIn);
        Assert.True(merger.TryPriority(coarse, 0, 1, 0, 1, out var p, out bool coarseIn));
        Assert.False(coarseIn); // wanted, but does not count towards the floor
        Assert.Near(1000, p.DueSeconds, 1e-9);
    }

    [Test]
    public static void StaleEntriesAreDropped()
    {
        var merger = new PrefetchMerger();
        var e = new PrefetchEntry(PageKey.FromDirection(Starbase, 15), 100, 15, 1, PrefetchKind.Landing);
        Assert.True(merger.TryPriority(e, 101.9, 1, 0, 1, out _, out _));
        Assert.False(merger.TryPriority(e, 102.1, 1, 0, 1, out _, out _));
    }

    [Test]
    public static void KeepAliveHoldsDroppedPagesForThreeSeconds()
    {
        var merger = new PrefetchMerger();
        var a = PageKey.FromDirection(Starbase, 16);
        var b = PageKey.FromDirection(CubeMap.LatLonToDirection(26.1, -97.2), 16);
        var setA = OneEntrySet(a, 50, 1);
        var setB = OneEntrySet(b, 50, 2);

        var wanted = new WantedSet();
        merger.AddTo(wanted, new PrefetchInput(setA, 0, 1, 10.0), 0.5, 1, 1000);
        Assert.True(wanted.Contains(a));

        foreach (double t in new[] { 10.5, 12.9 })
        {
            wanted.Clear();
            merger.AddTo(wanted, new PrefetchInput(setB, t - 10, 1, t), 0.5, 1, 1000);
            Assert.True(wanted.Contains(b));
            Assert.True(wanted.Contains(a), $"page from the old plan dropped at {t - 10:F1} s");
            Assert.Equal(1, merger.LastKeptAlive);
        }
        wanted.Clear();
        merger.AddTo(wanted, new PrefetchInput(setB, 3.2, 1, 13.2), 0.5, 1, 1000);
        Assert.False(wanted.Contains(a));
        Assert.True(wanted.Contains(b));
    }

    [Test]
    public static void CameraWinsTiesAndKeepsItsPriority()
    {
        var merger = new PrefetchMerger();
        var key = PageKey.FromDirection(Starbase, 16);
        var set = OneEntrySet(key, 0.1);
        var wanted = new WantedSet();
        var camera = PagePriority.Now(16, 1.2f);
        wanted.Add(key, camera);
        merger.AddTo(wanted, new PrefetchInput(set, 0, 1, 0), 0, 1, 1000);
        Assert.True(wanted.TryGetPriority(key, out var p));
        Assert.Equal(camera, p);
        // In the same due bucket, at the same level, a camera leaf at the threshold sorts before the prefetch page.
        Assert.True(merger.TryPriority(set.Entries[0], 0, 1, 0, 1, out var pre, out _));
        Assert.True(PagePriority.Now(16, 1f) < pre);
    }

    [Test]
    public static void FloorRampsAtThirtyTwoPagesPerSecondAndDropsWithoutAPlan()
    {
        var merger = new PrefetchMerger();
        var set = PrefetchSet.Build([Landing(Starbase, 0.3, 30, 800)], 0, new SelectionSettings { MaxFootprintPages = 256 }, null, 10_000);
        Assert.True(set.Count > 200, $"set too small for the test: {set.Count}");
        int capacity = 1000; // ceiling 350
        var wanted = new WantedSet();
        double wall = 0;
        merger.AddTo(wanted, new PrefetchInput(set, 0, 1, wall), 0, 1, capacity);
        Assert.Equal(0, merger.Floor);
        for (int i = 1; i <= 20; i++)
        {
            wall = i * 0.25;
            wanted.Clear();
            merger.AddTo(wanted, new PrefetchInput(set, wall, 1, wall), 0, 1, capacity);
            int expected = (int)Math.Round(Math.Min(32 * wall, Math.Min(350, merger.LastWithinLead)));
            Assert.True(Math.Abs(merger.Floor - expected) <= 1, $"floor {merger.Floor} at {wall} s, expected {expected}");
        }
        Assert.Equal(1000 - 64 - merger.Floor, merger.CameraBudget(capacity));
        wanted.Clear();
        merger.AddTo(wanted, PrefetchInput.None(wall + 0.1), 0, 1, capacity);
        Assert.Equal(0, merger.Floor);
        Assert.Equal(1000 - 64, merger.CameraBudget(capacity));
    }

    [Test]
    public static void FloorNeverExceedsTheShare()
    {
        var merger = new PrefetchMerger(new PrefetchSettings { FloorRampPagesPerSecond = 1e9 });
        var set = PrefetchSet.Build([Landing(Starbase, 0.3, 30, 3000)], 0, new SelectionSettings { MaxFootprintPages = 256 }, null, 10_000);
        var wanted = new WantedSet();
        merger.AddTo(wanted, new PrefetchInput(set, 0, 1, 0), 0, 1, 400);
        merger.AddTo(wanted, new PrefetchInput(set, 0, 1, 1), 0, 1, 400);
        Assert.Equal(140, merger.Floor);
    }

    // ---- Residency lane ----

    [Test]
    public static void PrefetchLaneIsCappedAndCameraPagesGetThrough()
    {
        var source = new SyntheticSource(18) { Gate = new ManualResetEventSlim(false) };
        var settings = new ResidencySettings { SlotCount = 4096, PinnedMaxLevel = -1, PinCoarsestDataLevel = false };
        using var rm = new ResidencyManager(source, new PageLoader(source, 1, capacity: 4096), settings, ownsLoader: true);
        try
        {
            var wanted = new WantedSet();
            var keys = Keys(16, 350);
            for (int i = 0; i < 300; i++) wanted.Add(keys[i], new PagePriority(5 + i * 0.1, 16, 0.5f));
            rm.Update(wanted);
            Assert.Equal(128, rm.PrefetchOutstandingCount);
            Assert.Equal(128, rm.OutstandingCount);

            for (int i = 300; i < 350; i++) wanted.Add(keys[i], PagePriority.Now(16, 2f));
            var update = rm.Update(wanted);
            Assert.Equal(178, rm.OutstandingCount);
            for (int i = 300; i < 350; i++) Assert.True(rm.Pool.IsResident(keys[i]) || IsOutstanding(rm, keys[i]), $"camera page {i} not requested");
            Assert.Equal(0, update.PrefetchDisplaced);
        }
        finally
        {
            source.Gate.Set();
        }
    }

    [Test]
    public static void CameraPagesCancelTheLeastUrgentPrefetchWhenFull()
    {
        var source = new SyntheticSource(18) { Gate = new ManualResetEventSlim(false) };
        var settings = new ResidencySettings
        {
            SlotCount = 4096, PinnedMaxLevel = -1, PinCoarsestDataLevel = false, MaxPrefetchOutstanding = 256,
        };
        using var rm = new ResidencyManager(source, new PageLoader(source, 1, capacity: 4096), settings, ownsLoader: true);
        try
        {
            var wanted = new WantedSet();
            var keys = Keys(16, 350);
            for (int i = 0; i < 300; i++) wanted.Add(keys[i], new PagePriority(5 + i * 0.5, 16, 0.5f));
            rm.Update(wanted);
            Assert.Equal(256, rm.OutstandingCount);

            for (int i = 300; i < 350; i++) wanted.Add(keys[i], PagePriority.Now(16, 2f));
            var update = rm.Update(wanted);
            Assert.Equal(50, update.PrefetchDisplaced);
            Assert.Equal(256, rm.OutstandingCount);
            for (int i = 300; i < 350; i++) Assert.True(IsOutstanding(rm, keys[i]), $"camera page {i} not requested");
            // The cancelled ones are the least urgent of those that were outstanding (206..255 by due time).
            for (int i = 206; i < 256; i++) Assert.False(IsOutstanding(rm, keys[i]), $"prefetch {i} should have been cancelled");
            for (int i = 0; i < 206; i++) Assert.True(IsOutstanding(rm, keys[i]), $"prefetch {i} should still be outstanding");
        }
        finally
        {
            source.Gate.Set();
        }
    }

    private static bool IsOutstanding(ResidencyManager rm, PageKey key) => rm.IsRequestOutstanding(key);

    private static PageKey[] Keys(int level, int count)
    {
        var start = PageKey.FromDirection(Starbase, level);
        var keys = new PageKey[count];
        for (int i = 0; i < count; i++) keys[i] = new PageKey(start.Face, level, start.X + i % 40, start.Y + i / 40);
        return keys;
    }

    [Test]
    public static void LatencyEstimateTracksRequestToUpload()
    {
        double now = 0;
        var source = new SyntheticSource(18) { Gate = new ManualResetEventSlim(false) };
        var settings = new ResidencySettings
        {
            SlotCount = 512, PinnedMaxLevel = -1, PinCoarsestDataLevel = false, WallClock = () => Volatile.Read(ref now),
            InitialLatencySeconds = 0.5,
        };
        using var rm = new ResidencyManager(source, new PageLoader(source, 2), settings, ownsLoader: true);
        var wanted = new WantedSet();
        var keys = Keys(14, 64);
        foreach (var k in keys) wanted.Add(k, PagePriority.Now(14, 1));
        rm.Update(wanted);
        Volatile.Write(ref now, 2.0); // every page takes "2 s" from request to upload
        source.Gate.Set();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (rm.LatencySamples < 64 && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            foreach (var u in rm.Update(wanted).Uploads) u.Page.Release();
            Thread.Sleep(1);
        }
        Assert.Equal(64L, rm.LatencySamples);
        // EMA from 0.5 towards 2 over 64 samples at weight 0.1: within 0.002 of 2.
        Assert.Near(2.0, rm.LatencyEstimateSeconds, 0.01);
    }

    [Test]
    public static void FitSelectionTakesTheExtraReserve()
    {
        var source = new SyntheticSource(18);
        using var rm = new ResidencyManager(source, new PageLoader(source, 1),
            new ResidencySettings { SlotCount = 1024, PinnedMaxLevel = -1, PinCoarsestDataLevel = false, ReserveSlots = 64 }, ownsLoader: true);
        var sel = new SelectionSettings { MaxPages = 10_000 };
        Assert.Equal(1024 - 64, rm.FitSelection(sel).MaxPages);
        Assert.Equal(1024 - 64 - 300, rm.FitSelection(sel, 300).MaxPages);
        Assert.Equal(1, rm.FitSelection(sel, 5000).MaxPages);
    }
}

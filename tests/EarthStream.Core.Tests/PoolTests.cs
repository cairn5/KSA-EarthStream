using EarthStream.Core.Residency;

namespace EarthStream.Core.Tests;

public static class PoolTests
{
    private static PageKey K(int level, int x) => new(2, level, x, 0);

    [Test]
    public static void EvictsLeastRecentlyUsed()
    {
        var pool = new PagePool(4);
        for (int i = 0; i < 4; i++) Assert.Equal(i, pool.Allocate(K(8, i), frame: i + 1, pinned: false, out _));
        pool.Touch(K(8, 0), 5);
        pool.Touch(K(8, 2), 5);

        int slot = pool.Allocate(K(8, 10), 6, false, out var evicted);
        Assert.Equal(K(8, 1), evicted);
        Assert.Equal(1, slot, "reuses the victim's slot");
        Assert.Equal(K(8, 3), (pool.Allocate(K(8, 11), 7, false, out evicted), evicted).evicted);
        Assert.Equal(K(8, 0), (pool.Allocate(K(8, 12), 8, false, out evicted), evicted).evicted);
        Assert.Equal(4, pool.ResidentCount);
        Assert.False(pool.IsResident(K(8, 1)));
        Assert.True(pool.TryGetSlot(K(8, 10), out int s10) && s10 == 1);
    }

    [Test]
    public static void EvictsFinestLevelFirst()
    {
        var pool = new PagePool(3);
        pool.Allocate(K(5, 0), 1, false, out _);  // oldest, but coarse
        pool.Allocate(K(9, 0), 2, false, out _);
        pool.Allocate(K(9, 1), 3, false, out _);
        pool.Allocate(K(12, 0), 10, false, out var evicted);
        Assert.Equal(K(9, 0), evicted, "finest level first, LRU within it");
        pool.Allocate(K(7, 0), 11, false, out evicted);
        Assert.Equal(K(12, 0), evicted, "the L12 page is now the finest");
    }

    [Test]
    public static void HysteresisProtectsRecentPages()
    {
        var pool = new PagePool(2, hysteresisFrames: 5);
        pool.Allocate(K(8, 0), 1, false, out _);
        pool.Allocate(K(8, 1), 2, false, out _);
        Assert.Equal(-1, pool.Allocate(K(8, 2), 4, false, out var evicted));
        Assert.Equal(null, evicted);
        Assert.Equal(-1, pool.Allocate(K(8, 2), 6, false, out _), "used at frame 1 is protected through frame 6");
        Assert.True(pool.Allocate(K(8, 2), 7, false, out evicted) >= 0);
        Assert.Equal(K(8, 0), evicted);
    }

    [Test]
    public static void ReferencesAndPinsBlockEviction()
    {
        var pool = new PagePool(3);
        pool.Allocate(K(0, 0), 1, pinned: true, out _);
        pool.Allocate(K(8, 0), 1, false, out _);
        pool.Allocate(K(8, 1), 2, false, out _);
        Assert.True(pool.AddRef(K(8, 0)));
        Assert.True(pool.AddRef(K(8, 1)));
        Assert.Equal(-1, pool.Allocate(K(8, 2), 10, false, out _), "pinned + referenced: nothing to evict");
        Assert.Equal(1, pool.PinnedCount);

        Assert.True(pool.Release(K(8, 1)));
        Assert.False(pool.Release(K(8, 1)), "refcount does not go negative");
        pool.Allocate(K(8, 2), 11, false, out var evicted);
        Assert.Equal(K(8, 1), evicted);
        Assert.True(pool.IsPinned(K(0, 0)));
    }

    [Test]
    public static void PinnedAllocationOverridesHysteresisButNotPins()
    {
        var pool = new PagePool(2, hysteresisFrames: 100);
        pool.Allocate(K(0, 0), 1, true, out _);
        pool.Allocate(K(9, 0), 1, false, out _);
        Assert.Equal(-1, pool.Allocate(K(9, 1), 2, false, out _));
        Assert.Equal(1, pool.Allocate(K(1, 0), 2, true, out var evicted));
        Assert.Equal(K(9, 0), evicted);
        Assert.Equal(-1, pool.Allocate(K(1, 1), 3, true, out _), "pinned pages never evict each other");
    }

    [Test]
    public static void GenerationTracksChanges()
    {
        var pool = new PagePool(2);
        long g0 = pool.Generation;
        pool.Allocate(K(3, 0), 1, false, out _);
        Assert.True(pool.Generation > g0);
        long g1 = pool.Generation;
        pool.Touch(K(3, 0), 2);
        Assert.Equal(g1, pool.Generation, "touching is not a residency change");
        pool.Free(K(3, 0));
        Assert.True(pool.Generation > g1);
        Assert.Equal(2, pool.FreeCount);
        Assert.Throws<InvalidOperationException>(() =>
        {
            pool.Allocate(K(3, 1), 3, false, out _);
            pool.Allocate(K(3, 1), 3, false, out _);
        });
    }

    /// <summary>The change log lists every upload and eviction since a generation, and says when it cannot.</summary>
    [Test]
    public static void ChangeLogListsUploadsAndEvictions()
    {
        var pool = new PagePool(2);
        long g0 = pool.Generation;
        var changes = new List<PageKey>();
        Assert.True(pool.TryGetChangesSince(g0, changes));
        Assert.Equal(0, changes.Count);

        pool.Allocate(K(5, 0), 1, false, out _);
        pool.Allocate(K(5, 1), 1, false, out _);
        pool.Allocate(K(6, 0), 2, false, out var evicted); // evicts one of the L5 pages
        Assert.True(pool.TryGetChangesSince(g0, changes));
        Assert.True(changes.SequenceEqual(new[] { K(5, 0), K(5, 1), evicted!.Value, K(6, 0) }), $"uploads and the eviction, in order: {string.Join(" ", changes)}");

        changes.Clear();
        long g1 = pool.Generation;
        pool.Free(K(6, 0));
        Assert.True(pool.TryGetChangesSince(g1, changes));
        Assert.Equal(K(6, 0), changes.Single());

        // Once more changes than the log holds have happened, an old generation cannot be served.
        long old = pool.Generation;
        for (int i = 0; i < PagePool.ChangeLogCapacity; i++)
        {
            pool.Allocate(K(9, 7), i + 10, false, out _);
            pool.Free(K(9, 7));
        }
        changes.Clear();
        Assert.False(pool.TryGetChangesSince(old, changes));
        Assert.Equal(0, changes.Count);
        Assert.True(pool.TryGetChangesSince(pool.Generation - PagePool.ChangeLogCapacity, changes));
        Assert.Equal(PagePool.ChangeLogCapacity, changes.Count);
    }

    /// <summary>Under pressure a page may take the slot of one not used this frame, even inside the hysteresis window.</summary>
    [Test]
    public static void PressureAllocationIgnoresHysteresisButNotCurrentUse()
    {
        var pool = new PagePool(2, hysteresisFrames: 100);
        pool.Allocate(K(8, 0), 1, false, out _);
        pool.Allocate(K(8, 1), 1, false, out _);
        pool.Touch(K(8, 1), 5); // in use this frame
        Assert.Equal(-1, pool.Allocate(K(8, 2), 5, false, out _), "hysteresis protects both");
        Assert.True(pool.Allocate(K(8, 2), 5, false, out var evicted, underPressure: true) >= 0);
        Assert.Equal(K(8, 0), evicted, "the page not used this frame goes");
        Assert.Equal(-1, pool.Allocate(K(8, 3), 5, false, out _, underPressure: true), "pages in use this frame stay");

        // Referenced unpinned pages are counted, so the residency manager can leave their slots out of its capacity.
        Assert.True(pool.AddRef(K(8, 1)));
        Assert.True(pool.AddRef(K(8, 1)));
        Assert.Equal(1, pool.ReferencedUnpinnedCount);
        Assert.True(pool.Release(K(8, 1)));
        Assert.Equal(1, pool.ReferencedUnpinnedCount);
        Assert.True(pool.Release(K(8, 1)));
        Assert.Equal(0, pool.ReferencedUnpinnedCount);
        pool.AddRef(K(8, 1));
        pool.Free(K(8, 1));
        Assert.Equal(0, pool.ReferencedUnpinnedCount, "freeing a referenced page drops it from the count");
    }

    /// <summary>A long random workload never double-books a slot or loses track of a page.</summary>
    [Test]
    public static void RandomWorkloadStaysConsistent()
    {
        var rng = new Random(77);
        var pool = new PagePool(64, hysteresisFrames: 3);
        for (long frame = 1; frame < 3000; frame++)
        {
            for (int j = 0; j < 4; j++)
            {
                var key = new PageKey(rng.Next(6), rng.Next(4, 12), 0, 0);
                key = new PageKey(key.Face, key.Level, rng.Next(Math.Min(16, 1 << key.Level)), 0);
                if (pool.IsResident(key)) pool.Touch(key, frame);
                else pool.Allocate(key, frame, pinned: rng.Next(200) == 0 && pool.PinnedCount < 8, out _);
            }
        }
        var seen = new HashSet<ulong>();
        for (int s = 0; s < pool.SlotCount; s++)
        {
            if (pool.KeyInSlot(s) is not { } k) continue;
            Assert.True(seen.Add(k.Value), $"{k} in two slots");
            Assert.True(pool.TryGetSlot(k, out int back) && back == s);
        }
        Assert.Equal(pool.ResidentCount, seen.Count);
        Assert.Equal(pool.SlotCount, pool.ResidentCount + pool.FreeCount);
    }
}

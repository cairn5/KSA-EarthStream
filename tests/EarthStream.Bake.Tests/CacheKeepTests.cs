using EarthStream.Bake.Cache;
using EarthStream.Bake.Net;
using EarthStream.Core;

namespace EarthStream.Bake.Tests;

/// <summary>The pages kept for good (the whole Earth's coarse Sentinel-2) and a cache folder that cannot be made.</summary>
public static class CacheKeepTests
{
    private static string TempRoot() => Path.Combine(Path.GetTempPath(), "es-keep-" + Guid.NewGuid().ToString("N"));
    private static void Cleanup(string root) { try { Directory.Delete(root, true); } catch (IOException) { } }

    private const long PageBytes = PageCache.HeaderSize + 1000;
    private static readonly Dictionary<string, int> Keep = new() { ["s2"] = 7 };

    [Test]
    public static void CacheKeptLevelsAreNeverEvicted()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 4 * PageBytes, Keep);
            // Three kept pages (s2 L5..L7), written first, so they are the least recently used.
            PageKey[] kept = [new(0, 5, 1, 1), new(0, 6, 2, 2), new(0, 7, 4, 4)];
            foreach (PageKey k in kept) cache.Put("s2", k, 1, new byte[1000], false);
            Assert.Equal(3 * PageBytes, cache.KeptBytes);
            Assert.True(cache.IsKept("s2", 7) && !cache.IsKept("s2", 8) && !cache.IsKept("aerial", 5));

            // Then finer s2 pages and coarse pages of another layer: only those can go, oldest first.
            PageKey[] other = [new(0, 8, 8, 8), new(0, 9, 16, 16), new(0, 10, 32, 32)];
            foreach (PageKey k in other) cache.Put("s2", k, 1, new byte[1000], false);
            cache.Put("aerial", new PageKey(0, 5, 1, 1), 1, new byte[1000], false);

            Assert.True(cache.TotalBytes <= 4 * PageBytes, "within the cap");
            foreach (PageKey k in kept) Assert.True(cache.Contains("s2", k), $"kept page {k} stays");
            Assert.Equal(1, other.Count(k => cache.Contains("s2", k)) + (cache.Contains("aerial", new PageKey(0, 5, 1, 1)) ? 1 : 0));

            // A restart with a smaller cap than the kept pages: they all stay, counted, and nothing else does.
            var warnings = new List<string>();
            var small = new PageCache(root, PageBytes, Keep, warnings.Add);
            foreach (PageKey k in kept) Assert.True(small.Contains("s2", k), $"kept page {k} survives a cap below it");
            Assert.Equal(3 * PageBytes, small.TotalBytes);
            Assert.Equal(3 * PageBytes, small.KeptBytes);
            Assert.Equal(1, warnings.Count);
            small.Put("s2", new PageKey(0, 7, 5, 4), 1, new byte[1000], false); // another kept page: still no second warning
            small.SetCapBytes(PageBytes / 2);
            Assert.Equal(1, warnings.Count);
            Assert.Equal(4 * PageBytes, small.KeptBytes);

            // Deleting the layer is the one way they go.
            small.DeleteLayer("s2");
            Assert.Equal(0L, small.KeptBytes);
            Assert.Equal(0L, small.TotalBytes);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void CacheWithoutKeepLevelsEvictsCoarsePagesLast()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 2 * PageBytes);
            cache.Put("s2", new PageKey(0, 5, 1, 1), 1, new byte[1000], false);
            cache.Put("s2", new PageKey(0, 7, 1, 1), 1, new byte[1000], false);
            cache.Put("s2", new PageKey(0, 9, 1, 1), 1, new byte[1000], false);
            Assert.Equal(0L, cache.KeptBytes);
            Assert.False(cache.Contains("s2", new PageKey(0, 7, 1, 1)), "no keep levels: L7 is an ordinary page");
            Assert.True(cache.Contains("s2", new PageKey(0, 5, 1, 1)), "the floor (L6 and coarser) still goes last");
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void CacheOptionsKeepTheWholeEarthsCoarseSentinel2ByDefault()
    {
        var options = new OnDemandCacheOptions { Root = "x" };
        Assert.Equal(7, options.KeepLevels["ondemand_s2"]);
        Assert.Equal(7, options.KeepLevels["ondemand_s2ei"]);
        Assert.Equal(30L << 30, options.PageCapBytes);
    }

    [Test]
    public static void CacheRootThatCannotBeMadeIsNotReportedAsLocked()
    {
        string root = TempRoot();
        try
        {
            Directory.CreateDirectory(root);
            string file = Path.Combine(root, "a-file");
            File.WriteAllBytes(file, [1]);
            // A folder inside a file cannot be made: that is a folder problem, not another game holding the lock.
            var ex = Assert.Throws<CacheFolderException>(() => CacheRootLock.Acquire(Path.Combine(file, "cache")));
            Assert.True(ex.Root.EndsWith("cache", StringComparison.Ordinal));
            Assert.Throws<CacheFolderException>(() => OnDemandCache.Open(new OnDemandCacheOptions { Root = Path.Combine(file, "cache") }, []));
            // A held lock is still CacheLockedException, with its folder.
            using var held = CacheRootLock.Acquire(Path.Combine(root, "ok"));
            Assert.Equal(held.Root, Assert.Throws<CacheLockedException>(() => CacheRootLock.Acquire(Path.Combine(root, "ok"))).Root);
        }
        finally { Cleanup(root); }
    }
}

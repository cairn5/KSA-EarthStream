using EarthStream.Bake.Cache;
using EarthStream.Bake.Net;
using EarthStream.Core;

namespace EarthStream.Bake.Tests;

public static class CacheTests
{
    private static readonly PageKey A = new(3, 12, 1790, 1045);
    private static readonly PageKey B = new(3, 12, 1791, 1045);
    private static readonly PageKey C = new(0, 5, 1, 2);

    private static string TempRoot() => Path.Combine(Path.GetTempPath(), "es-cache-" + Guid.NewGuid().ToString("N"));
    private static void Cleanup(string root) { try { Directory.Delete(root, true); } catch (IOException) { } }

    private static byte[] Blob(int n, byte seed)
    {
        var b = new byte[n];
        for (int i = 0; i < n; i++) b[i] = (byte)(seed + i * 7);
        return b;
    }

    [Test]
    public static void CachePageRoundTripAndLayout()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            var blob = Blob(5000, 1);
            var when = new DateTime(2026, 12, 15, 1, 2, 3, DateTimeKind.Utc);
            cache.Put("ondemand_s2", A, 7, blob, constant: false, when);

            string expected = Path.Combine(root, "pages", "ondemand_s2", "f3", "L12", "1045", "1790.espg");
            Assert.True(File.Exists(expected), "design 10 §5 layout");
            Assert.Equal(expected, cache.PathFor("ondemand_s2", A));
            Assert.Equal(PageCache.HeaderSize + blob.Length, (int)new FileInfo(expected).Length);

            Assert.Equal(PageCacheStatus.Hit, cache.TryGet("ondemand_s2", A, 7, out var page));
            Assert.True(page.Blob.AsSpan().SequenceEqual(blob));
            Assert.False(page.IsConstant);
            Assert.Equal(when, page.BakedUtc);
            Assert.Equal(PageCacheStatus.Miss, cache.TryGet("ondemand_s2", B, 7, out _));
            Assert.Equal(PageCacheStatus.Miss, cache.TryGet("other", A, 7, out _));

            cache.Put("ondemand_s2", C, 7, [1, 2, 3, 255], constant: true);
            Assert.Equal(PageCacheStatus.Hit, cache.TryGet("ondemand_s2", C, 7, out var constant));
            Assert.True(constant.IsConstant);
            var stats = cache.Stats("ondemand_s2");
            Assert.Equal(2, stats.Pages);
            Assert.Equal((long)(2 * PageCache.HeaderSize + blob.Length + 4), stats.Bytes);
            Assert.Equal(stats.Bytes, cache.TotalBytes);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void CacheVersionMismatchAndCorruptionAreMisses()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            cache.Put("s2", A, 1, Blob(100, 2), false);
            Assert.Equal(PageCacheStatus.Miss, cache.TryGet("s2", A, 2, out _), "another bake version is rebaked");
            Assert.False(File.Exists(cache.PathFor("s2", A)), "the stale page is deleted");
            Assert.False(cache.Contains("s2", A));
            Assert.Equal(0L, cache.TotalBytes);

            cache.Put("s2", B, 1, Blob(100, 3), false);
            string path = cache.PathFor("s2", B);
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            Assert.Equal(PageCacheStatus.Miss, cache.TryGet("s2", B, 1, out _), "CRC catches the flip");
            Assert.False(File.Exists(path));

            cache.Put("s2", C, 1, Blob(100, 4), false);
            File.WriteAllBytes(cache.PathFor("s2", C), bytes[..10]);
            Assert.Equal(PageCacheStatus.Miss, cache.TryGet("s2", C, 1, out _), "truncated");
        }
        finally { Cleanup(root); }
    }

    /// <summary>A no-data marker hides the whole subtree from the camera walk, down to the layer's MinLevel only.</summary>
    [Test]
    public static void CacheNoDataAtOrAboveWalksTheAncestors()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            PageKey grandchild = A.Child(2).Child(1);
            Assert.False(cache.IsNoDataAtOrAbove("s2", grandchild, 3, 5), "empty cache");
            cache.PutNoData("s2", A, 3);
            Assert.True(cache.IsNoDataAtOrAbove("s2", A, 3, 5), "self");
            Assert.True(cache.IsNoDataAtOrAbove("s2", grandchild, 3, 5), "under a no-data page");
            Assert.False(cache.IsNoDataAtOrAbove("s2", grandchild, 4, 5), "other bake version");
            Assert.False(cache.IsNoDataAtOrAbove("s2", grandchild, 3, 13), "the marker is above minLevel");
            Assert.False(cache.IsNoDataAtOrAbove("s2", A.Parent, 3, 5), "an ancestor of the marker");
            Assert.False(cache.IsNoDataAtOrAbove("aerial", grandchild, 3, 5), "other layer");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Test]
    public static void CacheNoDataMarkerPersistsAndFollowsTheVersion()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 1L << 30);
            cache.PutNoData("s2", A, 3);
            Assert.True(cache.IsNoData("s2", A, 3));
            Assert.False(cache.IsNoData("s2", A, 4), "a new bake version asks again");
            Assert.Equal(PageCacheStatus.NoData, cache.TryGet("s2", A, 3, out _));
            Assert.Equal(1, cache.Stats("s2").NoData);

            // A new session sees the marker without reading any file content.
            var again = new PageCache(root, 1L << 30);
            Assert.True(again.IsNoData("s2", A, 3), "persisted across sessions");
            Assert.Equal(PageCacheStatus.NoData, again.TryGet("s2", A, 3, out _));

            // A page replaces the marker (and the other way round).
            again.Put("s2", A, 3, Blob(50, 5), false);
            Assert.False(again.IsNoData("s2", A, 3));
            Assert.Equal(PageCacheStatus.Hit, again.TryGet("s2", A, 3, out _));
            Assert.Equal(0, Directory.GetFiles(Path.GetDirectoryName(again.PathFor("s2", A))!, "*.nodata").Length);
            again.PutNoData("s2", A, 3);
            Assert.False(again.Contains("s2", A));
            Assert.False(File.Exists(again.PathFor("s2", A)));
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void CacheLruCapEvictsTheOldestAndSurvivesRestart()
    {
        string root = TempRoot();
        try
        {
            long pageBytes = PageCache.HeaderSize + 1000;
            var cache = new PageCache(root, 3 * pageBytes);
            var keys = Enumerable.Range(0, 3).Select(i => new PageKey(1, 10, i, 0)).ToArray();
            foreach (var k in keys) cache.Put("s2", k, 1, Blob(1000, (byte)k.X), false);
            Assert.Equal(3 * pageBytes, cache.TotalBytes);

            Assert.Equal(PageCacheStatus.Hit, cache.TryGet("s2", keys[0], 1, out _)); // keys[0] is now the most recent
            var d = new PageKey(1, 10, 9, 0);
            cache.Put("s2", d, 1, Blob(1000, 9), false);
            Assert.True(cache.TotalBytes <= 3 * pageBytes, "within the cap");
            Assert.False(cache.Contains("s2", keys[1]), "the least recently used page went");
            Assert.False(File.Exists(cache.PathFor("s2", keys[1])));
            Assert.True(cache.Contains("s2", keys[0]) && cache.Contains("s2", d));
            Assert.Equal(1L, cache.Evictions);

            // A restart rebuilds the index and the accounting from the folder; temp files are swept.
            File.WriteAllBytes(cache.PathFor("s2", keys[0]) + ".abc.tmp", [1, 2]);
            var again = new PageCache(root, 3 * pageBytes);
            Assert.Equal(cache.TotalBytes, again.TotalBytes);
            Assert.Equal(3, again.Stats("s2").Pages);
            Assert.Equal(0, Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length);
            // A smaller cap at start-up trims at once.
            var small = new PageCache(root, pageBytes);
            Assert.True(small.TotalBytes <= pageBytes);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void CacheDeleteGroupRemovesPagesAndBlocks()
    {
        string root = TempRoot();
        try
        {
            var file = new byte[200_000];
            new Random(5).NextBytes(file);
            var origin = new FakeOrigin(file);
            var layers = new[] { new CacheLayer("ondemand_s2", "worldcover", 1), new CacheLayer("ondemand_aerial", "aerials", 1) };
            using (var cache = OnDemandCache.Open(new OnDemandCacheOptions { Root = root, HandlerFactory = () => origin }, layers))
            {
                cache.Pages.Put("ondemand_s2", A, 1, Blob(300, 1), false);
                cache.Pages.PutNoData("ondemand_s2", B, 1);
                cache.Pages.Put("ondemand_aerial", A, 1, Blob(300, 2), false);

                var src = cache.OpenSource("worldcover", "https://example.invalid/wc.tif");
                Assert.Equal(1000, src.ReadAsync(0, 1000).AsTask().GetAwaiter().GetResult().Length);
                var aer = cache.OpenSource("aerials", "https://example.invalid/naip.tif");
                Assert.Equal(500, aer.ReadAsync(10, 500).AsTask().GetAwaiter().GetResult().Length);
                Assert.Equal(1500L, cache.BytesFetched(), "response bytes counted");
                Assert.Equal(1000L, cache.BytesFetched("worldcover"));
                Assert.True(Directory.Exists(cache.GroupNetRoot("worldcover")), "one block cache per group");
                Assert.True(cache.BlockCacheBytes("worldcover") > 0);

                // The whole root is locked: a second owner (the prefetch tool) is refused.
                Assert.Throws<CacheLockedException>(() => OnDemandCache.Open(new OnDemandCacheOptions { Root = root }, layers));

                cache.DeleteGroup("worldcover");
                Assert.False(cache.Pages.Contains("ondemand_s2", A));
                Assert.False(cache.Pages.IsNoData("ondemand_s2", B, 1));
                Assert.False(Directory.Exists(Path.Combine(root, "pages", "ondemand_s2")));
                Assert.False(Directory.Exists(cache.GroupNetRoot("worldcover")), "fetched blocks gone");
                Assert.True(cache.Pages.Contains("ondemand_aerial", A), "the other group stays");
                Assert.True(Directory.Exists(cache.GroupNetRoot("aerials")));

                // The group works again after the delete (a new fetcher, fetching again).
                int before = origin.Requests;
                var again = cache.OpenSource("worldcover", "https://example.invalid/wc.tif");
                Assert.Equal(1000, again.ReadAsync(0, 1000).AsTask().GetAwaiter().GetResult().Length);
                Assert.Equal(before + 1, origin.Requests, "refetched: the block cache was deleted");

                cache.DeleteAll();
                Assert.Equal(0L, cache.Pages.TotalBytes);
                Assert.False(Directory.Exists(Path.Combine(root, "net")));
            }
            // Released on dispose.
            using var reopened = OnDemandCache.Open(new OnDemandCacheOptions { Root = root }, layers);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void CacheConcurrentPutsAndReads()
    {
        string root = TempRoot();
        try
        {
            var cache = new PageCache(root, 200L * (PageCache.HeaderSize + 512));
            int bad = 0;
            Parallel.For(0, 8, t =>
            {
                var rng = new Random(t);
                for (int i = 0; i < 400; i++)
                {
                    var k = new PageKey(2, 9, rng.Next(64), rng.Next(8));
                    if (rng.Next(3) == 0) cache.Put("s2", k, 1, Blob(512, (byte)k.X), false);
                    else if (cache.TryGet("s2", k, 1, out var p) == PageCacheStatus.Hit && !p.Blob.AsSpan().SequenceEqual(Blob(512, (byte)k.X)))
                        Interlocked.Increment(ref bad);
                }
            });
            Assert.Equal(0, bad, "every hit returns the page written for that key");
            Assert.True(cache.TotalBytes <= cache.CapBytes);
            long onDisk = Directory.GetFiles(root, "*.espg", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            // A racing eviction can delete a file that a Put of the same key is about to index (a later read heals it),
            // so the index may count a file the folder lacks, never the reverse.
            Assert.True(onDisk <= cache.TotalBytes, $"accounting {cache.TotalBytes} covers the folder {onDisk}");
        }
        finally { Cleanup(root); }
    }
}

using System.Net;
using System.Net.Http.Headers;
using EarthStream.Bake.Net;

namespace EarthStream.Bake.Tests;

/// <summary>Fake origin server as an HttpMessageHandler: nothing here touches the network.</summary>
internal sealed class FakeOrigin(byte[] file, Func<int, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? intercept = null) : HttpMessageHandler
{
    public int Requests;
    public List<string> RangeHeaders { get; } = [];
    public string? LastUserAgent;
    public int InFlight, MaxInFlight;
    public TimeSpan Latency = TimeSpan.Zero;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        int n = Interlocked.Increment(ref Requests);
        lock (RangeHeaders) { RangeHeaders.Add(request.Headers.Range?.ToString() ?? "(none)"); LastUserAgent = request.Headers.UserAgent.ToString(); }
        int cur = Interlocked.Increment(ref InFlight);
        int max;
        while (cur > (max = Volatile.Read(ref MaxInFlight)) && Interlocked.CompareExchange(ref MaxInFlight, cur, max) != max) { }
        try
        {
            if (Latency > TimeSpan.Zero) await Task.Delay(Latency, ct);
            if (intercept != null && await intercept(n, request, ct) is { } special) return special;
            return Serve(request);
        }
        finally { Interlocked.Decrement(ref InFlight); }
    }

    public HttpResponseMessage Serve(HttpRequestMessage request)
    {
        var r = request.Headers.Range!.Ranges.First();
        long from = r.From!.Value, to = Math.Min(r.To!.Value, file.Length - 1);
        if (from >= file.Length)
        {
            var bad = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
            bad.Content.Headers.ContentRange = new ContentRangeHeaderValue(file.Length);
            return bad;
        }
        var resp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(file, (int)from, (int)(to - from + 1)) };
        resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, file.Length);
        return resp;
    }
}

public static class NetTests
{
    private const string Url = "https://example.invalid/data/file.tif";

    private static byte[] MakeFile(int n = 1_000_000)
    {
        var b = new byte[n];
        new Random(1234).NextBytes(b);
        return b;
    }

    private static RangeFetcherOptions Fast(string? root = null, long disk = 1L << 30, long mem = 64L << 20, int retries = 3, int conc = 6, TimeSpan? timeout = null) => new()
    {
        CacheRoot = root, DiskCacheBytes = disk, MemoryCacheBytes = mem, MaxRetries = retries, MaxConcurrency = conc,
        BaseRetryDelay = TimeSpan.FromMilliseconds(2), MaxRetryDelay = TimeSpan.FromMilliseconds(500),
        RequestTimeout = timeout ?? TimeSpan.FromSeconds(10),
    };

    private static string TempRoot() => Path.Combine(Path.GetTempPath(), "es-net-" + Guid.NewGuid().ToString("N"));
    private static void Cleanup(string root) { try { Directory.Delete(root, true); } catch (IOException) { } }

    private static HttpResponseMessage Status(HttpStatusCode c) => new(c) { Content = new ByteArrayContent([]) };

    private static T Wait<T>(ValueTask<T> t) => t.AsTask().GetAwaiter().GetResult();

    [Test]
    public static void NetReturnsCorrectRangeAndLearnsLength()
    {
        var file = MakeFile(); var origin = new FakeOrigin(file);
        using var f = new RangeFetcher(Fast(), origin);
        var src = f.Open(Url);
        Assert.True(src.Length == null);
        var got = Wait(src.ReadAsync(1000, 500));
        Assert.True(got.Span.SequenceEqual(file.AsSpan(1000, 500)));
        Assert.Equal(1_000_000L, src.Length);
        Assert.Equal("bytes=1000-1499", origin.RangeHeaders[0]);
        Assert.True(origin.LastUserAgent!.StartsWith("EarthStream-mod/0.1"));
    }

    [Test]
    public static void NetShortReadAtEndAndBeyondEnd()
    {
        var file = MakeFile(1000); var origin = new FakeOrigin(file);
        using var f = new RangeFetcher(Fast(), origin);
        var src = f.Open(Url);
        var tail = Wait(src.ReadAsync(900, 500));
        Assert.Equal(100, tail.Length);
        Assert.True(tail.Span.SequenceEqual(file.AsSpan(900)));
        // Length now known: past-the-end read needs no request.
        int before = origin.Requests;
        Assert.Equal(0, Wait(src.ReadAsync(5000, 10)).Length);
        Assert.Equal(before, origin.Requests);
        // Unknown-length path: 416 gives empty.
        using var f2 = new RangeFetcher(Fast(), new FakeOrigin(file));
        Assert.Equal(0, Wait(f2.Open(Url).ReadAsync(5000, 10)).Length);
    }

    /// <summary>Austria's map service, 16 Dec: 416 for a range that ends past the file, even from byte 0.</summary>
    [Test]
    public static void NetAsksForTheWholeFileWhenARangeFromItsStartIsRefused()
    {
        var file = MakeFile(700);
        var origin = new FakeOrigin(file, (_, request, _) => Task.FromResult<HttpResponseMessage?>(request.Headers.Range != null
            ? new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) }));
        using var f = new RangeFetcher(Fast(), origin);
        Assert.True(Wait(f.Open(Url).ReadAsync(0, 5000)).Span.SequenceEqual(file));
        Assert.Equal(2, origin.Requests);
    }

    [Test]
    public static void NetRejectsMismatchedContentRange()
    {
        var file = MakeFile(10000);
        var origin = new FakeOrigin(file, (n, req, ct) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(file, 0, 100) };
            r.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, file.Length); // wrong start
            return Task.FromResult<HttpResponseMessage?>(r);
        });
        using var f = new RangeFetcher(Fast(retries: 1), origin);
        var ex = Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(500, 100)));
        Assert.False(ex.Permanent);
        Assert.Equal(2, origin.Requests);
    }

    [Test]
    public static void NetRejectsTruncatedBodyAndRetries()
    {
        var file = MakeFile(10000);
        var origin = new FakeOrigin(file, (n, req, ct) =>
        {
            if (n > 1) return Task.FromResult<HttpResponseMessage?>(null);
            var r = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(file, 100, 50) }; // body shorter than header says
            r.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 199, file.Length);
            return Task.FromResult<HttpResponseMessage?>(r);
        });
        using var f = new RangeFetcher(Fast(), origin);
        var got = Wait(f.Open(Url).ReadAsync(100, 100));
        Assert.True(got.Span.SequenceEqual(file.AsSpan(100, 100)));
        Assert.Equal(2, origin.Requests);
    }

    [Test]
    public static void NetServerIgnoringRangeReadsOnlySlice()
    {
        var file = MakeFile(200_000);
        var origin = new FakeOrigin(file, (n, req, ct) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) };
            return Task.FromResult<HttpResponseMessage?>(r);
        });
        using var f = new RangeFetcher(Fast(), origin);
        var got = Wait(f.Open(Url).ReadAsync(150_000, 1000));
        Assert.True(got.Span.SequenceEqual(file.AsSpan(150_000, 1000)));
        Assert.Equal(200_000L, f.Open(Url).Length);
    }

    [Test]
    public static void NetServerIgnoringRangeFailsClearlyForHugeOffsets()
    {
        var file = MakeFile(100_000);
        var origin = new FakeOrigin(file, (n, req, ct) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) }));
        var opts = new RangeFetcherOptions { MaxFullBodyReadBytes = 10_000, BaseRetryDelay = TimeSpan.FromMilliseconds(1) };
        using var f = new RangeFetcher(opts, origin);
        var ex = Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(50_000, 100)));
        Assert.True(ex.Permanent);
        Assert.True(ex.Message.Contains("ignored the Range"));
        Assert.Equal(1, origin.Requests);
    }

    [Test]
    public static void Net404IsPermanentAndNotAskedAgain()
    {
        var origin = new FakeOrigin([], (n, req, ct) => Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.NotFound)));
        using var f = new RangeFetcher(Fast(), origin);
        var src = f.Open(Url);
        Assert.True(Assert.Throws<SourceUnavailableException>(() => Wait(src.ReadAsync(0, 10))).Permanent);
        Assert.True(Assert.Throws<SourceUnavailableException>(() => Wait(src.ReadAsync(100, 10))).Permanent);
        Assert.True(Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(0, 10))).Permanent);
        Assert.Equal(1, origin.Requests);
    }

    [Test]
    public static void Net403IsPermanent()
    {
        var origin = new FakeOrigin([], (n, req, ct) => Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.Forbidden)));
        using var f = new RangeFetcher(Fast(), origin);
        Assert.True(Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(0, 10))).Permanent);
        Assert.Equal(1, origin.Requests);
    }

    [Test]
    public static void NetOther4xxIsNotRetriedAndNotPermanent()
    {
        var origin = new FakeOrigin([], (n, req, ct) => Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.BadRequest)));
        using var f = new RangeFetcher(Fast(), origin);
        Assert.False(Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(0, 10))).Permanent);
        Assert.Equal(1, origin.Requests);
    }

    [Test]
    public static void Net503ThenSuccessRetries()
    {
        var file = MakeFile(5000);
        var origin = new FakeOrigin(file, (n, req, ct) => Task.FromResult<HttpResponseMessage?>(n <= 2 ? Status(HttpStatusCode.ServiceUnavailable) : null));
        using var f = new RangeFetcher(Fast(), origin);
        var got = Wait(f.Open(Url).ReadAsync(10, 100));
        Assert.True(got.Span.SequenceEqual(file.AsSpan(10, 100)));
        Assert.Equal(3, origin.Requests);
    }

    [Test]
    public static void NetGivesUpAfterMaxRetriesWithTransientError()
    {
        var origin = new FakeOrigin([], (n, req, ct) => Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.BadGateway)));
        using var f = new RangeFetcher(Fast(retries: 2), origin);
        var ex = Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(0, 10)));
        Assert.False(ex.Permanent);
        Assert.Equal(3, origin.Requests);
        // Transient failure is not recorded as missing.
        Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(0, 10)));
        Assert.Equal(6, origin.Requests);
    }

    [Test]
    public static void NetNetworkErrorIsRetried()
    {
        var file = MakeFile(5000);
        var origin = new FakeOrigin(file, (n, req, ct) => n == 1 ? throw new HttpRequestException("connection reset") : Task.FromResult<HttpResponseMessage?>(null));
        using var f = new RangeFetcher(Fast(), origin);
        Assert.Equal(100, Wait(f.Open(Url).ReadAsync(0, 100)).Length);
        Assert.Equal(2, origin.Requests);
    }

    [Test]
    public static void Net429HonoursRetryAfter()
    {
        var file = MakeFile(5000);
        var origin = new FakeOrigin(file, (n, req, ct) =>
        {
            if (n > 1) return Task.FromResult<HttpResponseMessage?>(null);
            var r = Status((HttpStatusCode)429);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1000)); // header is whole seconds: 1 s
            return Task.FromResult<HttpResponseMessage?>(r);
        });
        var opts = new RangeFetcherOptions { BaseRetryDelay = TimeSpan.FromMilliseconds(1), MaxRetryDelay = TimeSpan.FromSeconds(5) };
        using var f = new RangeFetcher(opts, origin);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(100, Wait(f.Open(Url).ReadAsync(0, 100)).Length);
        Assert.True(sw.ElapsedMilliseconds >= 900, $"waited only {sw.ElapsedMilliseconds} ms");
        Assert.Equal(2, origin.Requests);
    }

    [Test]
    public static void NetTimeoutIsRetriedThenReportedTransient()
    {
        var origin = new FakeOrigin([]) { Latency = TimeSpan.FromSeconds(30) };
        using var f = new RangeFetcher(Fast(retries: 1, timeout: TimeSpan.FromMilliseconds(60)), origin);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.Throws<SourceUnavailableException>(() => Wait(f.Open(Url).ReadAsync(0, 10)));
        Assert.False(ex.Permanent);
        Assert.Equal(2, origin.Requests);
        Assert.True(sw.ElapsedMilliseconds < 5000);
    }

    [Test]
    public static void NetCallerCancellationThrowsOperationCanceled()
    {
        var origin = new FakeOrigin(MakeFile(1000)) { Latency = TimeSpan.FromSeconds(30) };
        using var f = new RangeFetcher(Fast(), origin);
        using var cts = new CancellationTokenSource(50);
        Assert.Throws<OperationCanceledException>(() => Wait(f.Open(Url).ReadAsync(0, 10, cts.Token)));
    }

    [Test]
    public static void NetCoalescesConcurrentIdenticalReads()
    {
        var file = MakeFile();
        var origin = new FakeOrigin(file) { Latency = TimeSpan.FromMilliseconds(200) };
        using var f = new RangeFetcher(Fast(), origin);
        var src = f.Open(Url);
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(() => src.ReadAsync(4096, 8192).AsTask())).ToArray();
        Task.WaitAll(tasks);
        Assert.Equal(1, origin.Requests);
        foreach (var t in tasks) Assert.True(t.Result.Span.SequenceEqual(file.AsSpan(4096, 8192)));
    }

    [Test]
    public static void NetConcurrencyCapIsHonoured()
    {
        var file = MakeFile();
        var origin = new FakeOrigin(file) { Latency = TimeSpan.FromMilliseconds(40) };
        using var f = new RangeFetcher(Fast(conc: 3), origin);
        var src = f.Open(Url);
        Task.WaitAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => src.ReadAsync(i * 1000L, 500).AsTask())).ToArray());
        Assert.Equal(30, origin.Requests);
        Assert.True(origin.MaxInFlight <= 3 && origin.MaxInFlight >= 2, $"max in flight {origin.MaxInFlight}");
    }

    [Test]
    public static void NetMemoryCacheHit()
    {
        var origin = new FakeOrigin(MakeFile());
        using var f = new RangeFetcher(Fast(), origin);
        var src = f.Open(Url);
        Wait(src.ReadAsync(0, 1000));
        Wait(src.ReadAsync(0, 1000));
        Assert.Equal(1, origin.Requests);
        Assert.Equal(1L, f.MemoryHits);
    }

    [Test]
    public static void NetMemoryLruEvictsOldest()
    {
        var origin = new FakeOrigin(MakeFile());
        using var f = new RangeFetcher(Fast(mem: 2500), origin);
        var src = f.Open(Url);
        Wait(src.ReadAsync(0, 1000)); Wait(src.ReadAsync(1000, 1000)); Wait(src.ReadAsync(2000, 1000)); // first evicted
        Assert.Equal(3, origin.Requests);
        Wait(src.ReadAsync(2000, 1000)); Assert.Equal(3, origin.Requests);
        Wait(src.ReadAsync(0, 1000)); Assert.Equal(4, origin.Requests);
    }

    [Test]
    public static void NetDiskCacheSurvivesRestart()
    {
        string root = TempRoot();
        try
        {
            var file = MakeFile();
            var origin = new FakeOrigin(file);
            using (var f = new RangeFetcher(Fast(root), origin)) Wait(f.Open(Url).ReadAsync(2000, 3000));
            var origin2 = new FakeOrigin(file);
            using (var f = new RangeFetcher(Fast(root), origin2))
            {
                var got = Wait(f.Open(Url).ReadAsync(2000, 3000));
                Assert.True(got.Span.SequenceEqual(file.AsSpan(2000, 3000)));
                Assert.Equal(0, origin2.Requests);
                Assert.Equal(1L, f.DiskHits);
                Assert.True(f.DiskCacheBytesUsed > 3000);
            }
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void NetDiskCapEvictsLeastRecentlyUsed()
    {
        string root = TempRoot();
        try
        {
            var origin = new FakeOrigin(MakeFile());
            long cap = 3 * (1000 + 16) + 100; // room for three 1000-byte blocks
            using var f = new RangeFetcher(Fast(root, disk: cap, mem: 1), origin);
            var src = f.Open(Url);
            for (int i = 0; i < 3; i++) Wait(src.ReadAsync(i * 1000L, 1000));
            Wait(src.ReadAsync(0, 1000)); // touch block 0 (disk hit) so block 1 is LRU
            Assert.Equal(3, origin.Requests);
            Wait(src.ReadAsync(3000, 1000)); // evicts block 1
            Assert.True(f.DiskCacheBytesUsed <= cap);
            Assert.Equal(3, Directory.GetFiles(root, "*.blk", SearchOption.AllDirectories).Length);
            int before = origin.Requests;
            Wait(src.ReadAsync(0, 1000)); Assert.Equal(before, origin.Requests);
            Wait(src.ReadAsync(1000, 1000)); Assert.Equal(before + 1, origin.Requests);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void NetCorruptDiskFilesAreDetectedAndRefetched()
    {
        string root = TempRoot();
        try
        {
            var file = MakeFile();
            using (var f = new RangeFetcher(Fast(root), new FakeOrigin(file)))
            {
                var s = f.Open(Url);
                Wait(s.ReadAsync(0, 2000)); Wait(s.ReadAsync(2000, 2000)); Wait(s.ReadAsync(4000, 2000));
            }
            var blks = Directory.GetFiles(root, "*.blk", SearchOption.AllDirectories).OrderBy(x => x).ToArray();
            Assert.Equal(3, blks.Length);
            var b0 = File.ReadAllBytes(blks[0]); b0[b0.Length - 5] ^= 0xFF; File.WriteAllBytes(blks[0], b0);          // bit flip
            var b1 = File.ReadAllBytes(blks[1]); File.WriteAllBytes(blks[1], b1.AsSpan(0, b1.Length - 100).ToArray()); // truncated
            File.WriteAllBytes(blks[2], [1, 2, 3]);                                                                    // garbage
            var origin = new FakeOrigin(file);
            using (var f = new RangeFetcher(Fast(root), origin))
            {
                var s = f.Open(Url);
                foreach (long off in new[] { 0L, 2000, 4000 })
                    Assert.True(Wait(s.ReadAsync(off, 2000)).Span.SequenceEqual(file.AsSpan((int)off, 2000)));
                Assert.Equal(3, origin.Requests);
            }
            // And the rewritten files are good again.
            var origin3 = new FakeOrigin(file);
            using (var f = new RangeFetcher(Fast(root), origin3)) { Wait(f.Open(Url).ReadAsync(0, 2000)); Assert.Equal(0, origin3.Requests); }
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void NetOfflineFailsMissesImmediatelyServesCacheHits()
    {
        var origin = new FakeOrigin(MakeFile());
        using var f = new RangeFetcher(Fast(), origin);
        var src = f.Open(Url);
        Wait(src.ReadAsync(0, 100));
        f.Offline = true;
        Assert.Equal(100, Wait(src.ReadAsync(0, 100)).Length); // cached
        var ex = Assert.Throws<SourceUnavailableException>(() => Wait(src.ReadAsync(500, 100)));
        Assert.False(ex.Permanent);
        Assert.Equal(1, origin.Requests);
        f.Offline = false;
        Assert.Equal(100, Wait(src.ReadAsync(500, 100)).Length);
        using var f2 = new RangeFetcher(new RangeFetcherOptions { Offline = true }, new FakeOrigin(MakeFile()));
        Assert.False(Assert.Throws<SourceUnavailableException>(() => Wait(f2.Open(Url).ReadAsync(0, 1))).Permanent);
    }

    [Test]
    public static void NetCacheRootLockRefusesSecondUserAndReleases()
    {
        string root = TempRoot();
        try
        {
            var f1 = new RangeFetcher(Fast(root), new FakeOrigin([]));
            Assert.Throws<CacheLockedException>(() => new RangeFetcher(Fast(root), new FakeOrigin([])).Dispose());
            Assert.Throws<CacheLockedException>(() => CacheRootLock.Acquire(root));
            f1.Dispose();
            using var f2 = new RangeFetcher(Fast(root), new FakeOrigin([])); // lock file left behind is reusable
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void NetHeaderCacheRoundTripsAndDetectsCorruption()
    {
        string root = TempRoot();
        try
        {
            byte[] blob = [9, 8, 7, 6, 5];
            using (var f = new RangeFetcher(Fast(root), new FakeOrigin([])))
            {
                Assert.True(f.Headers.TryGet(Url, "ifd") == null);
                f.Headers.Put(Url, "ifd", blob);
                f.Headers.Put(Url, "other", [1]);
            }
            using (var f = new RangeFetcher(Fast(root), new FakeOrigin([])))
            {
                Assert.True(f.Headers.TryGet(Url, "ifd")!.AsSpan().SequenceEqual(blob));
                Assert.True(f.Headers.TryGet(Url + "x", "ifd") == null);
                Assert.Throws<ArgumentException>(() => f.Headers.TryGet(Url, "../evil"));
                var file = Directory.GetFiles(root, "ifd.bin", SearchOption.AllDirectories).Single();
                File.WriteAllBytes(file, [1, 2]);
                Assert.True(f.Headers.TryGet(Url, "ifd") == null);
                Assert.False(File.Exists(file));
            }
            using var mem = new RangeFetcher(Fast(), new FakeOrigin([]));
            mem.Headers.Put(Url, "ifd", blob); // no root: harmless no-op
            Assert.True(mem.Headers.TryGet(Url, "ifd") == null);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void NetCacheKeysAreFilesystemSafe()
    {
        string root = TempRoot();
        try
        {
            using var f = new RangeFetcher(Fast(root), new FakeOrigin(MakeFile()));
            Wait(f.Open("https://host.invalid/a b/c?x=1&y=%2F:*?.tif").ReadAsync(0, 10));
            var rel = Directory.GetFiles(root, "*.blk", SearchOption.AllDirectories).Single().Substring(root.Length);
            Assert.True(rel.Contains("net"));
            Assert.False(rel.Contains("host.invalid") || rel.Contains('?') || rel.Contains('*'));
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void NetOpenRejectsNonHttpUrls()
    {
        using var f = new RangeFetcher(Fast(), new FakeOrigin([]));
        Assert.Throws<ArgumentException>(() => f.Open("file:///c:/x.tif"));
        Assert.Throws<ArgumentException>(() => f.Open("not a url"));
    }

    /// <summary>Optional: ES_LIVE=1 does one 16 KB range read from the public Copernicus DEM bucket.</summary>
    [Test]
    public static void NetLiveCopernicusRangeRead()
    {
        if (Environment.GetEnvironmentVariable("ES_LIVE") != "1") { Console.WriteLine("      (skipped: set ES_LIVE=1)"); return; }
        using var f = new RangeFetcher(new RangeFetcherOptions());
        var src = f.Open("https://copernicus-dem-30m.s3.amazonaws.com/Copernicus_DSM_COG_10_N25_00_W098_00_DEM/Copernicus_DSM_COG_10_N25_00_W098_00_DEM.tif");
        var got = Wait(src.ReadAsync(0, 16384));
        Assert.Equal(16384, got.Length);
        bool le = got.Span[0] == 'I' && got.Span[1] == 'I' && got.Span[2] == 42 && got.Span[3] == 0;
        bool be = got.Span[0] == 'M' && got.Span[1] == 'M' && got.Span[2] == 0 && got.Span[3] == 42;
        bool big = got.Span[0] == 'I' && got.Span[1] == 'I' && got.Span[2] == 43; // BigTIFF
        Assert.True(le || be || big, "TIFF magic");
        Assert.True(src.Length > 16384);
    }
}

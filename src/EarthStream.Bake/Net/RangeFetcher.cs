using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace EarthStream.Bake.Net;

/// <summary>
/// Shared HTTP range fetcher with caches (design 10 section 5). Owns one HttpClient, a global concurrency cap,
/// retries, a memory LRU, a disk LRU, a header cache and the cache-root lock.
///
/// Caching granularity: EXACT requested ranges keyed by (url, offset, length), not a fixed block grid. COG tile
/// reads are 50 KB to 6 MB and the TIFF reader asks for precisely one tile (or one header chunk) at a time, so a
/// fixed grid would either over-fetch small tiles or split big ones into many requests. Neighbouring pages that
/// need the same tile issue the identical range and hit the cache. Overlapping-but-different ranges are not shared.
///
/// Read path: memory LRU, then (coalesced per key) disk LRU, then network. Cache hits are served even when
/// <see cref="Offline"/>; only misses fail while offline.
/// </summary>
public sealed class RangeFetcher : IDisposable
{
    private readonly RangeFetcherOptions _o;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sem;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly MemoryLru _mem;
    private readonly DiskBlockCache? _disk;
    private readonly CacheRootLock? _lock;
    private readonly ConcurrentDictionary<string, string> _missing = new(); // url -> reason (session only)
    private readonly ConcurrentDictionary<string, long> _lengths = new();
    private readonly Dictionary<string, Task<byte[]>> _inflight = new();
    private readonly object _inflightGate = new();
    private long _upstream, _memHits, _diskHits;
    private volatile bool _offline;
    private bool _disposed;

    /// <param name="handler">Test seam: a custom message handler. Null = a pooled SocketsHttpHandler. Disposed with the fetcher.</param>
    /// <exception cref="CacheLockedException">The cache root is in use by another process.</exception>
    public RangeFetcher(RangeFetcherOptions? options = null, HttpMessageHandler? handler = null)
    {
        _o = options ?? new RangeFetcherOptions();
        if (_o.MaxConcurrency < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency must be >= 1");
        _offline = _o.Offline;
        _sem = new SemaphoreSlim(_o.MaxConcurrency);
        _mem = new MemoryLru(_o.MemoryCacheBytes);
        string? root = _o.CacheRoot == null ? null : Path.GetFullPath(_o.CacheRoot);
        if (root != null)
        {
            _lock = CacheRootLock.Acquire(root);
            try { _disk = new DiskBlockCache(root, _o.DiskCacheBytes); }
            catch { _lock.Dispose(); throw; }
        }
        Headers = new HeaderCache(root);
        handler ??= new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = Math.Max(_o.MaxConcurrency, 2),
            AutomaticDecompression = DecompressionMethods.None,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(_o.UserAgent);
    }

    /// <summary>Persistent per-file metadata blobs (parsed IFDs etc.).</summary>
    public HeaderCache Headers { get; }

    /// <summary>When true, cache misses throw a transient <see cref="SourceUnavailableException"/> at once (no request is made).</summary>
    public bool Offline { get => _offline; set => _offline = value; }

    /// <summary>Upstream HTTP attempts so far (retries counted).</summary>
    public long UpstreamRequests => Interlocked.Read(ref _upstream);
    public long MemoryHits => Interlocked.Read(ref _memHits);
    public long DiskHits => Interlocked.Read(ref _diskHits);
    public long MemoryCacheBytesUsed => _mem.Bytes;
    public long DiskCacheBytesUsed => _disk?.TotalBytes ?? 0;

    /// <summary>A source for one URL (http or https). Cheap; sources share all caches.</summary>
    public HttpRangeSource Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Not an absolute http(s) URL: " + url, nameof(url));
        return new HttpRangeSource(this, url);
    }

    internal long? KnownLength(string url) => _lengths.TryGetValue(url, out long l) ? l : null;

    /// <summary>
    /// Reads up to <paramref name="length"/> bytes at <paramref name="offset"/> (fewer only at end of file).
    /// Cancelling a caller abandons only its own wait; a shared in-flight fetch still completes and fills the cache.
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(string url, long offset, int length, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ct.ThrowIfCancellationRequested();
        if (length == 0) return ReadOnlyMemory<byte>.Empty;
        if (_missing.TryGetValue(url, out var why)) throw new SourceUnavailableException(url, true, why);

        if (_lengths.TryGetValue(url, out long total))
        {
            if (offset >= total) return ReadOnlyMemory<byte>.Empty;
            length = (int)Math.Min(length, total - offset);
        }

        string hash = CacheKey.Hash(url);
        string key = $"{hash}:{offset}:{length}";
        if (_mem.TryGet(key, out var hit)) { Interlocked.Increment(ref _memHits); return hit; }

        Task<byte[]> task;
        lock (_inflightGate)
        {
            if (!_inflight.TryGetValue(key, out task!))
            {
                task = Task.Run(() => LoadAsync(url, hash, key, offset, length));
                _inflight[key] = task;
            }
        }
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<byte[]> LoadAsync(string url, string hash, string key, long offset, int length)
    {
        try
        {
            string? path = _disk?.PathFor(hash, offset, length);
            if (_disk != null && _disk.TryGet(path!, out var cached))
            {
                Interlocked.Increment(ref _diskHits);
                _mem.Put(key, cached);
                return cached;
            }
            if (_missing.TryGetValue(url, out var why)) throw new SourceUnavailableException(url, true, why);
            if (_offline) throw new SourceUnavailableException(url, false, "offline mode: fetching is disabled");

            byte[] data = await FetchWithRetriesAsync(url, offset, length).ConfigureAwait(false);
            _mem.Put(key, data);
            if (_disk != null && data.Length > 0) _disk.Put(path!, data);
            return data;
        }
        finally
        {
            lock (_inflightGate) _inflight.Remove(key);
        }
    }

    private async Task<byte[]> FetchWithRetriesAsync(string url, long offset, int length)
    {
        var ct = _shutdown.Token;
        Exception? last;
        for (int attempt = 0; ; attempt++)
        {
            if (_offline) throw new SourceUnavailableException(url, false, "offline mode: fetching is disabled");
            TimeSpan? retryAfter = null;
            try
            {
                await _sem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    Interlocked.Increment(ref _upstream);
                    return await AttemptAsync(url, offset, length, ct).ConfigureAwait(false);
                }
                finally { _sem.Release(); }
            }
            catch (RetryableFetchException e) { last = e; retryAfter = e.RetryAfter; }
            catch (HttpRequestException e) { last = e; }
            catch (IOException e) { last = e; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new TimeoutException($"no complete response within {_o.RequestTimeout.TotalSeconds:0.##} s");
            }

            if (attempt >= _o.MaxRetries)
                throw new SourceUnavailableException(url, false, $"gave up after {attempt + 1} attempt(s): {last.Message}", last);

            double nominal = _o.BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt);
            double jittered = nominal * (0.5 + 0.5 * Random.Shared.NextDouble());
            var delay = TimeSpan.FromMilliseconds(Math.Max(jittered, retryAfter?.TotalMilliseconds ?? 0));
            if (delay > _o.MaxRetryDelay) delay = _o.MaxRetryDelay;
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private async Task<byte[]> AttemptAsync(string url, long offset, int length, CancellationToken shutdown, bool whole = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        cts.CancelAfter(_o.RequestTimeout);
        var token = cts.Token;

        using var req = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
        long last = offset + length - 1;
        if (!whole) req.Headers.Range = new RangeHeaderValue(offset, last);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        int status = (int)resp.StatusCode;

        if (status == 206) return await ReadPartialAsync(resp, url, offset, length, token).ConfigureAwait(false);
        if (status == 200) return await ReadFromFullBodyAsync(resp, url, offset, length, token).ConfigureAwait(false);
        if (status == 416)
        {
            // Some servers refuse a range that ends past a small file, even from its first byte: ask for all of it.
            if (offset == 0 && !whole && resp.Content.Headers.ContentRange?.Length is null or > 0) return await AttemptAsync(url, offset, length, shutdown, whole: true).ConfigureAwait(false);
            // Range starts at/after the end: learn the size from "bytes */total" and return nothing.
            if (resp.Content.Headers.ContentRange?.Length is long t) _lengths[url] = t;
            return [];
        }
        if (status is 404 or 403 or 410)
        {
            string reason = $"HTTP {status}";
            _missing[url] = reason;
            throw new SourceUnavailableException(url, true, reason);
        }
        if (status is 408 or 429 or >= 500)
            throw new RetryableFetchException($"HTTP {status}", RetryAfterOf(resp));
        throw new SourceUnavailableException(url, false, $"HTTP {status} (not retried)");
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage resp)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra == null) return null;
        if (ra.Delta is { } d) return d < TimeSpan.Zero ? TimeSpan.Zero : d;
        if (ra.Date is { } when)
        {
            var d2 = when - DateTimeOffset.UtcNow;
            return d2 < TimeSpan.Zero ? TimeSpan.Zero : d2;
        }
        return null;
    }

    private async Task<byte[]> ReadPartialAsync(HttpResponseMessage resp, string url, long offset, int length, CancellationToken ct)
    {
        var cr = resp.Content.Headers.ContentRange;
        if (cr is not { HasRange: true, From: { } from, To: { } to })
            throw new RetryableFetchException("206 without a usable Content-Range", null);
        if (from != offset) throw new RetryableFetchException($"Content-Range starts at {from}, asked for {offset}", null);
        long want = offset + length - 1;
        if (to < from || to > want) throw new RetryableFetchException($"Content-Range ends at {to}, asked up to {want}", null);
        if (cr.Length is long total)
        {
            _lengths[url] = total;
            if (to > total - 1) throw new RetryableFetchException("Content-Range end beyond its own total", null);
        }
        // A short answer is only legitimate at end of file.
        if (to < want && cr.Length != to + 1)
            throw new RetryableFetchException($"short Content-Range {from}-{to} of {cr.Length?.ToString() ?? "unknown"} (asked {offset}-{want})", null);

        int n = checked((int)(to - from + 1));
        var buf = CacheFile.Block(n);
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        int got = 0;
        while (got < n)
        {
            int r = await s.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false);
            if (r == 0) throw new IOException($"body ended after {got} of {n} bytes");
            got += r;
        }
        return buf;
    }

    /// <summary>Server ignored Range and sent the whole file: read only the wanted slice, never the rest.</summary>
    private async Task<byte[]> ReadFromFullBodyAsync(HttpResponseMessage resp, string url, long offset, int length, CancellationToken ct)
    {
        long? clen = resp.Content.Headers.ContentLength;
        if (clen is long cl) _lengths[url] = cl;
        long need = offset + length;
        if (need > _o.MaxFullBodyReadBytes)
        {
            string reason = $"server ignored the Range header (answered 200 with the whole file) and the wanted bytes end at {need}, past the {_o.MaxFullBodyReadBytes}-byte limit";
            _missing[url] = reason;
            throw new SourceUnavailableException(url, true, reason);
        }
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var scratch = new byte[64 * 1024];
        long skipped = 0;
        while (skipped < offset)
        {
            int r = await s.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, offset - skipped)), ct).ConfigureAwait(false);
            if (r == 0) { _lengths[url] = skipped; return []; } // offset past end
            skipped += r;
        }
        var buf = CacheFile.Block(length);
        int got = 0;
        while (got < length)
        {
            int r = await s.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false);
            if (r == 0) { _lengths[url] = offset + got; return buf.AsSpan(0, got).ToArray(); }
            got += r;
        }
        return buf; // dispose of the response aborts the rest of the transfer
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        _http.Dispose();
        _lock?.Dispose(); // _shutdown/_sem left undisposed on purpose: background loads may still touch them
    }

    private sealed class RetryableFetchException(string message, TimeSpan? retryAfter) : Exception(message)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }
}

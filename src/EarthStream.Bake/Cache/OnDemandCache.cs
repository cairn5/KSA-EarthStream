using System.Collections.Concurrent;
using System.Net;
using EarthStream.Bake.Net;

namespace EarthStream.Bake.Cache;

/// <summary>A layer as the cache sees it: its folder name, its deletion group and its bake version.</summary>
/// <param name="CodeVersion"><see cref="Layers.IOnDemandLayer.CodeVersion"/>: another one than the pages on disk were made with deletes them.</param>
public sealed record CacheLayer(string Name, string Group, int CodeVersion);

/// <summary>Settings for an <see cref="OnDemandCache"/>.</summary>
public sealed class OnDemandCacheOptions
{
    /// <summary>The cache root folder (one per player; the game and the prefetch tool must not share it at once).</summary>
    public required string Root { get; init; }

    /// <summary>Layers kept here but not registered (the heights, which are not deleted by group): only their <see cref="CacheLayer.CodeVersion"/> counts.</summary>
    public IReadOnlyList<CacheLayer> OtherLayers { get; init; } = [];

    /// <summary>Byte cap of the page cache (every layer together).</summary>
    public long PageCapBytes { get; init; } = 30L * 1024 * 1024 * 1024;

    /// <summary>Per layer, the finest level whose pages are never evicted (<see cref="PageCache.DefaultKeepLevels"/>).</summary>
    public IReadOnlyDictionary<string, int> KeepLevels { get; init; } = PageCache.DefaultKeepLevels;

    /// <summary>Told once when the kept pages alone are over the page cap.</summary>
    public Action<string>? Warn { get; init; }

    /// <summary>Byte cap of each group's fetched-block cache on disk.</summary>
    public long BlockCapBytesPerGroup { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Memory cache of fetched blocks, per group.</summary>
    public long MemoryBytesPerGroup { get; init; } = 96L * 1024 * 1024;

    /// <summary>Simultaneous upstream requests, per group.</summary>
    public int FetchConcurrency { get; init; } = 6;

    /// <summary>Initial offline state: cache hits only, no network.</summary>
    public bool Offline { get; init; }

    /// <summary>Test seam: the HTTP handler under the byte counter. Null = a pooled SocketsHttpHandler.</summary>
    public Func<HttpMessageHandler>? HandlerFactory { get; init; }
}

/// <summary>
/// Everything on disk for the on-demand tier under one cache root (design 10 §5): the root lock, the page cache, and
/// one <see cref="RangeFetcher"/> per cache group with its own block and header cache under
/// <c>&lt;root&gt;\net\&lt;group&gt;</c>, so a group ("worldcover" for Sentinel-2, "aerials") can be deleted on its own.
/// <para>Layout: <c>&lt;root&gt;\cache.lock</c>, <c>&lt;root&gt;\pages\&lt;layer&gt;\...</c> (<see cref="PageCache"/>),
/// <c>&lt;root&gt;\net\&lt;group&gt;\{cache.lock, net\, hdr\}</c> (<see cref="RangeFetcher"/>).</para>
/// <para>Thread-safe. Fetchers are made on first use and remade after <see cref="DeleteGroup"/>.</para>
/// </summary>
public sealed class OnDemandCache : IDisposable
{
    private readonly OnDemandCacheOptions _o;
    private readonly CacheRootLock _lock;
    private readonly object _gate = new();
    private readonly Dictionary<string, RangeFetcher> _fetchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _bytesFetched = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _requests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheLayer> _layers;
    private volatile bool _offline;
    private bool _disposed;

    private OnDemandCache(OnDemandCacheOptions options, CacheRootLock rootLock, PageCache pages, IEnumerable<CacheLayer> layers)
    {
        _o = options;
        _lock = rootLock;
        Pages = pages;
        _offline = options.Offline;
        _layers = layers.ToDictionary(l => l.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Takes the root lock, then scans the page cache (seconds for a full 20 GB cache: call it off the main thread).
    /// </summary>
    /// <exception cref="CacheLockedException">Another process (another game, the prefetch tool) holds the root.</exception>
    public static OnDemandCache Open(OnDemandCacheOptions options, IEnumerable<CacheLayer> layers)
    {
        var list = layers.ToList();
        foreach (var l in list)
        {
            PageCache.ValidateLayerName(l.Name);
            PageCache.ValidateLayerName(l.Group);
        }
        var rootLock = CacheRootLock.Acquire(options.Root);
        try
        {
            // Pages made by other code than this: out of the way before the scan, or they would count as there.
            foreach (var l in list.Concat(options.OtherLayers)) PageCache.Retire(rootLock.Root, l.Name, l.CodeVersion);
            PageCache.DeleteRetired(rootLock.Root);
            var pages = new PageCache(rootLock.Root, options.PageCapBytes, options.KeepLevels, options.Warn);
            return new OnDemandCache(options, rootLock, pages, list);
        }
        catch
        {
            rootLock.Dispose();
            throw;
        }
    }

    public string Root => _lock.Root;
    public PageCache Pages { get; }
    public IReadOnlyCollection<CacheLayer> Layers => _layers.Values;

    /// <summary>The groups of the registered layers.</summary>
    public IReadOnlyList<string> Groups => _layers.Values.Select(l => l.Group).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Folder of a group's fetched blocks and headers.</summary>
    public string GroupNetRoot(string group)
    {
        PageCache.ValidateLayerName(group);
        return Path.Combine(Root, "net", group);
    }

    /// <summary>Cache hits only when true: every fetch miss fails at once as transient.</summary>
    public bool Offline
    {
        get => _offline;
        set
        {
            _offline = value;
            lock (_gate)
                foreach (var f in _fetchers.Values) f.Offline = value;
        }
    }

    /// <summary>Response bytes received from the network this session (all groups, or one).</summary>
    public long BytesFetched(string? group = null) =>
        group == null ? _bytesFetched.Values.Sum() : _bytesFetched.GetValueOrDefault(group);

    /// <summary>HTTP responses received this session (all groups, or one).</summary>
    public long Requests(string? group = null) =>
        group == null ? _requests.Values.Sum() : _requests.GetValueOrDefault(group);

    /// <summary>Bytes of a group's block cache on disk (0 until its fetcher was first used this session).</summary>
    public long BlockCacheBytes(string group)
    {
        lock (_gate) return _fetchers.TryGetValue(group, out var f) ? f.DiskCacheBytesUsed : 0;
    }

    /// <summary>The group's fetcher, made on first use.</summary>
    public RangeFetcher Fetcher(string group)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_fetchers.TryGetValue(group, out var f)) return f;
            HttpMessageHandler inner = _o.HandlerFactory?.Invoke() ?? new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = Math.Max(_o.FetchConcurrency, 2),
                AutomaticDecompression = DecompressionMethods.None,
            };
            var counting = new CountingHandler(inner, n => _bytesFetched.AddOrUpdate(group, n, (_, v) => v + n),
                () => _requests.AddOrUpdate(group, 1, (_, v) => v + 1));
            f = new RangeFetcher(new RangeFetcherOptions
            {
                CacheRoot = GroupNetRoot(group),
                MaxConcurrency = Math.Max(1, _o.FetchConcurrency),
                DiskCacheBytes = _o.BlockCapBytesPerGroup,
                MemoryCacheBytes = _o.MemoryBytesPerGroup,
                Offline = _offline,
            }, counting);
            _fetchers[group] = f;
            return f;
        }
    }

    /// <summary>
    /// A source for one file of a group: http(s) through the group's fetcher, anything else as a local file (a missing
    /// local file is a permanent <see cref="SourceUnavailableException"/>, as the page baker expects).
    /// </summary>
    public IRangeSource OpenSource(string group, string urlOrPath)
    {
        if (urlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || urlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Fetcher(group).Open(urlOrPath);
        if (!File.Exists(urlOrPath)) throw new SourceUnavailableException(urlOrPath, true, "no such file");
        return new LocalFileRangeSource(urlOrPath);
    }

    /// <summary>
    /// Deletes a group: the pages of every registered layer in it, and its fetched blocks and headers. The group's
    /// fetcher is closed (a bake still holding one of its sources fails with a transient error) and made again on
    /// next use. Callers stop the group's bakes first (<c>BakeScheduler.PauseGroup</c>). Returns the bytes freed (as indexed).
    /// </summary>
    public long DeleteGroup(string group)
    {
        PageCache.ValidateLayerName(group);
        long freed = 0;
        foreach (var l in _layers.Values.Where(l => string.Equals(l.Group, group, StringComparison.OrdinalIgnoreCase)))
        {
            freed += Pages.Stats(l.Name).Bytes;
            Pages.DeleteLayer(l.Name);
        }
        RangeFetcher? fetcher;
        lock (_gate)
        {
            _fetchers.Remove(group, out fetcher);
            freed += fetcher?.DiskCacheBytesUsed ?? 0;
            fetcher?.Dispose(); // releases its lock file, so the folder can go
            PageCache.DeleteTree(GroupNetRoot(group));
            if (string.Equals(group, Maps.MapTiles.CacheGroup, StringComparison.OrdinalIgnoreCase)) freed += DeleteCities();
        }
        return freed;
    }

    /// <summary>Deletes every registered group and any other page layer or block group found under the root.</summary>
    public long DeleteAll()
    {
        long freed = 0;
        foreach (string g in Groups) freed += DeleteGroup(g);
        foreach (string layer in Pages.LayerNames)
        {
            freed += Pages.Stats(layer).Bytes;
            Pages.DeleteLayer(layer);
        }
        lock (_gate)
        {
            foreach (var f in _fetchers.Values) f.Dispose();
            _fetchers.Clear();
            PageCache.DeleteTree(Path.Combine(Root, "net"));
            freed += DeleteCities();
        }
        return freed;
    }

    /// <summary>Where the worked-out buildings of map tiles are kept (<see cref="Maps.CityTiles"/>).</summary>
    public static string CitiesFolder(string root) => Path.Combine(root, "cities");

    private long DeleteCities()
    {
        var folder = new DirectoryInfo(CitiesFolder(Root));
        if (!folder.Exists) return 0;
        long bytes = folder.EnumerateFiles().Sum(f => f.Length);
        PageCache.DeleteTree(folder.FullName);
        return bytes;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var f in _fetchers.Values) f.Dispose();
            _fetchers.Clear();
        }
        _lock.Dispose();
    }

    /// <summary>Counts response bytes (Content-Length of 2xx answers) and responses, for the window.</summary>
    private sealed class CountingHandler(HttpMessageHandler inner, Action<long> bytes, Action response) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = await base.SendAsync(request, cancellationToken);
            response();
            if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentLength is long n && n > 0)
            {
                // A 200 to a range request streams only the wanted slice (RangeFetcher), so count at most that.
                long wanted = request.Headers.Range?.Ranges.FirstOrDefault() is { From: long a, To: long b } ? b - a + 1 : n;
                bytes(Math.Min(n, Math.Max(wanted, 0)));
            }
            return resp;
        }
    }
}

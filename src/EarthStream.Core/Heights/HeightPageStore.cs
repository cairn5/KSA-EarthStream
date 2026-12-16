using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Heights;

/// <summary>
/// CPU pages of the height layers (design 09 §2.2): the pinned coarse levels, an LRU for the sampler and prewarm,
/// and a separate small cache for the composer.
/// <para>
/// The LRU is an immutable table that readers fetch with one <see cref="Volatile.Read{T}(ref readonly T)"/>; every
/// change builds the next table from the current one under the single writer lock and publishes it. Pages are
/// never reused after eviction, so a reader holding an array can never see it change.
/// </para>
/// </summary>
public sealed class HeightPageStore : IDisposable
{
    public const int PinnedMinLevel = 5, PinnedMaxLevel = 9;
    public const int LruCapacity = 256, ComposerCapacity = 64;
    private const int Stripes = 64;

    internal readonly record struct StoreKey(int Layer, ulong Page);

    /// <summary>One LRU slot. <see cref="Page"/> null is a cached failure, kept for the session and never evicted.</summary>
    internal sealed class Entry(byte[]? page, long stamp)
    {
        public readonly byte[]? Page = page;
        public long Stamp = stamp;
    }

    private readonly HeightLayerSet _layers;
    private FrozenDictionary<StoreKey, byte[]> _pinned = FrozenDictionary<StoreKey, byte[]>.Empty;
    private Dictionary<StoreKey, Entry> _table = new();
    private readonly Lock _writer = new();
    private readonly Lock[] _stripes = Enumerable.Range(0, Stripes).Select(_ => new Lock()).ToArray();
    private long _clock;

    private readonly Lock _composerGate = new();
    private readonly Dictionary<StoreKey, LinkedListNode<(StoreKey Key, byte[] Page)>> _composer = new();
    private readonly LinkedList<(StoreKey Key, byte[] Page)> _composerOrder = new();   // most recent first
    private readonly HashSet<StoreKey> _composerFailures = new();

    private BlockingCollection<(Vec3d Dir, double RadiusM)>? _prewarmQueue;
    private Thread? _prewarmThread;
    private readonly Lock _prewarmGate = new();
    private bool _disposed;

    private long _syncLoads, _failures;
    private double _worstSyncLoadMs;
    private readonly Lock _statsGate = new();

    public HeightPageStore(HeightLayerSet layers) => _layers = layers;

    public HeightLayerSet Layers => _layers;

    /// <summary>Pages loaded synchronously on a sampler's thread (misses), and the slowest of them.</summary>
    public long SyncLoads => Interlocked.Read(ref _syncLoads);
    public double WorstSyncLoadMs { get { lock (_statsGate) return _worstSyncLoadMs; } }
    /// <summary>Pages in the LRU (cached failures not counted).</summary>
    public int CachedPages => Volatile.Read(ref _table).Values.Count(e => e.Page != null);
    public int ComposerPages { get { lock (_composerGate) return _composer.Count; } }
    public int PinnedPages => Volatile.Read(ref _pinned).Count;
    /// <summary>Pages that failed to load (LRU and composer) and are not tried again this session.</summary>
    public long Failures => Interlocked.Read(ref _failures);

    public static bool IsPinnedLevel(int level) => level >= PinnedMinLevel && level <= PinnedMaxLevel;

    /// <summary>Loads every page of levels L5..L9 of every layer. Throws <see cref="InvalidDataException"/> if any fails.</summary>
    public void LoadPinned()
    {
        var pinned = new Dictionary<StoreKey, byte[]>();
        foreach (var layer in _layers.Layers)
        {
            if (layer.Pack == null) continue;   // an on-demand layer (10.8): nothing to pin, its pages come and go
            int lo = Math.Max(PinnedMinLevel, layer.MinLevel), hi = Math.Min(PinnedMaxLevel, layer.MaxLevel);
            for (int f = 0; f < CubeMap.FaceCount; f++)
            for (int l = lo; l <= hi; l++)
            {
                var pack = layer.Pack.GetPack(f, l);
                if (pack == null) continue;
                foreach (ulong k in pack.Keys.ToArray())
                {
                    var key = PageKey.FromValue(k);
                    pinned[new StoreKey(layer.Index, k)] = Read(layer.Index, key)
                        ?? throw new InvalidDataException($"height layer '{layer.Info.Name}': pinned page {key} failed to load");
                }
            }
            if (layer.Pack.Errors.TryPeek(out string? err))
                throw new InvalidDataException($"height layer '{layer.Info.Name}': {err}");
        }
        Volatile.Write(ref _pinned, pinned.ToFrozenDictionary());
    }

    /// <summary>
    /// The page for the sampler: pinned, else the LRU (stamped), else a synchronous load inserted into the LRU.
    /// Null when the page is missing or failed (then and later: failures are cached).
    /// </summary>
    internal byte[]? GetForSampler(int layer, PageKey key)
    {
        var k = new StoreKey(layer, key.Value);
        if (Volatile.Read(ref _pinned).TryGetValue(k, out var pinned)) return pinned;
        if (Volatile.Read(ref _table).TryGetValue(k, out var e))
        {
            e.Stamp = Interlocked.Increment(ref _clock);
            return e.Page;
        }
        lock (_stripes[(int)((uint)k.GetHashCode() % Stripes)])
        {
            if (Volatile.Read(ref _table).TryGetValue(k, out e))
            {
                e.Stamp = Interlocked.Increment(ref _clock);
                return e.Page;
            }
            long t0 = Stopwatch.GetTimestamp();
            var page = Read(layer, key);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Interlocked.Increment(ref _syncLoads);
            lock (_statsGate) _worstSyncLoadMs = Math.Max(_worstSyncLoadMs, ms);
            Insert(k, page);
            return page;
        }
    }

    /// <summary>
    /// The page for the composer: pinned, or already in the LRU (not stamped), or the composer's own cache, or (unless
    /// <paramref name="pinnedOnly"/>) a load into the composer's cache. Never inserts into or evicts from the LRU.
    /// </summary>
    internal byte[]? GetForComposer(int layer, PageKey key, bool pinnedOnly)
    {
        var k = new StoreKey(layer, key.Value);
        if (Volatile.Read(ref _pinned).TryGetValue(k, out var pinned)) return pinned;
        if (pinnedOnly) return null;
        if (Volatile.Read(ref _table).TryGetValue(k, out var e) && e.Page != null) return e.Page;
        lock (_composerGate)
        {
            if (_composer.TryGetValue(k, out var node))
            {
                _composerOrder.Remove(node);
                _composerOrder.AddFirst(node);
                return node.Value.Page;
            }
            if (_composerFailures.Contains(k)) return null;
        }
        var page = Read(layer, key);
        lock (_composerGate)
        {
            if (page == null) { _composerFailures.Add(k); return null; }
            if (_composer.TryGetValue(k, out var raced)) return raced.Value.Page;
            _composer[k] = _composerOrder.AddFirst((k, page));
            while (_composer.Count > ComposerCapacity)
            {
                var last = _composerOrder.Last!;
                _composerOrder.RemoveLast();
                _composer.Remove(last.Value.Key);
            }
        }
        return page;
    }

    /// <summary>Puts one page (or a failure) in the LRU under the writer lock; evicts the least recently used page beyond capacity.</summary>
    private void Insert(StoreKey k, byte[]? page)
    {
        lock (_writer)
        {
            var cur = _table;
            if (cur.ContainsKey(k)) return;
            var next = new Dictionary<StoreKey, Entry>(cur) { [k] = new Entry(page, Interlocked.Increment(ref _clock)) };
            int pages = 0;
            foreach (var e in next.Values) if (e.Page != null) pages++;
            while (pages > LruCapacity)
            {
                StoreKey oldest = default;
                long stamp = long.MaxValue;
                foreach (var (key, e) in next)
                    if (e.Page != null && e.Stamp < stamp) { stamp = e.Stamp; oldest = key; }
                next.Remove(oldest);
                pages--;
            }
            Volatile.Write(ref _table, next);
        }
    }

    /// <summary>Reads and decodes one page; null when it is missing or fails (counted as a failure).</summary>
    private byte[]? Read(int layer, PageKey key)
    {
        if (_layers.Layers[layer].Dynamic is { } dyn)
        {
            // 10.8: callers ask only for published pages; the loader reads the page cache on disk, never the network. Not
            // checked again here: a page a loaded save takes back in between would be remembered as failed for the session.
            var page = dyn.Load(key);
            if (page == null) Interlocked.Increment(ref _failures);
            return page;
        }
        var buf = new byte[PageLayout.PageBytes];
        try
        {
            if (_layers.Layers[layer].Pack!.Load(key, buf) == PageLoadStatus.Loaded) return buf;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
        Interlocked.Increment(ref _failures);
        return null;
    }

    /// <summary>LRU keys from least to most recently used (tests).</summary>
    internal IReadOnlyList<StoreKey> LruOrder() =>
        Volatile.Read(ref _table).Where(p => p.Value.Page != null).OrderBy(p => p.Value.Stamp).Select(p => p.Key).ToList();

    /// <summary>
    /// Queues a load of the finest pages within <paramref name="radiusM"/> of a ground direction into the LRU, on the
    /// one prewarm thread. Returns at once.
    /// </summary>
    public void Prewarm(Vec3d dirCcf, double radiusM)
    {
        lock (_prewarmGate)
        {
            if (_disposed) return;
            if (_prewarmQueue == null)
            {
                _prewarmQueue = new BlockingCollection<(Vec3d, double)>(new ConcurrentQueue<(Vec3d, double)>(), 64);
                _prewarmThread = new Thread(PrewarmLoop) { IsBackground = true, Name = "EarthStream height prewarm", Priority = ThreadPriority.BelowNormal };
                _prewarmThread.Start();
            }
            _prewarmQueue.TryAdd((dirCcf, radiusM));
        }
    }

    private void PrewarmLoop()
    {
        foreach (var (dir, radius) in _prewarmQueue!.GetConsumingEnumerable())
        {
            foreach (var (layer, key) in PagesNear(dir, radius))
                GetForSampler(layer, key);
        }
    }

    /// <summary>
    /// The finest page of the winning layer at every point of a grid over the disc (step: half the finest page size at
    /// the face centre), on the tangent plane at <paramref name="dir"/>.
    /// </summary>
    internal IEnumerable<(int Layer, PageKey Key)> PagesNear(Vec3d dir, double radiusM)
    {
        var up = dir.Normalized();
        var east = Vec3d.Cross(Math.Abs(up.Z) < 0.9 ? new Vec3d(0, 0, 1) : new Vec3d(1, 0, 0), up).Normalized();
        var north = Vec3d.Cross(up, east);
        double r = Math.Max(0, radiusM) / CubeMap.EarthRadiusMeters;
        double step = 0.5 * CubeMap.TexelSizeAtFaceCentre(_layers.MaxLevel) * PageLayout.PayloadSize / CubeMap.EarthRadiusMeters;
        int n = (int)Math.Ceiling(r / step);
        var seen = new HashSet<(int, ulong)>();
        for (int j = -n; j <= n; j++)
        for (int i = -n; i <= n; i++)
        {
            double a = i * step, b = j * step;
            if (a * a + b * b > (r + step) * (r + step)) continue;
            var p = up + east * a + north * b;
            int face = CubeMap.DirectionToFaceUv(p, out double u, out double v);
            if (_layers.HasDynamic)
            {
                // 10.8: the point is a blend of every layer that holds it, so warm each one's finest page.
                foreach (var l in _layers.Layers)
                {
                    int lv = _layers.FinestLevel(l.Index, face, u, v);
                    if (lv < 0) continue;
                    var k = PageKey.FromFaceUv(face, u, v, lv);
                    if (seen.Add((l.Index, k.Value))) yield return (l.Index, k);
                }
                continue;
            }
            int layer = _layers.LayerAt(face, u, v);
            if (layer < 0) continue;
            int level = _layers.FinestLevel(layer, face, u, v);
            var key = PageKey.FromFaceUv(face, u, v, level);
            if (seen.Add((layer, key.Value))) yield return (layer, key);
        }
    }

    public void Dispose()
    {
        Thread? t;
        lock (_prewarmGate)
        {
            if (_disposed) return;
            _disposed = true;
            _prewarmQueue?.CompleteAdding();
            t = _prewarmThread;
        }
        t?.Join();
        _prewarmQueue?.Dispose();
    }
}

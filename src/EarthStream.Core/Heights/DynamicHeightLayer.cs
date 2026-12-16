using EarthStream.Core.Packs;

namespace EarthStream.Core.Heights;

/// <summary>
/// A height layer whose pages appear during the session: elevation baked on demand (design 10 §1 "Elevation", section
/// 10.8, GLO-30). It joins a <see cref="HeightLayerSet"/> next to the hand-baked pack layers, and its pages are read
/// like theirs, but only the pages that have been <see cref="Publish">published</see> exist for the readers (CPU
/// sampler, composer, prewarm). Publishing is the one place where the ground can change after arming, so the caller
/// (the mod's main thread) decides when: it holds back a page while it would change the ground under a resting craft.
/// <para>
/// The published set is an immutable hash set swapped with <see cref="Volatile.Write{T}(ref T, T)"/> under one writer
/// lock: readers on physics threads do one volatile read and a lookup, no lock, no allocation. A page is never
/// unpublished. Pages are loaded through <see cref="Loader"/> from local storage (the page cache on disk), never from
/// the network: a page is published only after it has been baked and written.
/// </para>
/// </summary>
public sealed class DynamicHeightLayer
{
    private HashSet<ulong> _published = new();
    private readonly Lock _writer = new();
    private volatile Func<PageKey, byte[]?> _loader;
    private int _version;

    /// <param name="name">The layer's name (the page-cache folder).</param>
    /// <param name="loader">Reads and decodes one page (256 x 256 x 4 h22c10 bytes) from local storage; null when it is gone or damaged. Any thread.</param>
    public DynamicHeightLayer(string name, int minLevel, int maxLevel, int priority, Func<PageKey, byte[]?> loader)
    {
        if (minLevel < ClipmapLayout.MinLevel || maxLevel > ClipmapLayout.MaxLevel || minLevel > maxLevel)
            throw new ArgumentOutOfRangeException(nameof(minLevel), $"levels {minLevel}..{maxLevel} are outside {ClipmapLayout.MinLevel}..{ClipmapLayout.MaxLevel}");
        Name = name;
        MinLevel = minLevel;
        MaxLevel = maxLevel;
        Priority = priority;
        _loader = loader;
        Info = new LayerInfo
        {
            Name = name, Kind = LayerInfo.KindHeight, MinLevel = minLevel, MaxLevel = maxLevel, Priority = priority,
            HeightCoding = new LayerInfo.HeightCodingInfo { Name = HeightCodec.Name, StepM = HeightCodec.StepM, ZeroCode = HeightCodec.ZeroCode },
        };
    }

    public string Name { get; }
    public int MinLevel { get; }
    public int MaxLevel { get; }
    public int Priority { get; }

    /// <summary>A layer.json-like description (kind height, h22c10), so the set can treat it like a pack layer.</summary>
    public LayerInfo Info { get; }

    /// <summary>Bumped by every <see cref="Publish"/> that added a page.</summary>
    public int Version => Volatile.Read(ref _version);

    public int PublishedCount => Volatile.Read(ref _published).Count;

    /// <summary>The page loader (swapped when the mod attaches to the running page cache).</summary>
    public Func<PageKey, byte[]?> Loader
    {
        get => _loader;
        set => _loader = value ?? throw new ArgumentNullException(nameof(value));
    }

    public bool IsPublished(PageKey key) => Volatile.Read(ref _published).Contains(key.Value);

    /// <summary>The published keys (a snapshot).</summary>
    public IReadOnlyCollection<ulong> PublishedKeys() => Volatile.Read(ref _published);

    /// <summary>
    /// Makes pages readable. Keys outside the layer's levels are ignored. Returns the keys that were new; the
    /// <see cref="Version"/> moves on when there is at least one.
    /// </summary>
    public IReadOnlyList<PageKey> Publish(IEnumerable<PageKey> keys)
    {
        var added = new List<PageKey>();
        lock (_writer)
        {
            var cur = _published;
            HashSet<ulong>? next = null;
            foreach (var k in keys)
            {
                if (k.Level < MinLevel || k.Level > MaxLevel || cur.Contains(k.Value) || (next != null && next.Contains(k.Value))) continue;
                next ??= new HashSet<ulong>(cur);
                next.Add(k.Value);
                added.Add(k);
            }
            if (next != null)
            {
                Volatile.Write(ref _published, next);
                Interlocked.Increment(ref _version);
            }
        }
        return added;
    }

    /// <summary>
    /// A loaded save only: takes back pages and adds others in one step, so no reader sees a state in between. Returns
    /// the keys that changed; the <see cref="Version"/> moves on when there is at least one.
    /// </summary>
    public IReadOnlyList<PageKey> Replace(IEnumerable<PageKey> remove, IEnumerable<PageKey> add)
    {
        var changed = new List<PageKey>();
        lock (_writer)
        {
            var next = new HashSet<ulong>(_published);
            foreach (var k in remove)
                if (next.Remove(k.Value)) changed.Add(k);
            foreach (var k in add)
                if (k.Level >= MinLevel && k.Level <= MaxLevel && next.Add(k.Value) && !changed.Remove(k)) changed.Add(k);
            if (changed.Count > 0)
            {
                Volatile.Write(ref _published, next);
                Interlocked.Increment(ref _version);
            }
        }
        return changed;
    }

    /// <summary>
    /// The finest level, at most <paramref name="maxLevel"/>, whose published page holds (u, v); -1 when none. With
    /// <paramref name="extra"/> the set is read as if that key were published too (the publish guard's "what if").
    /// </summary>
    public int FinestPublished(int face, double u, double v, int maxLevel = int.MaxValue, PageKey? extra = null)
    {
        var set = Volatile.Read(ref _published);
        int top = Math.Min(MaxLevel, maxLevel);
        for (int level = top; level >= MinLevel; level--)
        {
            var key = PageKey.FromFaceUv(face, u, v, level);
            if (set.Contains(key.Value) || (extra is { } e && e == key)) return level;
        }
        return -1;
    }

    /// <summary>The finest published level at or below <paramref name="level"/> among the ancestors of <paramref name="key"/> (key included); -1 when none.</summary>
    public int FinestPublishedAncestor(PageKey key, int level)
    {
        var set = Volatile.Read(ref _published);
        for (int a = Math.Min(Math.Min(level, key.Level), MaxLevel); a >= MinLevel; a--)
            if (set.Contains(key.AncestorAt(a).Value)) return a;
        return -1;
    }

    internal byte[]? Load(PageKey key)
    {
        try
        {
            var page = _loader(key);
            return page != null && page.Length == PageLayout.PageBytes ? page : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return null;
        }
    }
}

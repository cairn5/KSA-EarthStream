using EarthStream.Core.Streaming;

namespace EarthStream.Core.Residency;

/// <summary>
/// The pages wanted this frame, each with its most urgent priority. Rebuilt every frame by the camera selector
/// and the predictor, then handed to <see cref="ResidencyManager.Update"/>. Main-thread only.
/// </summary>
public sealed class WantedSet
{
    private readonly Dictionary<ulong, PagePriority> _pages = new();

    public int Count => _pages.Count;

    public void Clear() => _pages.Clear();

    /// <summary>Adds a page, keeping the more urgent priority if it is already present.</summary>
    public void Add(PageKey key, PagePriority priority)
    {
        if (_pages.TryGetValue(key.Value, out var existing))
        {
            if (priority < existing) _pages[key.Value] = priority;
        }
        else
        {
            _pages.Add(key.Value, priority);
        }
    }

    /// <summary>
    /// Adds a page and all its ancestors down to <paramref name="minLevel"/>, each with the same due time but its
    /// own level, so the coarse-first order makes fallbacks arrive before the detail.
    /// </summary>
    public void AddWithAncestors(PageKey key, PagePriority priority, int minLevel = 0)
    {
        for (int level = key.Level; level >= minLevel; level--)
            Add(key.AncestorAt(level), priority with { Level = level });
    }

    public bool Contains(PageKey key) => _pages.ContainsKey(key.Value);

    public bool TryGetPriority(PageKey key, out PagePriority priority) => _pages.TryGetValue(key.Value, out priority);

    /// <summary>Copies another set in, keeping the more urgent priority per page.</summary>
    public void UnionWith(WantedSet other)
    {
        foreach (var (k, p) in other._pages) Add(PageKey.FromTrustedValue(k), p);
    }

    public Enumerator GetEnumerator() => new(_pages.GetEnumerator());

    /// <summary>Allocation-free enumeration as (key, priority) pairs.</summary>
    public struct Enumerator(Dictionary<ulong, PagePriority>.Enumerator inner)
    {
        private Dictionary<ulong, PagePriority>.Enumerator _inner = inner;
        public bool MoveNext() => _inner.MoveNext();
        public (PageKey Key, PagePriority Priority) Current => (PageKey.FromTrustedValue(_inner.Current.Key), _inner.Current.Value);
    }
}

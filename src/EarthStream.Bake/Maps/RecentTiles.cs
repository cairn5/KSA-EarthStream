using System.Collections.Concurrent;

namespace EarthStream.Bake.Maps;

/// <summary>
/// Loads things once and keeps the ones used last. A failed load is forgotten, so the next caller tries again. Clearing
/// everything when full, as this once did, made the same map tiles decode over and over while flying over a city.
/// </summary>
internal sealed class RecentTiles<T>(int keep) where T : class
{
    private sealed class Slot(Func<Task<T>> load)
    {
        public readonly Lazy<Task<T>> Value = new(load);
        public long Used;
    }

    private readonly ConcurrentDictionary<(int, int), Slot> _slots = new();
    private long _clock;

    public Task<T> Get(int x, int y, Func<Task<T>> load, CancellationToken ct)
    {
        Slot slot = _slots.GetOrAdd((x, y), _ => new Slot(load));
        Volatile.Write(ref slot.Used, Interlocked.Increment(ref _clock));
        Task<T> t = slot.Value.Value;
        if (t.IsFaulted || t.IsCanceled) _slots.TryRemove(new KeyValuePair<(int, int), Slot>((x, y), slot));
        if (_slots.Count > keep)
        {
            // Only what is finished: two callers must not load one tile at the same time.
            var oldest = _slots.Where(s => s.Value.Value.IsValueCreated && s.Value.Value.Value.IsCompleted).OrderBy(s => Volatile.Read(ref s.Value.Used)).Take(_slots.Count - keep).ToList();
            foreach (var s in oldest) _slots.TryRemove(s);
        }
        return t.WaitAsync(ct);
    }
}

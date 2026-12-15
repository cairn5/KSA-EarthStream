namespace EarthStream.Core.Buildings;

/// <summary>
/// Hands out aligned ranges of a fixed space (mesh memory reserved once at load): best fit, free neighbours joined.
/// Offsets are relative to the space. Not thread-safe.
/// </summary>
public sealed class RangeAllocator
{
    private readonly SortedDictionary<long, long> _free = new(); // offset -> length, never touching
    private readonly Dictionary<long, long> _used = new();

    public RangeAllocator(long capacity, int alignment)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(alignment);
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        Alignment = alignment;
        Capacity = capacity / alignment * alignment;
        if (Capacity > 0) _free[0] = Capacity;
    }

    public long Capacity { get; }
    public int Alignment { get; }
    public long Used { get; private set; }
    public int Ranges => _used.Count;
    public long LargestFree => _free.Count == 0 ? 0 : _free.Values.Max();

    /// <summary>The offset of a range of at least <paramref name="length"/>, or -1 when no free range is long enough.</summary>
    public long Allocate(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        length = (length + Alignment - 1) / Alignment * Alignment;
        long at = -1, size = long.MaxValue;
        foreach (var (offset, free) in _free)
            if (free >= length && free < size) (at, size) = (offset, free);
        if (at < 0) return -1;
        _free.Remove(at);
        if (size > length) _free[at + length] = size - length;
        _used[at] = length;
        Used += length;
        return at;
    }

    /// <summary>Gives back a range by the offset <see cref="Allocate"/> returned.</summary>
    public void Free(long offset)
    {
        if (!_used.Remove(offset, out long length)) throw new ArgumentException($"no range at {offset}", nameof(offset));
        Used -= length;
        long before = -1;
        foreach (var (o, l) in _free)
        {
            if (o > offset) break;
            if (o + l == offset) before = o;
        }
        if (_free.Remove(offset + length, out long after)) length += after;
        if (before >= 0) _free[before] += length;
        else _free[offset] = length;
    }
}

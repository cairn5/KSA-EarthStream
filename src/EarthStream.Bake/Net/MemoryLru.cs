namespace EarthStream.Bake.Net;

/// <summary>Byte-capped LRU of immutable blocks. Thread-safe. Values are shared, never mutated.</summary>
internal sealed class MemoryLru(long capacityBytes)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Data)>> _map = new();
    private readonly LinkedList<(string Key, byte[] Data)> _list = new(); // first = most recent
    private long _bytes;

    public long Bytes { get { lock (_gate) return _bytes; } }

    public bool TryGet(string key, out byte[] data)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var n))
            {
                _list.Remove(n);
                _list.AddFirst(n);
                data = n.Value.Data;
                return true;
            }
        }
        data = [];
        return false;
    }

    public void Put(string key, byte[] data)
    {
        if (data.Length > capacityBytes) return;
        lock (_gate)
        {
            if (_map.Remove(key, out var old)) { _list.Remove(old); _bytes -= old.Value.Data.Length; }
            _map[key] = _list.AddFirst((key, data));
            _bytes += data.Length;
            while (_bytes > capacityBytes && _list.Last is { } last)
            {
                _list.RemoveLast();
                _map.Remove(last.Value.Key);
                _bytes -= last.Value.Data.Length;
            }
        }
    }
}

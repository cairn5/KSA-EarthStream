namespace EarthStream.Bake.Net;

/// <summary>
/// On-disk LRU of fetched blocks (exact requested ranges), capped in bytes.
/// Layout: <c>&lt;root&gt;\net\&lt;h2&gt;\&lt;hash&gt;\&lt;offset&gt;-&lt;length&gt;.blk</c> where hash = <see cref="CacheKey.Hash"/> of the URL,
/// h2 its first two chars (fan-out). Each file is a <see cref="CacheFile"/> container. Writes go to a unique
/// *.tmp name then rename. Recency is kept in memory (linked list) and mirrored in the file's last-write time
/// (best effort) so it survives restarts. The process holds the cache-root lock, so the index is authoritative.
/// </summary>
internal sealed class DiskBlockCache
{
    private readonly string _dir;
    private readonly long _cap;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Path, long Size)>> _map = new();
    private readonly LinkedList<(string Path, long Size)> _lru = new(); // first = most recent
    private long _total;

    public DiskBlockCache(string root, long capBytes)
    {
        _dir = Path.Combine(root, "net");
        _cap = capBytes;
        Directory.CreateDirectory(_dir);
        Scan();
    }

    public long TotalBytes { get { lock (_gate) return _total; } }
    public int FileCount { get { lock (_gate) return _map.Count; } }

    private void Scan()
    {
        var files = new List<(string Path, long Size, DateTime Time)>();
        foreach (var f in new DirectoryInfo(_dir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (f.Name.EndsWith(".tmp", StringComparison.Ordinal)) { try { f.Delete(); } catch (IOException) { } continue; }
            if (f.Name.EndsWith(".blk", StringComparison.Ordinal)) files.Add((f.FullName, f.Length, f.LastWriteTimeUtc));
        }
        foreach (var f in files.OrderBy(x => x.Time)) // oldest first -> ends up at the LRU end
        {
            _map[f.Path] = _lru.AddFirst((f.Path, f.Size));
            _total += f.Size;
        }
        lock (_gate) EvictLocked();
    }

    public string PathFor(string idHash, long offset, int length)
        => Path.Combine(_dir, idHash[..2], idHash, $"{offset}-{length}.blk");

    /// <summary>The block payload, or false. A corrupt/truncated file is deleted and reported as a miss.</summary>
    public bool TryGet(string path, out byte[] data)
    {
        data = [];
        var img = CacheFile.ReadAll(path);
        if (img == null) { Forget(path, delete: false); return false; }
        if (!CacheFile.TryDecode(img, out var payload)) { Forget(path, delete: true); return false; }
        lock (_gate)
        {
            if (_map.TryGetValue(path, out var n)) { _lru.Remove(n); _lru.AddFirst(n); }
        }
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        data = payload.ToArray(); // one copy so the cached image buffer (with header) is not retained
        return true;
    }

    public void Put(string path, byte[] data)
    {
        long size = CacheFile.HeaderSize + data.Length;
        if (size > _cap) return;
        try { CacheFile.WriteAtomic(path, CacheFile.Encode(data)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        lock (_gate)
        {
            if (_map.Remove(path, out var old)) { _lru.Remove(old); _total -= old.Value.Size; }
            _map[path] = _lru.AddFirst((path, size));
            _total += size;
            EvictLocked();
        }
    }

    private void EvictLocked()
    {
        while (_total > _cap && _lru.Last is { } last)
        {
            _lru.RemoveLast();
            _map.Remove(last.Value.Path);
            _total -= last.Value.Size;
            try { File.Delete(last.Value.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private void Forget(string path, bool delete)
    {
        lock (_gate)
        {
            if (_map.Remove(path, out var n)) { _lru.Remove(n); _total -= n.Value.Size; }
        }
        if (delete) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}

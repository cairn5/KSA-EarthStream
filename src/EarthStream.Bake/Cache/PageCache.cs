using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using EarthStream.Bake.Net;
using EarthStream.Core;

namespace EarthStream.Bake.Cache;

/// <summary>What the page cache holds for one (layer, page).</summary>
public enum PageCacheStatus
{
    /// <summary>Nothing (or a page from another bake version, which is deleted): bake it.</summary>
    Miss,
    /// <summary>A baked page.</summary>
    Hit,
    /// <summary>The layer has no data there (a persisted marker): never bake it again with this bake version.</summary>
    NoData,
}

/// <summary>One cached page: the pack blob and its header.</summary>
public readonly record struct CachedPage(byte[] Blob, bool IsConstant, int BakeVersion, DateTime BakedUtc);

/// <summary>Pages, markers and bytes of one layer in the cache.</summary>
public readonly record struct PageCacheLayerStats(int Pages, int NoData, long Bytes);

/// <summary>
/// The persistent on-demand page cache (design 10 §5): one file per baked page,
/// <c>&lt;root&gt;\pages\&lt;layer&gt;\f&lt;face&gt;\L&lt;level&gt;\&lt;y&gt;\&lt;x&gt;.espg</c>, and one tiny marker per page where the layer
/// has no data (<c>&lt;x&gt;.v&lt;bakeVersion&gt;.nodata</c>), so ocean and uncovered pages are not fetched again every
/// session. Least-recently-used byte cap over both.
/// <para>
/// Page file: a 28-byte header then the pack blob. Header (little-endian): magic "ESPG", format version u16
/// (<see cref="FormatVersion"/>), flags u16 (bit 0 = constant blob, as the pack flag), the layer's bake version i32,
/// bake time i64 (Unix ms, UTC), blob length i32, CRC-32 of the blob u32. A file that fails any check, or carries
/// another format or bake version, is deleted and reads as a miss, so the page is baked again.
/// </para>
/// <para>
/// Writes go to a unique temporary name and are renamed into place, so a crash never leaves half a page. The index
/// (sizes, recency, markers) lives in memory, built by a scan at start-up: the owner holds the cache-root lock
/// (<see cref="CacheRootLock"/>), so no other process changes the folder meanwhile. Recency is mirrored in the
/// files' last-write time (best effort) so it survives a restart. Thread-safe.
/// </para>
/// <para>
/// Kept levels: pages of a layer at or above (coarser than) its kept level (<see cref="DefaultKeepLevels"/>: the whole
/// Earth's Sentinel-2 to L7, about 6 GB) count toward the cap but are never evicted, even when they alone exceed it
/// (said once through the warning callback). Only deleting the layer removes them.
/// </para>
/// </summary>
public sealed partial class PageCache
{
    public const int FormatVersion = 1;
    public const int HeaderSize = 28;
    public const string PageExtension = ".espg";
    public const string NoDataExtension = ".nodata";
    private static readonly byte[] Magic = "ESPG"u8.ToArray();
    private static readonly byte[] NoDataMagic = "ESND"u8.ToArray();

    private enum Kind : byte { Page, NoData }

    private sealed class Entry(string path, string layer, PageKey key, long size, Kind kind, int version)
    {
        public readonly string Path = path;
        public readonly string Layer = layer;
        public readonly PageKey Key = key;
        public long Size = size;
        public readonly Kind Kind = kind;
        public readonly int Version = version; // markers only (pages carry theirs in the header)
        public LinkedListNode<Entry>? Node; // null while not indexed, and for kept entries, which are never evicted
        public bool Kept;
    }

    private sealed class LayerIndex
    {
        public readonly Dictionary<ulong, Entry> Pages = new();
        public readonly Dictionary<ulong, Entry> NoData = new();
        public long Bytes;
    }

    private readonly object _gate = new();
    private readonly LinkedList<Entry> _lru = new(); // first = most recent
    private readonly Dictionary<string, LayerIndex> _layers = new(StringComparer.OrdinalIgnoreCase);
    private long _total, _kept;
    private readonly Dictionary<string, int> _keep;
    private readonly Action<string>? _warn;
    private bool _overCapTold;

    /// <summary>
    /// The coarse Sentinel-2 of the whole Earth (both 10 m sources share L5..L8), kept for good: a craft can sweep the
    /// globe many times, and these are what shows wherever nothing finer has been made.
    /// </summary>
    public static IReadOnlyDictionary<string, int> DefaultKeepLevels { get; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["ondemand_s2"] = 7, ["ondemand_s2ei"] = 7 };

    /// <param name="root">The cache root (pages go under <c>root\pages</c>).</param>
    /// <param name="capBytes">Byte cap over every layer's pages and markers.</param>
    /// <param name="keepLevels">Per layer, the finest level whose pages are never evicted (null = none).</param>
    /// <param name="warn">Told once when the kept pages alone are over the cap.</param>
    public PageCache(string root, long capBytes, IReadOnlyDictionary<string, int>? keepLevels = null, Action<string>? warn = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capBytes);
        Root = Path.GetFullPath(root);
        Directory = Path.Combine(Root, "pages");
        _capBytes = capBytes;
        _keep = new Dictionary<string, int>(keepLevels ?? new Dictionary<string, int>(), StringComparer.OrdinalIgnoreCase);
        _warn = warn;
        System.IO.Directory.CreateDirectory(Directory);
        Scan();
    }

    /// <summary>Bytes of the pages and markers that are never evicted (<see cref="DefaultKeepLevels"/>).</summary>
    public long KeptBytes { get { lock (_gate) return _kept; } }

    /// <summary>True if pages of <paramref name="layer"/> at <paramref name="level"/> are never evicted.</summary>
    public bool IsKept(string layer, int level) => _keep.TryGetValue(layer, out int finest) && level <= finest;

    public string Root { get; }

    /// <summary>The <c>pages</c> folder.</summary>
    public string Directory { get; }

    private long _capBytes;

    /// <summary>The byte cap; <see cref="SetCapBytes"/> changes it while running.</summary>
    public long CapBytes { get { lock (_gate) return _capBytes; } }

    /// <summary>Changes the byte cap and evicts down to it at once (least recently used first).</summary>
    public void SetCapBytes(long capBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capBytes);
        lock (_gate)
        {
            _capBytes = capBytes;
            EvictLocked();
        }
    }

    /// <summary>Pages at this level and coarser are the last to go when the cache is full.</summary>
    public const int FloorLevel = 6;

    public long TotalBytes { get { lock (_gate) return _total; } }

    /// <summary>Files evicted by the cap so far.</summary>
    public long Evictions { get { lock (_gate) return _evictions; } }
    private long _evictions;

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex LayerRx();

    /// <summary>Throws unless <paramref name="layer"/> is a safe folder name.</summary>
    public static void ValidateLayerName(string layer)
    {
        if (!LayerRx().IsMatch(layer) || layer.StartsWith('.'))
            throw new ArgumentException($"layer name '{layer}' must be 1-64 chars of [A-Za-z0-9_.-], not starting with '.'", nameof(layer));
    }

    private string Folder(string layer, PageKey key) => Path.Combine(Directory, layer,
        "f" + key.Face.ToString(CultureInfo.InvariantCulture), "L" + key.Level.ToString(CultureInfo.InvariantCulture),
        key.Y.ToString(CultureInfo.InvariantCulture));

    /// <summary>Where the page of <paramref name="layer"/> at <paramref name="key"/> is stored.</summary>
    public string PathFor(string layer, PageKey key)
    {
        ValidateLayerName(layer);
        return Path.Combine(Folder(layer, key), key.X.ToString(CultureInfo.InvariantCulture) + PageExtension);
    }

    private string MarkerPath(string layer, PageKey key, int version) =>
        Path.Combine(Folder(layer, key), string.Create(CultureInfo.InvariantCulture, $"{key.X}.v{version}{NoDataExtension}"));

    // ---- reads ----

    /// <summary>True if a page file (of any bake version) is indexed. Cheap, no IO.</summary>
    public bool Contains(string layer, PageKey key)
    {
        // Not for the game's main thread: see TryContains.
        lock (_gate) return _layers.TryGetValue(layer, out var l) && l.Pages.ContainsKey(key.Value);
    }

    /// <summary>
    /// True if the page or one of its ancestors down to <paramref name="minLevel"/> has a no-data marker of
    /// <paramref name="bakeVersion"/>. A no-data page has no data anywhere under it (no source covers it, or it is
    /// all open water), so the camera walk need not descend there. One lock, no IO.
    /// </summary>
    public bool IsNoDataAtOrAbove(string layer, PageKey key, int bakeVersion, int minLevel)
    {
        lock (_gate)
        {
            if (!_layers.TryGetValue(layer, out var l) || l.NoData.Count == 0) return false;
            for (PageKey k = key; ; k = k.Parent)
            {
                if (l.NoData.TryGetValue(k.Value, out var e) && e.Version == bakeVersion) return true;
                if (k.Level <= Math.Max(0, minLevel)) return false;
            }
        }
    }

    /// <summary>True if a no-data marker of <paramref name="bakeVersion"/> is indexed. Cheap, no IO.</summary>
    public bool IsNoData(string layer, PageKey key, int bakeVersion)
    {
        lock (_gate)
            return _layers.TryGetValue(layer, out var l) && l.NoData.TryGetValue(key.Value, out var e) && e.Version == bakeVersion;
    }

    /// <summary>
    /// Looks the page up: a no-data marker of this version, a page of this version (read and checked), or a miss.
    /// A corrupt page, or one of another format or bake version, is deleted and reported as a miss.
    /// </summary>
    public PageCacheStatus TryGet(string layer, PageKey key, int bakeVersion, out CachedPage page)
    {
        page = default;
        Entry? entry;
        lock (_gate)
        {
            if (!_layers.TryGetValue(layer, out var l)) return PageCacheStatus.Miss;
            if (l.NoData.TryGetValue(key.Value, out var marker) && marker.Version == bakeVersion)
            {
                Touch(marker);
                return PageCacheStatus.NoData;
            }
            if (!l.Pages.TryGetValue(key.Value, out entry)) return PageCacheStatus.Miss;
        }

        byte[]? image = CacheFile.ReadAll(entry.Path);
        if (image == null)
        {
            Forget(entry, delete: false); // vanished (evicted or deleted under us)
            return PageCacheStatus.Miss;
        }
        if (!TryDecode(image, out page) || page.BakeVersion != bakeVersion)
        {
            page = default;
            Forget(entry, delete: true);
            return PageCacheStatus.Miss;
        }
        lock (_gate) Touch(entry);
        try { File.SetLastWriteTimeUtc(entry.Path, DateTime.UtcNow); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return PageCacheStatus.Hit;
    }

    /// <summary>Encodes a page file image (header + blob).</summary>
    public static byte[] Encode(ReadOnlySpan<byte> blob, bool constant, int bakeVersion, DateTime bakedUtc)
    {
        var buf = new byte[HeaderSize + blob.Length];
        Magic.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4), FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6), (ushort)(constant ? 1 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8), bakeVersion);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(12), new DateTimeOffset(bakedUtc.ToUniversalTime()).ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20), blob.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24), Crc32.Compute(blob));
        blob.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    /// <summary>Checks and splits a page file image. False for any damage or another format version.</summary>
    public static bool TryDecode(byte[] image, out CachedPage page)
    {
        page = default;
        if (image.Length < HeaderSize || !image.AsSpan(0, 4).SequenceEqual(Magic)) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(4)) != FormatVersion) return false;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(6));
        int version = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(8));
        long ms = BinaryPrimitives.ReadInt64LittleEndian(image.AsSpan(12));
        int len = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(20));
        if (len < 0 || len != image.Length - HeaderSize) return false;
        var blob = image.AsSpan(HeaderSize, len);
        if (Crc32.Compute(blob) != BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(24))) return false;
        if ((flags & 1) != 0 && len != 4) return false;
        DateTime when;
        try { when = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime; }
        catch (ArgumentOutOfRangeException) { return false; }
        page = new CachedPage(blob.ToArray(), (flags & 1) != 0, version, when);
        return true;
    }

    // ---- writes ----

    /// <summary>Stores a baked page (atomically replacing any older one) and removes a no-data marker there.</summary>
    /// <exception cref="IOException">The disk refused the write (full, permissions); the cache is unchanged.</exception>
    public void Put(string layer, PageKey key, int bakeVersion, byte[] blob, bool constant, DateTime? bakedUtc = null)
    {
        string path = PathFor(layer, key);
        byte[] image = Encode(blob, constant, bakeVersion, bakedUtc ?? DateTime.UtcNow);
        WriteAtomic(path, image);
        Entry? marker;
        lock (_gate)
        {
            var l = Layer(layer);
            l.NoData.TryGetValue(key.Value, out marker);
            if (l.Pages.TryGetValue(key.Value, out var old)) RemoveLocked(old);
            AddLocked(new Entry(path, layer, key, image.Length, Kind.Page, bakeVersion));
            if (marker != null) RemoveLocked(marker);
            EvictLocked();
        }
        if (marker != null) TryDelete(marker.Path);
    }

    /// <summary>Records that <paramref name="layer"/> has no data at <paramref name="key"/> for this bake version.</summary>
    public void PutNoData(string layer, PageKey key, int bakeVersion)
    {
        ValidateLayerName(layer);
        string path = MarkerPath(layer, key, bakeVersion);
        var content = new byte[8];
        NoDataMagic.CopyTo(content, 0);
        BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(4), bakeVersion);
        WriteAtomic(path, content);
        Entry? page, oldMarker;
        lock (_gate)
        {
            var l = Layer(layer);
            l.Pages.TryGetValue(key.Value, out page);
            l.NoData.TryGetValue(key.Value, out oldMarker);
            if (page != null) RemoveLocked(page);
            if (oldMarker != null) RemoveLocked(oldMarker);
            AddLocked(new Entry(path, layer, key, content.Length, Kind.NoData, bakeVersion));
            EvictLocked();
        }
        if (page != null) TryDelete(page.Path);
        if (oldMarker != null && !string.Equals(oldMarker.Path, path, StringComparison.OrdinalIgnoreCase)) TryDelete(oldMarker.Path);
    }

    /// <summary>
    /// Writes to a unique temporary name in the same folder, then renames over the target. Windows refuses the rename
    /// for a moment while another thread replaces or reads the same file, so the rename is retried a few times.
    /// </summary>
    /// <exception cref="IOException">The write or the last rename failed; the temporary file is removed.</exception>
    private static void WriteAtomic(string path, byte[] image)
    {
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, image);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception e) when (attempt < 6 && e is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(5 << attempt);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            throw e as IOException ?? new IOException(e.Message, e);
        }
    }

    /// <summary>Deletes the page and marker of one key, if any.</summary>
    public void Remove(string layer, PageKey key)
    {
        Entry? page = null, marker = null;
        lock (_gate)
        {
            if (!_layers.TryGetValue(layer, out var l)) return;
            if (l.Pages.TryGetValue(key.Value, out page)) RemoveLocked(page);
            if (l.NoData.TryGetValue(key.Value, out marker)) RemoveLocked(marker);
        }
        if (page != null) TryDelete(page.Path);
        if (marker != null) TryDelete(marker.Path);
    }

    /// <summary>
    /// Deletes every page and marker of <paramref name="layer"/> (its whole folder). Callers stop the layer's bakes
    /// first; a write racing this may leave a page behind, which the next scan indexes again.
    /// </summary>
    public void DeleteLayer(string layer)
    {
        ValidateLayerName(layer);
        lock (_gate)
        {
            if (_layers.Remove(layer, out var l))
                foreach (var e in l.Pages.Values.Concat(l.NoData.Values))
                {
                    if (e.Node != null) _lru.Remove(e.Node);
                    e.Node = null;
                    if (e.Kept) _kept -= e.Size;
                    _total -= e.Size;
                }
        }
        string dir = Path.Combine(Directory, layer);
        DeleteTree(dir);
    }

    /// <summary>
    /// Before the cache is opened: if the pages of <paramref name="layer"/> were made with another bake version than
    /// <paramref name="bakeVersion"/> (or nobody wrote down which), moves them aside for <see cref="DeleteRetired"/>.
    /// </summary>
    internal static void Retire(string root, string layer, int bakeVersion)
    {
        string pages = System.IO.Path.Combine(root, "pages"), folder = System.IO.Path.Combine(pages, layer), stamp = folder + ".version";
        string now = bakeVersion.ToString(CultureInfo.InvariantCulture);
        try
        {
            if (File.Exists(stamp) && File.ReadAllText(stamp) == now) return;
            if (System.IO.Directory.Exists(folder))
            {
                string old = System.IO.Path.Combine(root, "old");
                System.IO.Directory.CreateDirectory(old);
                System.IO.Directory.Move(folder, System.IO.Path.Combine(old, layer + "." + Guid.NewGuid().ToString("N")));
            }
            System.IO.Directory.CreateDirectory(pages);
            File.WriteAllText(stamp, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not moved: each old page is dropped when it is read, as ever.
        }
    }

    /// <summary>Deletes what <see cref="Retire"/> moved aside, on a thread of its own: it can be gigabytes.</summary>
    internal static void DeleteRetired(string root)
    {
        string old = System.IO.Path.Combine(root, "old");
        if (!System.IO.Directory.Exists(old)) return;
        new Thread(() => DeleteTree(old)) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "EarthStream old pages" }.Start();
    }

    /// <summary>Deletes a folder tree, retrying briefly when a file is momentarily in use. Best effort.</summary>
    internal static void DeleteTree(string dir)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) { Thread.Sleep(50 * (attempt + 1)); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 * (attempt + 1)); }
        }
        // Last try: delete what can be deleted, leave the rest (it is no longer indexed, so it does not count).
        try
        {
            foreach (string f in System.IO.Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) TryDelete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// <see cref="Contains"/> for the game's main thread: false (ask again later) when another thread holds the index. The
    /// bake threads run at the lowest priority and can lose the processor while they hold it.
    /// </summary>
    public bool TryContains(string layer, PageKey key, out bool cached)
    {
        cached = false;
        if (!Monitor.TryEnter(_gate)) return false;
        try
        {
            cached = _layers.TryGetValue(layer, out var l) && l.Pages.ContainsKey(key.Value);
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>As <see cref="TryContains"/>, and whether <see cref="IsNoDataAtOrAbove"/> holds.</summary>
    public bool TryKnown(string layer, PageKey key, int bakeVersion, int minLevel, out bool cached, out bool noData)
    {
        cached = noData = false;
        if (!Monitor.TryEnter(_gate)) return false;
        try
        {
            cached = _layers.TryGetValue(layer, out var l) && l.Pages.ContainsKey(key.Value);
            noData = !cached && IsNoDataAtOrAbove(layer, key, bakeVersion, minLevel);
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public PageCacheLayerStats Stats(string layer)
    {
        lock (_gate)
            return _layers.TryGetValue(layer, out var l) ? new PageCacheLayerStats(l.Pages.Count, l.NoData.Count, l.Bytes) : default;
    }

    /// <summary>The layers that have anything in the cache (including ones no longer registered).</summary>
    public IReadOnlyList<string> LayerNames { get { lock (_gate) return _layers.Keys.ToArray(); } }

    // ---- index ----

    private LayerIndex Layer(string layer)
    {
        if (!_layers.TryGetValue(layer, out var l)) _layers[layer] = l = new LayerIndex();
        return l;
    }

    private void AddLocked(Entry e)
    {
        var l = Layer(e.Layer);
        (e.Kind == Kind.Page ? l.Pages : l.NoData)[e.Key.Value] = e;
        e.Kept = IsKept(e.Layer, e.Key.Level);
        if (e.Kept) _kept += e.Size; // out of the LRU list: never a candidate
        else e.Node = _lru.AddFirst(e);
        l.Bytes += e.Size;
        _total += e.Size;
    }

    private void RemoveLocked(Entry e)
    {
        if (!_layers.TryGetValue(e.Layer, out var l)) return;
        var map = e.Kind == Kind.Page ? l.Pages : l.NoData;
        if (!map.TryGetValue(e.Key.Value, out var current) || !ReferenceEquals(current, e)) return;
        map.Remove(e.Key.Value);
        if (e.Node != null) _lru.Remove(e.Node);
        e.Node = null;
        if (e.Kept) _kept -= e.Size;
        l.Bytes -= e.Size;
        _total -= e.Size;
    }

    private void Touch(Entry e)
    {
        if (e.Node == null) return;
        _lru.Remove(e.Node);
        _lru.AddFirst(e.Node);
    }

    private void Forget(Entry e, bool delete)
    {
        lock (_gate) RemoveLocked(e);
        if (delete) TryDelete(e.Path);
    }

    private void EvictLocked()
    {
        // Oldest first, but the coarse ground of the whole world stays (about 1 GB): it is what shows wherever nothing
        // else has been made yet. Only when nothing finer is left does it go. Kept pages are not in the list at all.
        var last = _lru.Last;
        bool floorToo = false;
        while (_total > _capBytes)
        {
            if (last == null)
            {
                if (floorToo || _lru.Last == null)
                {
                    if (_lru.Last == null && _kept > _capBytes && !_overCapTold)
                    {
                        _overCapTold = true;
                        _warn?.Invoke(string.Create(CultureInfo.InvariantCulture,
                            $"the pages kept for good (the whole Earth's coarse imagery) take {_kept / 1073741824.0:0.0} GB, more than the cache limit of {_capBytes / 1073741824.0:0.0} GB; they stay, nothing else is kept"));
                    }
                    return;
                }
                (floorToo, last) = (true, _lru.Last);
            }
            var e = last.Value;
            last = last.Previous;
            if (!floorToo && e.Key.Level <= FloorLevel) continue;
            RemoveLocked(e);
            _evictions++;
            TryDelete(e.Path);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Builds the index from the folder: pages and markers by path, oldest last-write time at the LRU end.</summary>
    private void Scan()
    {
        var found = new List<(Entry Entry, DateTime Time)>();
        foreach (var layerDir in new DirectoryInfo(Directory).EnumerateDirectories())
        {
            if (!LayerRx().IsMatch(layerDir.Name)) continue;
            IEnumerable<FileInfo> files;
            try { files = layerDir.EnumerateFiles("*", SearchOption.AllDirectories).ToList(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var f in files)
            {
                if (f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) { TryDelete(f.FullName); continue; }
                if (TryParsePath(layerDir.FullName, f.FullName, out var key, out var kind, out int version))
                    found.Add((new Entry(f.FullName, layerDir.Name, key, f.Length, kind, version), f.LastWriteTimeUtc));
            }
        }
        lock (_gate)
        {
            foreach (var (e, _) in found.OrderBy(x => x.Time)) // oldest first, so it ends up at the LRU end
            {
                var l = Layer(e.Layer);
                var map = e.Kind == Kind.Page ? l.Pages : l.NoData;
                if (map.TryGetValue(e.Key.Value, out var dup)) RemoveLocked(dup); // two marker versions: keep the newer
                AddLocked(e);
            }
            EvictLocked();
        }
    }

    /// <summary>Parses <c>f&lt;face&gt;\L&lt;level&gt;\&lt;y&gt;\&lt;x&gt;.espg</c> or <c>...\&lt;x&gt;.v&lt;n&gt;.nodata</c> under a layer folder.</summary>
    private static bool TryParsePath(string layerDir, string file, out PageKey key, out Kind kind, out int version)
    {
        key = default;
        kind = Kind.Page;
        version = 0;
        string rel = Path.GetRelativePath(layerDir, file);
        string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length != 4) return false;
        if (parts[0].Length < 2 || parts[0][0] != 'f' || !int.TryParse(parts[0].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int face)) return false;
        if (parts[1].Length < 2 || parts[1][0] != 'L' || !int.TryParse(parts[1].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int level)) return false;
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int y)) return false;
        string name = parts[3];
        string xText;
        if (name.EndsWith(PageExtension, StringComparison.OrdinalIgnoreCase))
        {
            xText = name[..^PageExtension.Length];
        }
        else if (name.EndsWith(NoDataExtension, StringComparison.OrdinalIgnoreCase))
        {
            string stem = name[..^NoDataExtension.Length];
            int dot = stem.IndexOf(".v", StringComparison.Ordinal);
            if (dot < 1 || !int.TryParse(stem.AsSpan(dot + 2), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out version)) return false;
            xText = stem[..dot];
            kind = Kind.NoData;
        }
        else return false;
        if (!int.TryParse(xText, NumberStyles.None, CultureInfo.InvariantCulture, out int x)) return false;
        if (face is < 0 or >= CubeMap.FaceCount || level is < 0 or > PageLayout.MaxLevel) return false;
        if (x >= 1 << level || y >= 1 << level) return false;
        key = new PageKey(face, level, x, y);
        return true;
    }
}

using System.Collections.Concurrent;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Packs;

/// <summary>
/// A layer directory on disk (<c>layer.json</c> plus <c>f&lt;face&gt;/L&lt;level&gt;.pack</c>), read as an
/// <see cref="IPageSource"/>.
/// <para>
/// Pack files open lazily on first use and stay open. A missing pack file means "no pages at that face and
/// level", not an error. Opening reads the whole index, so call <see cref="Preload"/> from a worker at start-up
/// to keep that IO off the main thread.
/// </para>
/// <para>
/// Assumption, used by <see cref="MayHaveData"/>: the pyramid is closed upward, i.e. every stored page above
/// <see cref="LayerInfo.MinLevel"/> has its parent stored too. A baker that downsamples from the finest level
/// produces exactly that.
/// </para>
/// Dispose only after every IO worker using this layer has stopped.
/// </summary>
public sealed class PackLayer : IPageSource, IDisposable
{
    private readonly PackSlot[,] _packs;
    private readonly ConcurrentDictionary<ulong, bool> _mayHaveDataBelowMin = new();

    public string Directory { get; }
    public LayerInfo Info { get; }

    /// <summary>Pack files that failed to open (treated as missing). Drain and log these from the mod.</summary>
    public ConcurrentQueue<string> Errors { get; } = new();

    private sealed class PackSlot
    {
        public readonly Lock Gate = new();
        public bool Resolved;
        public PackFile? File;
    }

    private PackLayer(string directory, LayerInfo info)
    {
        Directory = directory;
        Info = info;
        _packs = new PackSlot[CubeMap.FaceCount, PageLayout.MaxLevel + 1];
        for (int f = 0; f < CubeMap.FaceCount; f++)
        for (int l = 0; l <= PageLayout.MaxLevel; l++)
            _packs[f, l] = new PackSlot();
    }

    /// <summary>Reads and validates <c>layer.json</c>. Pack files are opened later, on demand.</summary>
    public static PackLayer Open(string directory)
    {
        string jsonPath = Path.Combine(directory, LayerInfo.FileName);
        var info = LayerInfo.Parse(File.ReadAllText(jsonPath));
        info.Validate();
        return new PackLayer(directory, info);
    }

    /// <summary>Opens every pack file now (reads all indexes). Safe to call from a background thread.</summary>
    public void Preload()
    {
        for (int f = 0; f < CubeMap.FaceCount; f++)
        for (int l = Info.MinLevel; l <= Info.MaxLevel; l++)
            GetPack(f, l);
    }

    /// <summary>The pack for (face, level), or null if the layer has no pages there.</summary>
    public PackFile? GetPack(int face, int level)
    {
        if (level < Info.MinLevel || level > Info.MaxLevel) return null;
        var slot = _packs[face, level];
        lock (slot.Gate)
        {
            if (!slot.Resolved)
            {
                string path = PackFormat.PackPath(Directory, face, level);
                try
                {
                    slot.File = File.Exists(path) ? PackFile.Open(path, face, level) : null;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // Fail soft: a bad pack behaves like a missing one, and the reason is kept for the mod to log.
                    slot.File = null;
                    Errors.Enqueue($"{path}: {ex.Message}");
                }
                slot.Resolved = true;
            }
            return slot.File;
        }
    }

    public bool HasPage(PageKey key) => GetPack(key.Face, key.Level)?.Contains(key) == true;

    public bool MayHaveData(PageKey key)
    {
        if (key.Level > Info.MaxLevel) return false;
        if (key.Level >= Info.MinLevel) return HasPage(key);

        // Above the stored range: look for any descendant at MinLevel. Memoised, because coarse nodes are
        // visited every frame and the answer never changes.
        if (_mayHaveDataBelowMin.TryGetValue(key.Value, out bool cached)) return cached;
        var pack = GetPack(key.Face, Info.MinLevel);
        bool any = false;
        if (pack != null)
        {
            int shift = Info.MinLevel - key.Level;
            int x0 = key.X << shift, y0 = key.Y << shift;
            int span = (1 << shift) - 1;
            any = pack.AnyInRect(x0, y0, x0 + span, y0 + span);
        }
        _mayHaveDataBelowMin[key.Value] = any;
        return any;
    }

    public PageLoadStatus Load(PageKey key, Span<byte> rgba)
    {
        var pack = GetPack(key.Face, key.Level);
        if (pack == null) return PageLoadStatus.Missing;
        return pack.TryLoad(key, rgba) ? PageLoadStatus.Loaded : PageLoadStatus.Missing;
    }

    public void Dispose()
    {
        foreach (var slot in _packs)
        {
            lock (slot.Gate)
            {
                slot.File?.Dispose();
                slot.File = null;
                slot.Resolved = true;
            }
        }
    }
}

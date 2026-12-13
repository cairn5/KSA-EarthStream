using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;

namespace EarthStream.Streaming;

/// <summary>
/// Every layer found under the pyramid root (format.md §3: one folder per layer, each with a layer.json), grouped
/// by kind. A folder that does not open is reported and skipped; the rest still stream.
/// </summary>
public sealed class LayerCatalog : IDisposable
{
    private readonly List<PackLayer> _all = new();

    public string Root { get; }
    public IReadOnlyList<PackLayer> All => _all;
    public IEnumerable<PackLayer> OfKind(string kind) => _all.Where(l => l.Info.Kind == kind);

    private LayerCatalog(string root) => Root = root;

    /// <summary>Opens each layer folder under <paramref name="root"/>. Never throws for a bad layer; see <paramref name="log"/>.</summary>
    public static LayerCatalog Open(string root, Action<string> log)
    {
        var catalog = new LayerCatalog(root);
        if (!Directory.Exists(root))
        {
            log($"pyramid folder {root} does not exist; nothing to stream");
            return catalog;
        }

        // Sorted so the log and the stack order of equal priorities are the same on every run.
        foreach (string dir in Directory.GetDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(Path.Combine(dir, LayerInfo.FileName)))
                continue;
            try
            {
                PackLayer layer = PackLayer.Open(dir);
                catalog._all.Add(layer);
                log($"layer {layer.Info.Name}: {layer.Info.Kind}, L{layer.Info.MinLevel}..L{layer.Info.MaxLevel}, priority {layer.Info.Priority}");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                log($"layer folder {dir} skipped: {ex.Message}");
            }
        }
        return catalog;
    }

    /// <summary>Reads every pack index now (call on a worker), then reports packs that failed to open.</summary>
    public void Preload(Action<string> log)
    {
        foreach (PackLayer layer in _all)
        {
            layer.Preload();
            while (layer.Errors.TryDequeue(out string? error))
                log($"layer {layer.Info.Name}: {error}");
        }
    }

    /// <summary>
    /// The albedo layers as one page source: composited by priority on the IO workers and gap-filled from coarser
    /// levels of lower layers (<see cref="CoverageFillSource"/>). Null if there is no albedo layer.
    /// </summary>
    public CoverageFillSource? CreateAlbedoSource(int baseMaxLevel = -1)
    {
        PackLayer[] albedo = OfKind("albedo").ToArray();
        return albedo.Length == 0 ? null : new CoverageFillSource(LayerStack.FromPackLayers(albedo), baseMaxLevel);
    }

    /// <summary>
    /// The base-class max level B (format.md §4): the highest maxLevel of the albedo layers that start at
    /// <paramref name="clipMinLevel"/>, provided some other albedo layer (a detail layer) goes finer. -1 if there is no
    /// such split, in which case the IO-side fill behaves as before and the shader skips the base lookup.
    /// </summary>
    public int AutoBaseMaxLevel(int clipMinLevel)
    {
        PackLayer[] albedo = OfKind("albedo").ToArray();
        int b = albedo.Where(l => l.Info.MinLevel <= clipMinLevel).Select(l => l.Info.MaxLevel).DefaultIfEmpty(-1).Max();
        if (b < 0) return -1;
        bool detail = albedo.Any(l => l.Info.MinLevel > b);
        return detail ? b : -1;
    }

    public void Dispose()
    {
        foreach (PackLayer layer in _all)
            layer.Dispose();
        _all.Clear();
    }
}

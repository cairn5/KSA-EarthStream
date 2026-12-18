using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;

namespace EarthStream.Streaming;

/// <summary>
/// An albedo layer that is not a pack folder (an on-demand layer, design 10): registered beside the pack layers at
/// start-up and composited with them by priority.
/// </summary>
public sealed record ExtraAlbedoLayer(string Name, IPageSource Source, int Priority, int MinLevel, int MaxLevel);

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
            log($"no local pyramid at {root}: the imagery comes on demand only");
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
    /// The albedo pack layers not left out by <paramref name="skip"/>, plus <paramref name="extra"/> layers, as one
    /// filled source: highest priority first (equal priorities: pack layers before extra ones, then by name). Null if
    /// nothing is left.
    /// </summary>
    public CoverageFillSource? CreateAlbedoSource(int baseMaxLevel, IReadOnlyList<ExtraAlbedoLayer> extra, Func<PackLayer, bool>? skip = null)
    {
        var layers = OfKind("albedo").Where(l => skip == null || !skip(l))
            .Select(l => (Source: (IPageSource)l, l.Info.Priority, Order: 0, l.Info.Name))
            .Concat(extra.Select(e => (Source: e.Source, e.Priority, Order: 1, e.Name)))
            .OrderByDescending(l => l.Priority).ThenBy(l => l.Order).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .Select(l => l.Source)
            .ToArray();
        return layers.Length == 0 ? null : new CoverageFillSource(new LayerStack(layers), baseMaxLevel);
    }

    /// <summary>
    /// The base-class max level B (format.md §4): the highest maxLevel of the albedo layers that start at
    /// <paramref name="clipMinLevel"/>, provided some other albedo layer (a detail layer) goes finer. -1 if there is no
    /// such split, in which case the IO-side fill behaves as before and the shader skips the base lookup.
    /// </summary>
    public int AutoBaseMaxLevel(int clipMinLevel) =>
        AutoBaseMaxLevel(OfKind("albedo").Select(l => (l.Info.MinLevel, l.Info.MaxLevel)), clipMinLevel);

    /// <summary>
    /// Base-class max level B from level ranges: the highest maxLevel of the layers that start at
    /// <paramref name="clipMinLevel"/> (the base class: Landsat, or the on-demand Sentinel-2 layer), provided some layer
    /// goes finer than B (the detail class: aerials). A detail layer may start at or below B (the on-demand aerials start
    /// at L11, inside Sentinel-2's L5..L12): its pages up to B are composited with the base on the IO side as before, and
    /// only its pages finer than B keep their own alpha for the shader's base composite. -1 if there is no split.
    /// </summary>
    public static int AutoBaseMaxLevel(IEnumerable<(int MinLevel, int MaxLevel)> albedo, int clipMinLevel)
    {
        var ranges = albedo.ToArray();
        int b = ranges.Where(l => l.MinLevel <= clipMinLevel).Select(l => l.MaxLevel).DefaultIfEmpty(-1).Max();
        if (b < 0) return -1;
        bool detail = ranges.Any(l => l.MaxLevel > b);
        return detail ? b : -1;
    }

    public void Dispose()
    {
        foreach (PackLayer layer in _all)
            layer.Dispose();
        _all.Clear();
    }
}

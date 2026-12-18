using EarthStream.Core.Packs;

namespace EarthStream.Core.Heights;

/// <summary>
/// The launch sites' ground that ships with the mod, so that it is there before a craft is: no network, no wait, and nothing that
/// moves under a craft later. On disk <c>Ground\&lt;site&gt;\&lt;layer&gt;\</c> in the pack format, made by <c>prefetch bundle</c>.
/// <para>A site's layer bears the name of a streamed height layer when its pages are that layer's own (the Cape): they are published
/// from the start, the streaming finds them there and only adds finer ones, and saves name them like any other page. Any other name
/// (Starbase's hand-made ground) is a height layer by itself.</para>
/// </summary>
public sealed class BundledGround : IDisposable
{
    private readonly List<PackLayer> _packs = [];

    private BundledGround() { }

    /// <summary>The distinct layers, each with one pack or more (one per site).</summary>
    public IEnumerable<string> Names => _packs.Select(p => p.Info.Name).Distinct();

    public static bool Exists(string folder) =>
        Directory.Exists(folder) && Directory.EnumerateDirectories(folder).Any(s => Directory.EnumerateDirectories(s).Any(l => File.Exists(Path.Combine(l, LayerInfo.FileName))));

    /// <summary>Opens what is there and reads the indexes. A damaged layer is left out and named in the log; never throws for one.</summary>
    /// <param name="skip">Layers not wanted: the player has the full one.</param>
    public static BundledGround Open(string folder, Func<string, bool> skip, Action<string> log)
    {
        var ground = new BundledGround();
        if (!Exists(folder)) return ground;
        foreach (string site in Directory.GetDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
        foreach (string dir in Directory.GetDirectories(site).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(Path.Combine(dir, LayerInfo.FileName))) continue;
            PackLayer? pack = null;
            try
            {
                pack = PackLayer.Open(dir);
                if (skip(pack.Info.Name))
                {
                    pack.Dispose();
                    continue;
                }
                if (pack.Info.Kind != LayerInfo.KindHeight) throw new InvalidDataException($"kind '{pack.Info.Kind}', not '{LayerInfo.KindHeight}'");
                if (pack.Info.MinLevel < ClipmapLayout.MinLevel || pack.Info.MaxLevel > ClipmapLayout.MaxLevel) throw new InvalidDataException($"levels {pack.Info.MinLevel}..{pack.Info.MaxLevel}");
                pack.Preload();
                if (pack.Errors.TryPeek(out string? error)) throw new InvalidDataException(error);
                ground._packs.Add(pack);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                pack?.Dispose();
                log($"the ground in {dir} is left out: {ex.Message}");
            }
        }
        return ground;
    }

    public LayerInfo Info(string layer) => _packs.First(p => p.Info.Name == layer).Info;

    public bool Holds(string layer, PageKey key)
    {
        foreach (var p in _packs)
            if (p.Info.Name == layer && p.HasPage(key)) return true;
        return false;
    }

    /// <summary>The decoded page, or null when no site has it. Any thread.</summary>
    public byte[]? Load(string layer, PageKey key)
    {
        foreach (var p in _packs)
        {
            if (p.Info.Name != layer || !p.HasPage(key)) continue;
            var rgba = new byte[PageLayout.PageBytes];
            if (p.Load(key, rgba) == Streaming.PageLoadStatus.Loaded) return rgba;
        }
        return null;
    }

    /// <summary>Every page of a layer, once each.</summary>
    public IReadOnlyCollection<PageKey> Keys(string layer)
    {
        var keys = new HashSet<PageKey>();
        foreach (var p in _packs)
        {
            if (p.Info.Name != layer) continue;
            for (int f = 0; f < CubeMap.FaceCount; f++)
            for (int l = p.Info.MinLevel; l <= p.Info.MaxLevel; l++)
                if (p.GetPack(f, l) is { } pack)
                    foreach (ulong k in pack.Keys) keys.Add(PageKey.FromValue(k));
        }
        return keys;
    }

    /// <summary>Gives a streamed layer its pages of the sites: readable now, and always these, whatever its cache holds.</summary>
    public void AddTo(DynamicHeightLayer layer)
    {
        layer.Loader = Over(layer.Name, layer.Loader);
        layer.Publish(Keys(layer.Name));
    }

    /// <summary>A loader that looks here first.</summary>
    public Func<PageKey, byte[]?> Over(string layer, Func<PageKey, byte[]?> rest) => key => Load(layer, key) ?? rest(key);

    /// <summary>A layer of its own, every page published.</summary>
    public DynamicHeightLayer CreateLayer(string name)
    {
        var info = Info(name);
        var layer = new DynamicHeightLayer(name, info.MinLevel, info.MaxLevel, info.Priority, key => Load(name, key));
        layer.Publish(Keys(name));
        return layer;
    }

    /// <summary>Only once nobody reads the ground any more.</summary>
    public void Dispose()
    {
        foreach (var p in _packs) p.Dispose();
        _packs.Clear();
    }
}

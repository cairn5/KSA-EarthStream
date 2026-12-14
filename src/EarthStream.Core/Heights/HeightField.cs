namespace EarthStream.Core.Heights;

/// <summary>
/// The CPU answer of the height layers (design 09 §2.2): what physics stands on. It always reads the finest level on
/// disk at a point, never what happens to be streamed, so the answer for a point does not change after arming.
/// Thread-safe; any number of physics threads may sample at once.
/// </summary>
public sealed class HeightField
{
    private readonly HeightLayerSet _layers;
    private readonly HeightPageStore _store;
    private readonly Func<int, PageKey, byte[]?> _getPage;
    private volatile bool _active;

    public HeightField(HeightLayerSet layers, HeightPageStore store)
    {
        _layers = layers;
        _store = store;
        _getPage = _store.GetForSampler;   // one delegate for the session: a sample allocates nothing
    }

    /// <summary>Off until the arming frame; while off, <see cref="TrySample"/> answers false (stock).</summary>
    public bool Active { get => _active; set => _active = value; }

    /// <summary>
    /// Layer height (metres above KSA 0 m) and coverage at a CCF direction. False outside every height layer, or while
    /// not <see cref="Active"/>. A page that fails to load is answered from its finest loadable ancestor.
    /// </summary>
    public bool TrySample(Vec3d dirCcf, out float heightM, out float coverage)
    {
        heightM = 0;
        coverage = 0;
        if (!_active) return false;
        int face = CubeMap.DirectionToFaceUv(dirCcf, out double u, out double v);
        return Sample(_layers, face, u, v, int.MaxValue, _getPage, out heightM, out coverage);
    }

    /// <summary>The level <see cref="TrySample"/> reads at a direction (ignoring load failures), or -1.</summary>
    public int FinestLevelAt(Vec3d dirCcf)
    {
        int face = CubeMap.DirectionToFaceUv(dirCcf, out double u, out double v);
        int layer = _layers.LayerAt(face, u, v);
        return layer < 0 ? -1 : _layers.FinestLevel(layer, face, u, v);
    }

    /// <summary>
    /// The sampling rule shared by the field and the composer: the winning layer at (u, v), its finest level up to
    /// <paramref name="maxLevel"/>, then coarser levels while a page fails; bilinear with <see cref="HeightSampling.Bilinear"/>.
    /// </summary>
    internal static bool Sample(HeightLayerSet layers, int face, double u, double v, int maxLevel,
        Func<int, PageKey, byte[]?> getPage, out float heightM, out float coverage)
    {
        heightM = 0;
        coverage = 0;
        int layer = layers.LayerAt(face, u, v);
        if (layer < 0) return false;
        int finest = Math.Min(layers.FinestLevel(layer, face, u, v), maxLevel);
        for (int level = finest; level >= layers.Layers[layer].MinLevel; level--)
        {
            var key = PageKey.FromFaceUv(face, u, v, level);
            var page = getPage(layer, key);
            if (page == null) continue;
            HeightSampling.Bilinear(page, HeightSampling.ImageCoord(u, level, key.X), HeightSampling.ImageCoord(v, level, key.Y),
                out heightM, out coverage);
            return true;
        }
        return false;
    }
}

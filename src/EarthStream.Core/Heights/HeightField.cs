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

    /// <summary>
    /// Section 10.8: true when the answer at <paramref name="dirCcf"/> is a layer of priority above
    /// <paramref name="priority"/> with full coverage, so no page of a lower layer can change it. Works whether or not
    /// the field is <see cref="Active"/>.
    /// </summary>
    public bool FullyCoveredAbove(Vec3d dirCcf, int priority)
    {
        int face = CubeMap.DirectionToFaceUv(dirCcf, out double u, out double v);
        foreach (var l in _layers.All)
        {
            if (!SampleLayer(_layers, l, face, u, v, int.MaxValue, _getPage, out _, out float c)) continue;
            return l.Info.Priority > priority && c >= 1f;
        }
        return false;
    }

    /// <summary>
    /// True when <see cref="FullyCoveredAbove"/> holds at a craft and <paramref name="probeM"/> metres to each side: no page of a
    /// layer of <paramref name="priority"/> or lower can change its ground.
    /// </summary>
    public bool ShieldedAbove(Vec3d dirCcf, int priority, double probeM)
    {
        if (!FullyCoveredAbove(dirCcf, priority)) return false;
        var up = dirCcf.Normalized();
        var east = Vec3d.Cross(Math.Abs(up.Z) < 0.9 ? new Vec3d(0, 0, 1) : new Vec3d(1, 0, 0), up).Normalized();
        var north = Vec3d.Cross(up, east);
        double d = probeM / CubeMap.EarthRadiusMeters;
        return FullyCoveredAbove(up + east * d, priority) && FullyCoveredAbove(up - east * d, priority)
            && FullyCoveredAbove(up + north * d, priority) && FullyCoveredAbove(up - north * d, priority);
    }

    /// <summary>The level <see cref="TrySample"/> reads at a direction (ignoring load failures), or -1.</summary>
    public int FinestLevelAt(Vec3d dirCcf)
    {
        int face = CubeMap.DirectionToFaceUv(dirCcf, out double u, out double v);
        if (_layers.HasDynamic)
        {
            int best = -1;
            foreach (var l in _layers.All) best = Math.Max(best, _layers.FinestLevel(l.Index, face, u, v));
            return best;
        }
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
        if (layers.HasDynamic) return SampleComposite(layers, face, u, v, maxLevel, getPage, out heightM, out coverage);
        int layer = layers.LayerAt(face, u, v);
        if (layer < 0) return false;
        int finest = Math.Min(layers.FinestLevel(layer, face, u, v), maxLevel);
        for (int level = finest; level >= layers.All[layer].MinLevel; level--)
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

    /// <summary>
    /// Section 10.8, only with an on-demand layer in the set: every layer that holds (u, v) contributes, highest priority
    /// first, each weighted by the coverage the layers above it left ("over" with premultiplied coverage). Where the
    /// first contributing layer has full coverage its answer is returned exactly, so inside the hand-baked Starbase
    /// coverage the ground is bit for bit what it is without the on-demand layer; in its feather the on-demand heights
    /// fill the rest, so the edge is a blend and not a cliff down to stock.
    /// </summary>
    internal static bool SampleComposite(HeightLayerSet layers, int face, double u, double v, int maxLevel,
        Func<int, PageKey, byte[]?> getPage, out float heightM, out float coverage)
    {
        heightM = 0;
        coverage = 0;
        double accC = 0, accHC = 0;
        bool any = false;
        foreach (var l in layers.All)
        {
            if (!SampleLayer(layers, l, face, u, v, maxLevel, getPage, out float h, out float c)) continue;
            if (!any)
            {
                heightM = h;   // kept when every contributor has coverage 0 (the modifier then answers stock)
                if (c >= 1f) { coverage = c; return true; }
            }
            any = true;
            double w = (1.0 - accC) * c;
            accHC += w * h;
            accC += w;
            if (accC >= 1.0 - 1e-9) break;
        }
        if (!any) return false;
        if (accC > 0)
        {
            heightM = (float)(accHC / accC);
            coverage = (float)Math.Min(1.0, accC);
        }
        return true;
    }

    /// <summary>One layer at (u, v): its finest level up to <paramref name="maxLevel"/>, then coarser while a page fails. Never asks for an unpublished on-demand page.</summary>
    internal static bool SampleLayer(HeightLayerSet layers, HeightLayer l, int face, double u, double v, int maxLevel,
        Func<int, PageKey, byte[]?> getPage, out float heightM, out float coverage)
    {
        heightM = 0;
        coverage = 0;
        int finest = l.Dynamic is { } dyn ? dyn.FinestPublished(face, u, v, maxLevel) : Math.Min(layers.FinestLevel(l.Index, face, u, v), maxLevel);
        if (finest < 0) return false;
        for (int level = finest; level >= l.MinLevel; level--)
        {
            var key = PageKey.FromFaceUv(face, u, v, level);
            if (l.Dynamic != null && !l.Dynamic.IsPublished(key)) continue;   // a failure would be cached for the session
            var page = getPage(l.Index, key);
            if (page == null) continue;
            HeightSampling.Bilinear(page, HeightSampling.ImageCoord(u, level, key.X), HeightSampling.ImageCoord(v, level, key.Y),
                out heightM, out coverage);
            return true;
        }
        return false;
    }
}

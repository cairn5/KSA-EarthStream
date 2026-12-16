using System.Collections.Concurrent;
using System.Text.Json;
using EarthStream.Core.Packs;

namespace EarthStream.Core.Heights;

/// <summary>A page rectangle at one level and face, inclusive bounds, as <c>coverage.json</c> lists them.</summary>
public readonly record struct CoverageRect(int Level, int Face, int X0, int Y0, int X1, int Y1)
{
    public bool ContainsPage(int x, int y) => x >= X0 && x <= X1 && y >= Y0 && y <= Y1;
}

/// <summary>A rectangle of face-grid texels at one level, inclusive bounds; may reach past the face.</summary>
public readonly record struct TexelBox(long X0, long Y0, long X1, long Y1)
{
    public long Width => X1 - X0 + 1;
    public long Height => Y1 - Y0 + 1;
}

/// <summary>One height layer and what is known about where its pages are.</summary>
public sealed class HeightLayer
{
    private readonly CoverageRect[][] _minLevelRects;          // per face, the rects at MinLevel
    private readonly (double U0, double V0, double U1, double V1)?[] _box;   // per face, see HeightLayerSet.CoverageBox

    internal HeightLayer(int index, PackLayer pack, IReadOnlyList<CoverageRect> rects)
    {
        Index = index;
        Pack = pack;
        Info = pack.Info;
        Dynamic = null;
        _minLevelRects = new CoverageRect[CubeMap.FaceCount][];
        _box = new (double, double, double, double)?[CubeMap.FaceCount];
        for (int f = 0; f < CubeMap.FaceCount; f++)
        {
            _minLevelRects[f] = rects.Where(r => r.Face == f && r.Level == Info.MinLevel).ToArray();
            _box[f] = TightBox(rects.Where(r => r.Face == f).ToList(), Info.MinLevel, Info.MaxLevel);
        }
    }

    /// <summary>
    /// A layer whose pages appear during the session (section 10.8). It may cover any face, so its coverage box is the
    /// whole face (no level is anchored on it), and it holds a point where a published page holds it.
    /// </summary>
    internal HeightLayer(int index, DynamicHeightLayer dynamic)
    {
        Index = index;
        Pack = null;
        Dynamic = dynamic;
        Info = dynamic.Info;
        _minLevelRects = new CoverageRect[CubeMap.FaceCount][];
        _box = new (double, double, double, double)?[CubeMap.FaceCount];
        for (int f = 0; f < CubeMap.FaceCount; f++)
        {
            _minLevelRects[f] = [];
            _box[f] = (0.0, 0.0, 1.0, 1.0);
        }
    }

    /// <summary>Position in <see cref="HeightLayerSet.Layers"/> (priority order).</summary>
    public int Index { get; }
    /// <summary>The pack layer; null for a <see cref="Dynamic"/> layer.</summary>
    public PackLayer? Pack { get; }
    /// <summary>The on-demand layer (section 10.8); null for a pack layer.</summary>
    public DynamicHeightLayer? Dynamic { get; }
    public LayerInfo Info { get; }
    public int MinLevel => Info.MinLevel;
    public int MaxLevel => Info.MaxLevel;

    public bool HasCoverageOnFace(int face) => Dynamic != null || _minLevelRects[face].Length > 0;

    /// <summary>
    /// True when the layer has its <see cref="MinLevel"/> page at (u, v): the pyramid is closed upward, so every finer
    /// page has that ancestor. A dynamic layer: any published page holds (u, v).
    /// </summary>
    public bool Contains(int face, double u, double v)
    {
        if (Dynamic != null) return Dynamic.FinestPublished(face, u, v) >= 0;
        var rects = _minLevelRects[face];
        if (rects.Length == 0) return false;
        int n = 1 << MinLevel;
        int x = (int)Math.Clamp(Math.Floor(u * n), 0, n - 1), y = (int)Math.Clamp(Math.Floor(v * n), 0, n - 1);
        foreach (var r in rects)
            if (r.ContainsPage(x, y)) return true;
        return false;
    }

    internal (double U0, double V0, double U1, double V1)? BoxUv(int face) => _box[face];

    /// <summary>
    /// The face-uv rectangle that holds the layer's coverage on one face (format.md §3c). Each level's page bounding
    /// box contains the coverage, and the deeper the level the tighter it is, until a level stops covering the whole
    /// region (fine sources cover only part of it). So walk from MinLevel down and keep a level's box while it is
    /// inside the previous one and smaller by less than one of the previous level's pages on every side.
    /// </summary>
    private static (double, double, double, double)? TightBox(List<CoverageRect> rects, int minLevel, int maxLevel)
    {
        (double U0, double V0, double U1, double V1)? best = null;
        for (int level = minLevel; level <= maxLevel; level++)
        {
            var at = rects.Where(r => r.Level == level).ToList();
            if (at.Count == 0) break;
            double n = 1 << level;
            var box = (U0: at.Min(r => r.X0) / n, V0: at.Min(r => r.Y0) / n, U1: (at.Max(r => r.X1) + 1) / n, V1: (at.Max(r => r.Y1) + 1) / n);
            if (best is { } b)
            {
                double page = 2.0 / n;   // one page of the previous level
                bool inside = box.U0 >= b.U0 && box.V0 >= b.V0 && box.U1 <= b.U1 && box.V1 <= b.V1;
                bool close = box.U0 - b.U0 < page && box.V0 - b.V0 < page && b.U1 - box.U1 < page && b.V1 - box.V1 < page;
                if (!inside || !close) break;
            }
            best = box;
        }
        return best;
    }
}

/// <summary>
/// The height layers in use, highest priority first (design 09 §3.1: one layer wins per point, the highest priority
/// whose coverage contains it). Answers which layer and which level hold a point, from the pack indexes only.
/// </summary>
public sealed class HeightLayerSet
{
    public const string CoverageFileName = "coverage.json";

    private readonly ConcurrentDictionary<(int Layer, ulong Key), int> _finestMemo = new();

    private HeightLayerSet(IReadOnlyList<HeightLayer> layers)
    {
        Layers = All = [.. layers];
        HasDynamic = layers.Any(l => l.Dynamic != null);
        MinLevel = layers.Count == 0 ? ClipmapLayout.MinLevel : layers.Min(l => l.MinLevel);
        MaxLevel = layers.Count == 0 ? ClipmapLayout.MaxLevel : layers.Max(l => l.MaxLevel);
    }

    public IReadOnlyList<HeightLayer> Layers { get; }
    /// <summary>The same as an array: going through it makes no object, and this is done for every height asked for.</summary>
    internal HeightLayer[] All { get; }
    public int Count => Layers.Count;

    /// <summary>
    /// True when an on-demand layer is in the set (section 10.8): then the readers composite the layers per point
    /// (highest priority over lower, coverage-weighted) instead of taking the one winning layer. False: the step 1
    /// rule, unchanged.
    /// </summary>
    public bool HasDynamic { get; }
    public int MinLevel { get; }
    public int MaxLevel { get; }

    /// <summary>
    /// Takes the height layers (already opened and validated). Their coverage comes from <c>coverage.json</c> when
    /// present, else from the pack indexes. Throws <see cref="InvalidDataException"/> for a layer that is not a height
    /// layer or whose coverage cannot be read.
    /// </summary>
    public static HeightLayerSet Open(IEnumerable<PackLayer> heightLayers) => Open(heightLayers, []);

    /// <summary>
    /// The pack layers plus on-demand layers (section 10.8), ordered by priority (pack layers first among equals).
    /// With no on-demand layer this is exactly <see cref="Open(IEnumerable{PackLayer})"/>.
    /// </summary>
    public static HeightLayerSet Open(IEnumerable<PackLayer> heightLayers, IEnumerable<DynamicHeightLayer> dynamicLayers)
    {
        var packs = heightLayers.ToList();
        var dynamics = dynamicLayers.ToList();
        foreach (var p in packs)
        {
            if (p.Info.Kind != LayerInfo.KindHeight)
                throw new InvalidDataException($"layer '{p.Info.Name}' is kind '{p.Info.Kind}', not '{LayerInfo.KindHeight}'");
            if (p.Info.MinLevel < ClipmapLayout.MinLevel || p.Info.MaxLevel > ClipmapLayout.MaxLevel)
                throw new InvalidDataException($"height layer '{p.Info.Name}': levels {p.Info.MinLevel}..{p.Info.MaxLevel} are outside {ClipmapLayout.MinLevel}..{ClipmapLayout.MaxLevel}");
        }
        // Stable: equal priorities keep the caller's order (pack layers before on-demand ones).
        var ordered = packs.Select((p, i) => (Pack: (PackLayer?)p, Dyn: (DynamicHeightLayer?)null, Priority: p.Info.Priority, i))
            .Concat(dynamics.Select((d, i) => (Pack: (PackLayer?)null, Dyn: (DynamicHeightLayer?)d, Priority: d.Priority, i: packs.Count + i)))
            .OrderByDescending(t => t.Priority).ThenBy(t => t.i).ToList();
        var layers = new List<HeightLayer>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
            layers.Add(ordered[i].Pack is { } p ? new HeightLayer(i, p, ReadCoverage(p)) : new HeightLayer(i, ordered[i].Dyn!));
        return new HeightLayerSet(layers);
    }

    /// <summary>Reads <c>coverage.json</c>, or lists the pack indexes when the file is absent.</summary>
    public static IReadOnlyList<CoverageRect> ReadCoverage(PackLayer layer)
    {
        string path = Path.Combine(layer.Directory, CoverageFileName);
        if (!File.Exists(path))
        {
            var rects = new List<CoverageRect>();
            for (int f = 0; f < CubeMap.FaceCount; f++)
            for (int l = layer.Info.MinLevel; l <= layer.Info.MaxLevel; l++)
            {
                var pack = layer.GetPack(f, l);
                if (pack == null) continue;
                foreach (ulong k in pack.Keys)
                {
                    var key = PageKey.FromValue(k);
                    rects.Add(new CoverageRect(l, f, key.X, key.Y, key.X, key.Y));
                }
            }
            return rects;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var list = new List<CoverageRect>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var r = new CoverageRect(e.GetProperty("level").GetInt32(), e.GetProperty("face").GetInt32(),
                    e.GetProperty("x0").GetInt32(), e.GetProperty("y0").GetInt32(), e.GetProperty("x1").GetInt32(), e.GetProperty("y1").GetInt32());
                if ((uint)r.Face >= CubeMap.FaceCount || r.Level < 0 || r.Level > PageLayout.MaxLevel || r.X0 > r.X1 || r.Y0 > r.Y1)
                    throw new InvalidDataException($"{path}: bad rectangle {r}");
                list.Add(r);
            }
            return list;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException($"{path}: {ex.Message}", ex);
        }
    }

    /// <summary>The winning layer at a face point, or -1. This is the quick reject: a few compares away from the layers.</summary>
    public int LayerAt(int face, double u, double v)
    {
        foreach (var l in All)
            if (l.Contains(face, u, v)) return l.Index;
        return -1;
    }

    /// <summary>
    /// Deepest level at which layer <paramref name="layer"/> has the page holding (u, v), from the pack indexes.
    /// -1 when the layer does not contain the point. Memoised per page key at the layer's max level.
    /// </summary>
    public int FinestLevel(int layer, int face, double u, double v)
    {
        var l = All[layer];
        if (l.Dynamic is { } dyn) return dyn.FinestPublished(face, u, v);   // changes as pages are published: no memo
        if (!l.Contains(face, u, v)) return -1;
        var deepest = PageKey.FromFaceUv(face, u, v, l.MaxLevel);
        if (_finestMemo.TryGetValue((layer, deepest.Value), out int cached)) return cached;
        int finest = l.MinLevel;
        while (finest < l.MaxLevel && l.Pack!.HasPage(deepest.AncestorAt(finest + 1))) finest++;
        _finestMemo[(layer, deepest.Value)] = finest;
        return finest;
    }

    public bool HasCoverageOnFace(int face) => Layers.Any(l => l.HasCoverageOnFace(face));

    /// <summary>
    /// Bounding box, in level-L face texels on <paramref name="face"/>, of every layer's coverage there, grown by
    /// <paramref name="grow"/> texels (design 09 §4.1). Null when no layer covers the face.
    /// </summary>
    public TexelBox? CoverageBox(int face, int level, int grow = ClipmapWindows.AnchorGrow)
    {
        double u0 = double.MaxValue, v0 = double.MaxValue, u1 = double.MinValue, v1 = double.MinValue;
        bool any = false;
        foreach (var l in All)
        {
            if (l.BoxUv(face) is not { } b) continue;
            any = true;
            u0 = Math.Min(u0, b.U0); v0 = Math.Min(v0, b.V0); u1 = Math.Max(u1, b.U1); v1 = Math.Max(v1, b.V1);
        }
        if (!any) return null;
        long n = HeightLevelMath.FaceTexels(level);
        // Box edges are page edges at a level of at most 15, so these products are exact.
        return new TexelBox((long)Math.Floor(u0 * n) - grow, (long)Math.Floor(v0 * n) - grow,
            (long)Math.Ceiling(u1 * n) - 1 + grow, (long)Math.Ceiling(v1 * n) - 1 + grow);
    }

    /// <summary>The face that holds the first (highest-priority) layer's coverage centre; 0 with no layers.</summary>
    public int FirstLayerCentreFace()
    {
        if (Layers.Count == 0) return 0;
        var first = Layers[0];
        var sum = Vec3d.Zero;
        for (int f = 0; f < CubeMap.FaceCount; f++)
        {
            if (first.BoxUv(f) is not { } b) continue;
            double area = (b.U1 - b.U0) * (b.V1 - b.V0);
            sum += CubeMap.FaceUvToDirection(f, 0.5 * (b.U0 + b.U1), 0.5 * (b.V0 + b.V1)) * area;
        }
        return sum.LengthSquared > 0 ? CubeMap.DirectionToFaceUv(sum, out _, out _) : 0;
    }
}

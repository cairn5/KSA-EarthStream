using EarthStream.Core;

namespace EarthStream.Prefetch;

/// <summary>One layer in a plan: the levels to cover and the layer's own cheap "might have data here" test.</summary>
public sealed record PlanLayer(string Name, string Group, int MinLevel, int MaxLevel, Func<PageKey, bool> MayCover, int BakeVersion = 0);

/// <summary>One page to bake: layer index (into the plan's layers), the key, and the order within its level (km).</summary>
public readonly record struct PlanEntry(int Layer, PageKey Key, float OrderKm);

/// <summary>
/// The pages an area or a route needs (design 10 section 7): every page of every chosen layer, from its min to its max
/// level, whose footprint meets the circle or corridor and which the layer may cover. Sorted coarse first: level, then
/// layer (in the given order, so Sentinel-2 L11 comes before the aerial L11 that matches against it), then nearest first
/// (area) or earliest along the route (route). Each key appears once per layer.
/// </summary>
public static class PagePlan
{
    /// <summary>Levels a layer is asked for: the requested range cut to the layer's own.</summary>
    public static (int Min, int Max)? LevelRange(PlanLayer layer, int minLevel, int maxLevel)
    {
        int lo = Math.Max(minLevel, layer.MinLevel), hi = Math.Min(maxLevel, layer.MaxLevel);
        return lo > hi ? null : (lo, hi);
    }

    public static List<PlanEntry> Build(IReadOnlyList<(double Lat, double Lon)> points, double radiusKm, IReadOnlyList<PlanLayer> layers,
        IReadOnlyList<(int Min, int Max)?> ranges, CancellationToken ct = default)
    {
        var corridor = new Corridor(points, radiusKm);
        var entries = new List<PlanEntry>();
        int top = ranges.Where(r => r != null).Select(r => r!.Value.Max).DefaultIfEmpty(-1).Max();
        if (top < 0) return entries;
        ulong aliveAll = 0;
        for (int i = 0; i < layers.Count; i++) if (ranges[i] != null) aliveAll |= 1UL << i;

        for (int face = 0; face < CubeMap.FaceCount; face++)
        {
            var root = new PageKey(face, 0, 0, 0);
            Descend(root, null, aliveAll);
        }
        entries.Sort((a, b) =>
        {
            int c = a.Key.Level.CompareTo(b.Key.Level);
            if (c != 0) return c;
            c = a.Layer.CompareTo(b.Layer);
            if (c != 0) return c;
            c = a.OrderKm.CompareTo(b.OrderKm);
            return c != 0 ? c : a.Key.Value.CompareTo(b.Key.Value);
        });
        return entries;

        void Descend(PageKey key, IReadOnlyList<int>? legs, ulong alive)
        {
            ct.ThrowIfCancellationRequested();
            var near = corridor.LegsNear(key, legs);
            if (near.Count == 0) return;
            // Layers that can still have data in this subtree (a layer's cover test is true for a page if it is true for
            // any child, so a false answer prunes everything below).
            ulong next = alive;
            double order = double.NaN;
            for (int i = 0; i < layers.Count; i++)
            {
                if ((alive & (1UL << i)) == 0) continue;
                var (lo, hi) = ranges[i]!.Value;
                if (key.Level < lo) continue;
                if (key.Level > hi || !layers[i].MayCover(key)) { next &= ~(1UL << i); continue; }
                if (double.IsNaN(order)) order = corridor.OrderKm(key, near);
                entries.Add(new PlanEntry(i, key, (float)order));
            }
            if (next == 0 || key.Level >= top) return;
            for (int c = 0; c < 4; c++) Descend(key.Child(c), near, next);
        }
    }
}

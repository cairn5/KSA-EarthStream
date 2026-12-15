using EarthStream.Bake.Cache;
using EarthStream.Core;
using EarthStream.Core.Clutter;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Layers;

/// <summary>A square of pages on one face, at the vegetation level: the part of the canopy map on the GPU.</summary>
public readonly record struct VegetationWindowPlan(int Face, int Level, int PageX0, int PageY0, int Pages)
{
    public bool Contains(PageKey key) =>
        key.Face == Face && key.Level == Level && key.X >= PageX0 && key.X < PageX0 + Pages && key.Y >= PageY0 && key.Y < PageY0 + Pages;

    public IEnumerable<PageKey> Keys()
    {
        for (int y = PageY0; y < PageY0 + Pages; y++)
            for (int x = PageX0; x < PageX0 + Pages; x++)
                yield return new PageKey(Face, Level, x, y);
    }

    /// <summary>Largest page-index offset between two windows (any face change is int.MaxValue).</summary>
    public int Distance(VegetationWindowPlan other) =>
        other.Face != Face || other.Level != Level || other.Pages != Pages ? int.MaxValue
            : Math.Max(Math.Abs(other.PageX0 - PageX0), Math.Abs(other.PageY0 - PageY0));
}

/// <summary>
/// The vegetation window (the mod's dynamic clutter-mask region): <see cref="Plan"/> centres a square of
/// <see cref="VegetationLayer"/> pages on a point of one face (clamped inside the face: the window never crosses a face
/// edge, so beyond it the stock clutter stays), and <see cref="Compose"/> copies the cached pages' payload RG into one
/// <see cref="ClutterMask"/>. Pages not in the cache yet have coverage 0 (stock clutter until they are baked).
/// </summary>
public static class VegetationWindow
{
    public static VegetationWindowPlan Plan(int face, double u, double v, int pages, int level = VegetationLayer.Level)
    {
        int edge = 1 << level;
        pages = Math.Clamp(pages, 1, edge);
        int x0 = (int)Math.Round(u * edge - pages / 2.0), y0 = (int)Math.Round(v * edge - pages / 2.0);
        return new VegetationWindowPlan(face, level, Math.Clamp(x0, 0, edge - pages), Math.Clamp(y0, 0, edge - pages), pages);
    }

    /// <summary>
    /// The window as one RG8 mask from the page cache (decoding every cached page, about 1 ms each). Also returns how many
    /// pages were present. Thread-safe (the page cache is).
    /// </summary>
    public static (ClutterMask Mask, int Present) Compose(PageCache cache, VegetationWindowPlan plan, string layer = VegetationLayer.LayerName,
        int bakeVersion = 1, CancellationToken ct = default)
    {
        const int Payload = PageLayout.PayloadSize, Gutter = PageLayout.Gutter, Size = PageLayout.PageSize;
        int w = plan.Pages * Payload;
        var data = new byte[(long)w * w * ClutterMask.Channels];
        var rgba = new byte[PageLayout.PageBytes];
        int present = 0;
        foreach (var key in plan.Keys())
        {
            ct.ThrowIfCancellationRequested();
            if (cache.TryGet(layer, key, bakeVersion, out var page) != PageCacheStatus.Hit) continue;
            try
            {
                PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba);
            }
            catch (InvalidDataException)
            {
                cache.Remove(layer, key); // bake it again
                continue;
            }
            present++;
            int ox = (key.X - plan.PageX0) * Payload, oy = (key.Y - plan.PageY0) * Payload;
            for (int j = 0; j < Payload; j++)
            {
                int src = ((j + Gutter) * Size + Gutter) * 4;
                long dst = ((long)(oy + j) * w + ox) * 2;
                for (int i = 0; i < Payload; i++, src += 4, dst += 2)
                {
                    data[dst] = rgba[src];
                    data[dst + 1] = rgba[src + 1];
                }
            }
        }
        var mask = new ClutterMask(plan.Face, plan.Level, plan.PageX0 * Payload, plan.PageY0 * Payload, w, w, data);
        return (mask, present);
    }
}

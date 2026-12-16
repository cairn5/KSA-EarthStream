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

    /// <summary>Bytes of a window's mask.</summary>
    public static int ByteCount(VegetationWindowPlan plan) => checked(plan.Pages * PageLayout.PayloadSize * plan.Pages * PageLayout.PayloadSize * ClutterMask.Channels);

    /// <summary>
    /// The window as one RG8 mask from the page cache (decoding every cached page, about 1 ms each), in <paramref name="pixels"/>
    /// when given. Also returns the pages that were present. Thread-safe (the page cache is).
    /// </summary>
    /// <param name="bare">Missing pages for which this is true get "no plants here" rather than the game's own.</param>
    /// <param name="hold">Pages for which this is true get "no plants here" although they are in the cache, and are not in the returned set.</param>
    public static (ClutterMask Mask, HashSet<PageKey> Present) Compose(PageCache cache, VegetationWindowPlan plan, byte[]? pixels = null, string layer = VegetationLayer.LayerName,
        int? bakeVersion = null, Func<PageKey, bool>? bare = null, Func<PageKey, bool>? hold = null, CancellationToken ct = default)
    {
        int made = bakeVersion ?? VegetationLayer.Version;
        const int Payload = PageLayout.PayloadSize, Gutter = PageLayout.Gutter, Size = PageLayout.PageSize;
        int w = plan.Pages * Payload;
        byte[] data = pixels ?? new byte[ByteCount(plan)];
        if (data.Length != ByteCount(plan)) throw new ArgumentException("not the size of the window", nameof(pixels));
        if (pixels != null) Array.Clear(data);
        var rgba = new byte[PageLayout.PageBytes];
        var present = new HashSet<PageKey>();
        foreach (var key in plan.Keys())
        {
            ct.ThrowIfCancellationRequested();
            bool held = hold?.Invoke(key) == true;
            CachedPage page = default;
            if (held || cache.TryGet(layer, key, made, out page) != PageCacheStatus.Hit)
            {
                if (!held && bare?.Invoke(key) != true) continue;
                int left = (key.X - plan.PageX0) * Payload, top = (key.Y - plan.PageY0) * Payload;
                for (int j = 0; j < Payload; j++)
                {
                    var row = data.AsSpan((int)(((long)(top + j) * w + left) * 2), Payload * 2);
                    for (int i = 1; i < row.Length; i += 2) row[i] = ClutterRegion.PackCoverage(1f, 0); // known, and empty
                }
                continue;
            }
            try
            {
                PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba);
            }
            catch (InvalidDataException)
            {
                cache.Remove(layer, key); // bake it again
                continue;
            }
            present.Add(key);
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

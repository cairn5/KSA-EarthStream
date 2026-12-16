using System.Buffers;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Maps;

/// <summary>The colour of the ground photo at a building, from pages already in the cache (nothing is fetched for it).</summary>
public sealed class PhotoColours(PageCache pages, IOnDemandLayer[] layers) : IDisposable
{
    private readonly Dictionary<(string, ulong), byte[]?> _open = [];

    /// <summary>Gives the page memory back; every block would otherwise make megabytes of garbage.</summary>
    public void Dispose()
    {
        foreach (byte[]? page in _open.Values)
            if (page != null) ArrayPool<byte>.Shared.Return(page);
        _open.Clear();
    }

    public int RoofCell(CityBuilding b)
    {
        uint roll = CityTiles.Hash(b.Id);
        return Colour(b.Centre) is { } c ? CityGrid.NearestRoof(c.R, c.G, c.B) : b.Gable ? 8 + (int)(roll % 8) : 1 + (int)(roll % 6);
    }

    /// <summary>The photo's single texel at a place, as fine as a car needs.</summary>
    public (int R, int G, int B)? Sharp(LatLon at)
    {
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(at.Lat, at.Lon), out double u, out double v);
        foreach (var layer in layers)
            for (int level = Math.Min(CarLevel, layer.MaxLevel); level >= CarLevel - 1; level--)
            {
                PageKey key = PageKey.FromFaceUv(face, u, v, level);
                if (Page(layer, key) is not { } rgba) continue;
                double n = key.PagesPerEdge;
                int t = ((PageLayout.Gutter + (int)((v * n - key.Y) * PageLayout.PayloadSize)) * PageLayout.PageSize + PageLayout.Gutter + (int)((u * n - key.X) * PageLayout.PayloadSize)) * 4;
                if (rgba[t + 3] >= 200) return (rgba[t], rgba[t + 1], rgba[t + 2]);
            }
        return null;
    }

    /// <summary>Texels of about 0.6 m; one level coarser also does.</summary>
    private const int CarLevel = 16;

    /// <summary>Whether a photo of this place may still arrive.</summary>
    public bool Coming(LatLon at)
    {
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(at.Lat, at.Lon), out double u, out double v);
        PageKey fine = PageKey.FromFaceUv(face, u, v, CarLevel), coarse = PageKey.FromFaceUv(face, u, v, CarLevel - 1);
        return Array.Exists(layers, l => l.MayCover(coarse) && Page(l, fine) == null && Page(l, coarse) == null
            && pages.TryGet(l.Name, coarse, l.BakeVersion, out _) != PageCacheStatus.NoData);
    }

    private (int R, int G, int B)? Colour(LatLon at)
    {
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(at.Lat, at.Lon), out double u, out double v);
        foreach (var layer in layers.Where(l => l.CacheGroup is "aerials" or "worldcover").OrderByDescending(l => l.Priority))
        {
            int level = Math.Min(15, layer.MaxLevel), reach = level >= 15 ? 1 : 0; // a coarse texel stands alone
            PageKey key = PageKey.FromFaceUv(face, u, v, level);
            if (Page(layer, key) is not { } rgba) continue;
            double n = key.PagesPerEdge;
            int x = PageLayout.Gutter + (int)((u * n - key.X) * PageLayout.PayloadSize), y = PageLayout.Gutter + (int)((v * n - key.Y) * PageLayout.PayloadSize);
            int r = 0, g = 0, blue = 0, count = 0;
            for (int dy = -reach; dy <= reach; dy++)
                for (int dx = -reach; dx <= reach; dx++)
                {
                    int t = ((y + dy) * PageLayout.PageSize + x + dx) * 4;
                    if (rgba[t + 3] < 200) continue;
                    (r, g, blue, count) = (r + rgba[t], g + rgba[t + 1], blue + rgba[t + 2], count + 1);
                }
            if (count > 0) return (r / count, g / count, blue / count);
        }
        return null;
    }

    private byte[]? Page(IOnDemandLayer layer, PageKey key)
    {
        if (_open.TryGetValue((layer.Name, key.Value), out var open)) return open;
        byte[]? rgba = null;
        if (pages.TryGet(layer.Name, key, layer.BakeVersion, out var page) == PageCacheStatus.Hit)
        {
            rgba = ArrayPool<byte>.Shared.Rent(PageLayout.PageBytes);
            try { PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba); }
            catch (InvalidDataException)
            {
                ArrayPool<byte>.Shared.Return(rgba);
                rgba = null;
            }
        }
        return _open[(layer.Name, key.Value)] = rgba;
    }
}

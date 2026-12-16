using EarthStream.Core;
using EarthStream.Core.Buildings;

namespace EarthStream.Bake.Maps;

/// <summary>Aerial photo pages already on the disk. Nothing is fetched for a roof.</summary>
public interface IRoofPhotos
{
    /// <summary>Finest and coarsest level there can be.</summary>
    int MaxLevel { get; }
    int MinLevel { get; }

    bool Has(PageKey key);

    /// <summary>Decodes a page into <paramref name="rgba"/> (<see cref="PageLayout.PageBytes"/>); false = not there.</summary>
    bool Read(PageKey key, byte[] rgba);
}

/// <summary>
/// The roof texture of one map tile: the aerial photo over the tile and a margin round it, seen from above
/// (<see cref="CityMesh.RoofTexture"/>), and where there is no photo each building's own palette colour.
/// </summary>
/// <remarks>
/// One thread at a time. The working memory is kept: these arrays are large enough that making them anew for each
/// texture would bring on full garbage collections in the game.
/// </remarks>
public sealed class RoofPainter
{
    private const int OpenPages = 24, Cell = 16, Samples = 16;

    private readonly byte[][] _buffers = new byte[OpenPages][];
    private readonly Dictionary<ulong, int> _open = [];      // page -> buffer, or -1 = not there
    private readonly ulong[] _holds = new ulong[OpenPages];  // buffer -> page
    private readonly long[] _used = new long[OpenPages];
    private long _clock;
    private byte[] _rgba = [];

    /// <summary>The level whose texels are as fine as the texture's.</summary>
    public static int WantedLevel(int y, int size, IRoofPhotos photos)
    {
        double lat = CityGrid.At(0, y + 0.5).Lat;
        double texel = 2 * Math.PI * CubeMap.EarthRadiusMeters * Math.Cos(lat * Math.PI / 180) / (1 << CityGrid.Zoom) * (1 + 2 * CityMesh.RoofMargin) / size;
        int level = photos.MinLevel;
        while (level < photos.MaxLevel && CubeMap.TexelSizeAtFaceCentre(level) > texel * 1.3) level++;
        return level;
    }

    /// <summary>How much of the tile has a photo and how fine, 0..1 (1 = all of it at the wanted level).</summary>
    public static double Coverage(int x, int y, int size, IRoofPhotos photos)
    {
        int want = WantedLevel(y, size, photos), steps = want - photos.MinLevel + 1, sum = 0;
        var known = new Dictionary<ulong, bool>();
        for (int j = 0; j < Samples; j++)
            for (int i = 0; i < Samples; i++)
            {
                LatLon at = CityGrid.At(x + (i + 0.5) / Samples, y + (j + 0.5) / Samples);
                int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(at.Lat, at.Lon), out double u, out double v);
                for (int level = want; level >= photos.MinLevel; level--)
                {
                    PageKey key = PageKey.FromFaceUv(face, u, v, level);
                    if (!known.TryGetValue(key.Value, out bool has)) known[key.Value] = has = photos.Has(key);
                    if (!has) continue;
                    sum += level - photos.MinLevel + 1;
                    break;
                }
            }
        return sum / (double)(Samples * Samples * steps);
    }

    /// <summary>Paints the tile and compresses it into <paramref name="bc1"/> (<see cref="Bc1.ChainBytes"/>).</summary>
    /// <param name="roof">Palette cell of a building (<see cref="CityGrid.Roofs"/>).</param>
    public void Paint(int x, int y, int size, IReadOnlyList<CityBuilding> buildings, Func<CityBuilding, int> roof, IRoofPhotos photos, Span<byte> bc1)
    {
        Span<byte> rgba = PaintRgba(x, y, size, buildings, roof, photos);
        Bc1.EncodeChain(rgba, size, bc1);
    }

    internal Span<byte> PaintRgba(int x, int y, int size, IReadOnlyList<CityBuilding> buildings, Func<CityBuilding, int> roof, IRoofPhotos photos)
    {
        int bytes = size * size * 4;
        if (_rgba.Length < bytes) _rgba = GC.AllocateUninitializedArray<byte>(bytes);
        Span<byte> rgba = _rgba.AsSpan(0, bytes);
        rgba.Clear();
        _open.Clear(); // the cache may have changed since the last tile
        Array.Clear(_holds);
        Array.Clear(_used);
        Palette(rgba, x, y, size, buildings, roof);
        Photo(rgba, x, y, size, photos);
        return rgba;
    }

    // ---- where there is no photo ----

    private static void Palette(Span<byte> rgba, int x, int y, int size, IReadOnlyList<CityBuilding> buildings, Func<CityBuilding, int> roof)
    {
        var crossings = new List<double>();
        long r = 0, g = 0, b = 0;
        foreach (CityBuilding building in buildings)
        {
            var colour = CityGrid.Roofs[roof(building)];
            (r, g, b) = (r + colour.R, g + colour.G, b + colour.B);
            var rings = building.Rings.Select(ring => ring.Select(p =>
            {
                var (u, v) = CityMesh.RoofTexture(p.Lat, p.Lon, x, y);
                return (X: u * size, Y: v * size);
            }).ToArray()).ToArray();
            int top = Math.Max(0, (int)Math.Floor(rings[0].Min(p => p.Y))), bottom = Math.Min(size - 1, (int)Math.Floor(rings[0].Max(p => p.Y)));
            for (int row = top; row <= bottom; row++)
            {
                crossings.Clear();
                double at = row + 0.5;
                foreach (var ring in rings)
                    for (int i = 0; i < ring.Length; i++)
                    {
                        var (p, q) = (ring[i], ring[(i + 1) % ring.Length]);
                        if (p.Y > at != q.Y > at) crossings.Add(p.X + (at - p.Y) / (q.Y - p.Y) * (q.X - p.X));
                    }
                crossings.Sort();
                for (int i = 0; i + 1 < crossings.Count; i += 2)
                {
                    // Every texel it touches, so that filtering at an edge meets no other colour.
                    int from = Math.Max(0, (int)Math.Floor(crossings[i] - 0.5)), to = Math.Min(size - 1, (int)Math.Ceiling(crossings[i + 1] - 0.5));
                    for (int t = from; t <= to; t++) Set(rgba, (row * size + t) * 4, colour.R, colour.G, colour.B);
                }
            }
        }
        int n = Math.Max(1, buildings.Count);
        var (mr, mg, mb) = buildings.Count == 0 ? (128, 126, 122) : ((int)(r / n), (int)(g / n), (int)(b / n));
        for (int i = 0; i < rgba.Length; i += 4)
            if (rgba[i + 3] == 0) Set(rgba, i, mr, mg, mb);

        static void Set(Span<byte> to, int i, int r, int g, int b) => (to[i], to[i + 1], to[i + 2], to[i + 3]) = ((byte)r, (byte)g, (byte)b, 255);
    }

    // ---- the photo ----

    private void Photo(Span<byte> rgba, int x, int y, int size, IRoofPhotos photos)
    {
        int want = WantedLevel(y, size, photos), min = photos.MinLevel;
        double step = (1 + 2 * CityMesh.RoofMargin) / size;
        var keys = new ulong[want + 1];
        var pages = new byte[want + 1][];
        Array.Fill(keys, ulong.MaxValue);
        for (int cy = 0; cy < size; cy += Cell)
            for (int cx = 0; cx < size; cx += Cell)
            {
                // Exact at the cell's corners, straight lines between: a cell is 50 m at most.
                int face = CubeMap.DirectionToFaceUv(Direction(cx + Cell / 2.0, cy + Cell / 2.0), out _, out _);
                if (!CubeMap.DirectionToUvOnFace(Direction(cx, cy), face, out double u00, out double v00)
                    || !CubeMap.DirectionToUvOnFace(Direction(cx + Cell, cy), face, out double u10, out double v10)
                    || !CubeMap.DirectionToUvOnFace(Direction(cx, cy + Cell), face, out double u01, out double v01)
                    || !CubeMap.DirectionToUvOnFace(Direction(cx + Cell, cy + Cell), face, out double u11, out double v11)) continue;
                for (int j = 0; j < Cell; j++)
                    for (int i = 0; i < Cell; i++)
                    {
                        double s = (i + 0.5) / Cell, t = (j + 0.5) / Cell;
                        double u = (u00 * (1 - s) + u10 * s) * (1 - t) + (u01 * (1 - s) + u11 * s) * t;
                        double v = (v00 * (1 - s) + v10 * s) * (1 - t) + (v01 * (1 - s) + v11 * s) * t;
                        if (u < 0 || v < 0 || u >= 1 || v >= 1) continue; // a cell across a cube edge keeps its palette colour there
                        for (int level = want; level >= min; level--)
                        {
                            double pu = u * (1 << level), pv = v * (1 << level);
                            var key = new PageKey(face, level, (int)pu, (int)pv);
                            if (keys[level] != key.Value)
                            {
                                keys[level] = key.Value;
                                pages[level] = Page(key, photos)!;
                            }
                            if (pages[level] is { } page && Sample(page, (pu - (int)pu) * PageLayout.PayloadSize, (pv - (int)pv) * PageLayout.PayloadSize,
                                rgba.Slice(((cy + j) * size + cx + i) * 4, 4))) break;
                        }
                    }
                // A buffer may be taken for another page before the next cell.
                Array.Fill(keys, ulong.MaxValue);
            }

        Vec3d Direction(double px, double py)
        {
            LatLon at = CityGrid.At(x - CityMesh.RoofMargin + px * step, y - CityMesh.RoofMargin + py * step);
            return CubeMap.LatLonToDirection(at.Lat, at.Lon);
        }
    }

    /// <summary>Bilinear; false where the photo has a gap.</summary>
    private static bool Sample(byte[] page, double x, double y, Span<byte> to)
    {
        x += PageLayout.Gutter - 0.5;
        y += PageLayout.Gutter - 0.5;
        int ix = (int)x, iy = (int)y, a = (iy * PageLayout.PageSize + ix) * 4, b = a + PageLayout.PageSize * 4;
        if (page[a + 3] < 200 || page[a + 7] < 200 || page[b + 3] < 200 || page[b + 7] < 200) return false;
        int fx = (int)((x - ix) * 256), fy = (int)((y - iy) * 256);
        for (int c = 0; c < 3; c++)
        {
            int top = page[a + c] * (256 - fx) + page[a + 4 + c] * fx, bottom = page[b + c] * (256 - fx) + page[b + 4 + c] * fx;
            to[c] = (byte)((top * (256 - fy) + bottom * fy + 32768) >> 16);
        }
        return true;
    }

    private byte[]? Page(PageKey key, IRoofPhotos photos)
    {
        if (_open.TryGetValue(key.Value, out int at))
        {
            if (at < 0) return null;
            _used[at] = ++_clock;
            return _buffers[at];
        }
        if (!photos.Has(key))
        {
            _open[key.Value] = -1;
            return null;
        }
        int oldest = 0;
        for (int i = 1; i < OpenPages; i++)
            if (_used[i] < _used[oldest]) oldest = i;
        if (_used[oldest] != 0) _open.Remove(_holds[oldest]);
        _used[oldest] = 0;
        byte[] buffer = _buffers[oldest] ??= new byte[PageLayout.PageBytes];
        if (!photos.Read(key, buffer))
        {
            _open[key.Value] = -1;
            return null;
        }
        (_open[key.Value], _holds[oldest], _used[oldest]) = (oldest, key.Value, ++_clock);
        return buffer;
    }
}

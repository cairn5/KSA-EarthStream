using EarthStream.Bake.Baking;
using EarthStream.Bake.Tiff;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>What ESA WorldCover (2021, 10 m) says of the ground beside the canopy map, which stores whole metres and so reads low scrub as bare.</summary>
public static class CanopyGround
{
    /// <summary>
    /// Nothing grows on open ground (crops, buildings, sand, water; grass, which is mostly mown or grazed; trees, which the canopy
    /// map has); scrub may; mangroves.
    /// </summary>
    public const byte None = 0, Scrub = 1, Mangrove = 2;

    /// <summary>
    /// Texels (about 4.5 m) from anything bare, built or wet within which no scrub grows: a 10 m map says nothing exact about
    /// edges, and single bushes on a road or a beach stand out.
    /// </summary>
    private const int Margin = 3;

    public static byte KindOf(int worldCover) => worldCover switch
    {
        20 or 90 or 100 => Scrub, // shrub, marsh, moss and lichen
        95 => Mangrove,
        _ => None,
    };

    private static bool Wild(byte worldCover) => worldCover is 10 or 20 or 30 or 90 or 95 or 100;

    /// <summary>The kind at every texel centre of a page (gutter included). Where the map has no file (sea), None.</summary>
    internal static async Task<byte[]> OfPageAsync(PageMapping page, Func<int, int, string> url, Func<string, Task<CogFile?>> open, CancellationToken ct)
    {
        const int Size = PageLayout.PageSize, P = PageMapping.Points;
        var cover = new byte[Size * Size];
        var (i0, f) = PageMapping.SampleIndex(1);
        double centre = page.Lon[P * P / 2];
        var lons = new double[P * P];
        for (int i = 0; i < lons.Length; i++) lons[i] = centre + Math.IEEERemainder(page.Lon[i] - centre, 360.0); // a page across 180 degrees
        var lat = new double[Size * Size];
        var lon = new double[Size * Size];
        var tiles = new Dictionary<(int Lat, int Lon), List<int>>();
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int o = y * Size + x;
                lat[o] = RasterMapping.Interpolate(page.Lat, i0[y], f[y], i0[x], f[x]);
                lon[o] = RasterMapping.Interpolate(lons, i0[y], f[y], i0[x], f[x]);
                if (lon[o] >= 180) lon[o] -= 360;
                else if (lon[o] < -180) lon[o] += 360;
                var key = ((int)Math.Floor(lat[o] / 3) * 3, (int)Math.Floor(lon[o] / 3) * 3);
                if (!tiles.TryGetValue(key, out var list)) tiles[key] = list = [];
                list.Add(o);
            }
        foreach (var ((la, lo), texels) in tiles)
        {
            if (await open(url(la, lo)).WaitAsync(ct) is not { } map) continue;
            var lv = map.FullResolution;
            if (lv.Transform is not { IsNorthUp: true } t) throw new InvalidDataException($"{url(la, lo)}: no north-up georeferencing");
            int Col(int o) => (int)Math.Floor((lon[o] - t.C) / t.A);
            int Row(int o) => (int)Math.Floor((lat[o] - t.F) / t.E);
            int c0 = Math.Max(texels.Min(Col), 0), c1 = Math.Min(texels.Max(Col), lv.Width - 1);
            int r0 = Math.Max(texels.Min(Row), 0), r1 = Math.Min(texels.Max(Row), lv.Height - 1);
            if (c0 > c1 || r0 > r1) continue;
            int w = c1 - c0 + 1, h = r1 - r0 + 1;
            if (w > 2048 || h > 2048) throw new InvalidDataException($"{url(la, lo)}: page window {w} x {h} px");
            using var scratch = new Scratch();
            var window = await map.ReadWindowAsync(0, c0, r0, w, h, ct, scratch);
            foreach (int o in texels)
            {
                int c = Col(o) - c0, r = Row(o) - r0;
                if ((uint)c < (uint)w && (uint)r < (uint)h) cover[o] = (byte)window.Data[r * w + c];
            }
        }
        var kinds = new byte[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                byte kind = KindOf(cover[y * Size + x]);
                if (kind == None) continue;
                bool wild = true;
                for (int dy = -Margin; dy <= Margin && wild; dy += Margin)
                    for (int dx = -Margin; dx <= Margin && wild; dx += Margin)
                        wild = Wild(cover[Math.Clamp(y + dy, 0, Size - 1) * Size + Math.Clamp(x + dx, 0, Size - 1)]);
                if (wild) kinds[y * Size + x] = kind;
            }
        return kinds;
    }
}

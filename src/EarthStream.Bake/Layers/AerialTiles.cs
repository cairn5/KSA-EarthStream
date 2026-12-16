using System.Buffers;
using System.Globalization;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Jpeg;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>A part of a country (<see cref="AerialAreas"/>): cells of 0.01 degrees from the north-west corner, as runs per row.</summary>
internal sealed class AerialArea
{
    private const double Step = 0.01;
    private readonly int[][] _rows; // where each run starts and ends, alternating
    private readonly int _width;

    public AerialArea(double west, double north, int width, string runs)
    {
        (West, North, _width) = (west, north, width);
        _rows = [.. runs.Split(';').Select(r => r.Length == 0 ? [] : r.Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray())];
        Box = new LatLonBox(north - _rows.Length * Step, north, west, west + width * Step);
    }

    public double West { get; }
    public double North { get; }
    public LatLonBox Box { get; }

    /// <summary>Is any cell in the box?</summary>
    public bool Touches(LatLonBox b)
    {
        int x0 = (int)Math.Floor((b.LonMin - West) / Step) - 1, x1 = (int)Math.Floor((b.LonMax - West) / Step) + 1;
        int y0 = (int)Math.Floor((North - b.LatMax) / Step) - 1, y1 = (int)Math.Floor((North - b.LatMin) / Step) + 1;
        if (x1 < 0 || x0 >= _width || y1 < 0 || y0 >= _rows.Length) return false;
        for (int y = Math.Max(0, y0); y <= Math.Min(_rows.Length - 1, y1); y++)
        {
            int[] r = _rows[y];
            for (int i = 0; i < r.Length; i += 2)
                if (r[i] <= x1 && r[i + 1] > x0) return true;
        }
        return false;
    }

    /// <summary>1 inside, 0 outside, smooth over the kilometre between.</summary>
    public float At(double lat, double lon)
    {
        double x = (lon - West) / Step - 0.5, y = (North - lat) / Step - 0.5;
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        double fx = x - ix, fy = y - iy;
        return (float)((Cell(ix, iy) * (1 - fx) + Cell(ix + 1, iy) * fx) * (1 - fy) + (Cell(ix, iy + 1) * (1 - fx) + Cell(ix + 1, iy + 1) * fx) * fy);
    }

    private int Cell(int x, int y)
    {
        if ((uint)y >= (uint)_rows.Length || (uint)x >= (uint)_width) return 0;
        int[] r = _rows[y];
        int at = Array.BinarySearch(r, x);
        // Between a start and its end: an odd number of edges at or before x.
        return (at >= 0 ? at + 1 : ~at) & 1;
    }
}

/// <summary>
/// A country's open aerial photos from its map service: JPEG tiles of 256 pixels in the web map grid (EPSG:3857). Every
/// player's own computer asks for the few tiles a page needs, nothing is fetched ahead in bulk.
/// </summary>
/// <remarks>
/// A page is read from the tiles whose pixels are just finer than its own, four samples a texel in linear light. "No photo"
/// is a missing tile (404), an even one, or even 8-pixel blocks in white or the service's own filling; what lies in another
/// country is left out (<see cref="AerialArea"/>), since some services draw coarse pictures there. The photos are in ETRS89
/// or the national frame, within a metre of WGS 84, so there is no shift.
/// </remarks>
internal sealed class AerialTiles(string name, string url, int maxZoom, double pixelMetres, string attribution, AerialArea[] areas, (int R, int G, int B)? filling = null) : IAerialSource
{
    private const int TileSize = 256, Control = 8, MaxBytes = 1 << 18;

    public string Kind => "tiles";
    public string Name { get; } = name;
    public double PixelMetres { get; } = pixelMetres;
    public string Attribution { get; } = attribution;

    public bool MayCover(LatLonBox box) => areas.Any(a => a.Touches(box));

    /// <summary>Not files: <see cref="RawAsync"/> reads the page.</summary>
    public Task<IReadOnlyList<AerialFile>> FilesAsync(LatLonBox box, CancellationToken ct) => Task.FromResult<IReadOnlyList<AerialFile>>([]);

    public string TileUrl(int zoom, int x, int y) => url
        .Replace("{z}", zoom.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{x}", x.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{y}", y.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>The coarsest zoom with pixels no larger than the page's.</summary>
    internal int ZoomFor(PageKey key, double lat)
    {
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / key.PagesPerEdge, (key.Y + 0.5) / key.PagesPerEdge);
        double widest = 2 * Math.PI * 6378137.0 * Math.Cos(lat * Math.PI / 180) / TileSize;
        return Math.Clamp((int)Math.Ceiling(Math.Log2(widest / texel) - 0.1), 0, maxZoom);
    }

    public async Task<AerialLayer.RawPage?> RawAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
    {
        const int size = PageLayout.PageSize, points = size / Control + 1;
        // The way from page to map bends too little within eight texels to matter: a grid of corners is enough.
        var gx = new double[points * points];
        var gy = new double[points * points];
        var mask = new float[points * points];
        double ppe = key.PagesPerEdge, lonMid = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, (key.X + 0.5) / ppe, (key.Y + 0.5) / ppe)).LongitudeDeg;
        double latMid = 0;
        bool any = false;
        double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
        for (int j = 0; j < points; j++)
            for (int i = 0; i < points; i++)
            {
                double u = (key.X + (i * Control - PageLayout.Gutter) / (double)PageLayout.PayloadSize) / ppe;
                double v = (key.Y + (j * Control - PageLayout.Gutter) / (double)PageLayout.PayloadSize) / ppe;
                var (lat, lon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, u, v));
                lon = PageFootprint.Wrap180(lon - lonMid) + lonMid;
                int g = j * points + i;
                if (j == points / 2 && i == points / 2) latMid = lat;
                (gx[g], gy[g]) = ((lon + 180) / 360, (1 - Math.Asinh(Math.Tan(lat * Math.PI / 180)) / Math.PI) / 2);
                foreach (var a in areas) mask[g] = Math.Max(mask[g], a.At(lat, lon));
                any |= mask[g] > 0;
                (x0, x1, y0, y1) = (Math.Min(x0, gx[g]), Math.Max(x1, gx[g]), Math.Min(y0, gy[g]), Math.Max(y1, gy[g]));
            }
        if (!any) return null;
        int zoom = ZoomFor(key, latMid), n = 1 << zoom;
        int tx0 = (int)Math.Floor(x0 * n - 1.0 / TileSize), tx1 = (int)Math.Floor(x1 * n + 1.0 / TileSize);
        int ty0 = Math.Max(0, (int)Math.Floor(y0 * n - 1.0 / TileSize)), ty1 = Math.Min(n - 1, (int)Math.Floor(y1 * n + 1.0 / TileSize));
        int across = tx1 - tx0 + 1, down = ty1 - ty0 + 1;
        if ((long)across * down > 64) throw new ArgumentException($"{key}: {across} x {down} tiles at zoom {zoom}", nameof(key));
        int w = across * TileSize, h = down * TileSize;
        byte[] map = ArrayPool<byte>.Shared.Rent(w * h * 4); // red, green, blue, 1 = there is a photo
        try
        {
            var tiles = new Task<bool>[across * down];
            for (int ty = 0; ty < down; ty++)
                for (int tx = 0; tx < across; tx++)
                {
                    int at = (ty * w + tx) * TileSize * 4;
                    tiles[ty * across + tx] = TileAsync(TileUrl(zoom, ((tx0 + tx) % n + n) % n, ty0 + ty), map, at, w * 4, open, ct);
                }
            bool[] photo;
            try { photo = await Task.WhenAll(tiles); }
            catch
            {
                foreach (var t in tiles) // the buffer goes back only once nobody writes into it any more
                    try { await t; } catch (Exception e) when (e is SourceUnavailableException or OperationCanceledException or IOException) { }
                throw;
            }
            return photo.Contains(true) ? Sample(map, w, h) : null;
        }
        finally { ArrayPool<byte>.Shared.Return(map); }

        AerialLayer.RawPage? Sample(byte[] map, int w, int h)
        {
            float[] linear = ColourMath.Srgb8ToLinear;
            var rgb = new float[size * size * 3];
            var cover = new float[size * size];
            var ndwi = new float[size * size];
            Array.Fill(ndwi, -1f); // no near-infrared: all of it counts as land
            bool found = false;
            double scale = (double)n * TileSize, left = (double)tx0 * TileSize, top = (double)ty0 * TileSize;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float red = 0, green = 0, blue = 0, weight = 0;
                    for (int s = 0; s < 4; s++)
                    {
                        double px = x + 0.25 + 0.5 * (s & 1), py = y + 0.25 + 0.5 * (s >> 1);
                        double mx = At(gx, px, py) * scale - left - 0.5, my = At(gy, px, py) * scale - top - 0.5;
                        int ix = (int)Math.Floor(mx), iy = (int)Math.Floor(my);
                        float fx = (float)(mx - ix), fy = (float)(my - iy);
                        Add(ix, iy, (1 - fx) * (1 - fy));
                        Add(ix + 1, iy, fx * (1 - fy));
                        Add(ix, iy + 1, (1 - fx) * fy);
                        Add(ix + 1, iy + 1, fx * fy);
                    }
                    int t = y * size + x;
                    if (weight <= 1e-4f) continue;
                    (rgb[t * 3], rgb[t * 3 + 1], rgb[t * 3 + 2]) = (red / weight, green / weight, blue / weight);
                    cover[t] = Math.Min(1f, weight / 4) * (float)At(mask, x + 0.5, y + 0.5);
                    found |= cover[t] >= PageBaker.AlphaEpsilon;

                    void Add(int cx, int cy, float k)
                    {
                        if ((uint)cx >= (uint)w || (uint)cy >= (uint)h) return;
                        int o = (cy * w + cx) * 4;
                        if (map[o + 3] == 0) return;
                        red += linear[map[o]] * k;
                        green += linear[map[o + 1]] * k;
                        blue += linear[map[o + 2]] * k;
                        weight += k;
                    }
                }
            return found ? new AerialLayer.RawPage(rgb, cover, ndwi) : null;
        }

        static double At<T>(T[] grid, double x, double y) where T : struct, System.Numerics.INumber<T>
        {
            int i = Math.Min((int)(x / Control), points - 2), j = Math.Min((int)(y / Control), points - 2);
            double fx = x / Control - i, fy = y / Control - j;
            double a = double.CreateChecked(grid[j * points + i]), b = double.CreateChecked(grid[j * points + i + 1]);
            double c = double.CreateChecked(grid[(j + 1) * points + i]), d = double.CreateChecked(grid[(j + 1) * points + i + 1]);
            return (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy;
        }
    }

    /// <summary>One tile into its place in the map; false when there is no photo in it.</summary>
    private async Task<bool> TileAsync(string address, byte[] map, int at, int stride, Func<string, IRangeSource> open, CancellationToken ct)
    {
        int w = 0, h = 0;
        byte[] rgb = [];
        try
        {
            var data = await open(address).ReadAsync(0, MaxBytes, ct);
            (w, h, rgb) = JpegDecoder.Decode(data.Span, TileSize * TileSize);
            if (w != TileSize || h != TileSize) throw new InvalidDataException($"a tile of {w} x {h}");
        }
        catch (SourceUnavailableException e) when (e.Permanent) { rgb = []; }
        catch (InvalidDataException e) { throw new SourceUnavailableException(address, false, e.Message, e); }
        bool any = rgb.Length > 0 && !Even(rgb, 0, TileSize, out _);
        for (int by = 0; by < TileSize; by += 8)
            for (int bx = 0; bx < TileSize; bx += 8)
            {
                byte there = (byte)(any && !(Even(rgb, (by * TileSize + bx) * 3, 8, out var c) && Filling(c)) ? 1 : 0);
                for (int y = by; y < by + 8; y++)
                    for (int x = bx; x < bx + 8; x++)
                    {
                        int o = at + y * stride + x * 4, i = (y * TileSize + x) * 3;
                        if (there != 0) (map[o], map[o + 1], map[o + 2]) = (rgb[i], rgb[i + 1], rgb[i + 2]);
                        map[o + 3] = there;
                    }
            }
        return any;
    }

    private bool Filling((int R, int G, int B) c) => c is { R: >= 254, G: >= 254, B: >= 254 }
        || filling is { } f && Math.Abs(c.R - f.R) <= 1 && Math.Abs(c.G - f.G) <= 1 && Math.Abs(c.B - f.B) <= 1;

    private static bool Even(byte[] rgb, int at, int side, out (int R, int G, int B) colour)
    {
        colour = (rgb[at], rgb[at + 1], rgb[at + 2]);
        for (int y = 0; y < side; y++)
            for (int i = at + y * TileSize * 3, end = i + side * 3; i < end; i += 3)
                if (Math.Abs(rgb[i] - colour.R) > 1 || Math.Abs(rgb[i + 1] - colour.G) > 1 || Math.Abs(rgb[i + 2] - colour.B) > 1) return false;
        return true;
    }

    /// <summary>The services in use. All are open data, need no key, and ask for their name to be shown (checked 16 Dec 2026).</summary>
    public static readonly IReadOnlyList<AerialTiles> Services =
    [
        new("Netherlands", "https://service.pdok.nl/hwh/luchtfotorgb/wmts/v1_0/Actueel_orthoHR/EPSG:3857/{z}/{x}/{y}.jpeg", 19, 0.08,
            "Netherlands: Beeldmateriaal Nederland, via PDOK (CC BY 4.0)", AerialAreas.Netherlands),
        new("Switzerland", "https://wmts.geo.admin.ch/1.0.0/ch.swisstopo.swissimage/default/current/3857/{z}/{x}/{y}.jpeg", 19, 0.1,
            "Switzerland: Federal Office of Topography swisstopo", AerialAreas.Switzerland),
        new("France", "https://data.geopf.fr/wmts?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER=ORTHOIMAGERY.ORTHOPHOTOS&STYLE=normal&TILEMATRIXSET=PM&TILEMATRIX={z}&TILEROW={y}&TILECOL={x}&FORMAT=image/jpeg", 19, 0.2,
            "France and French Guiana: IGN, BD ORTHO (Licence Ouverte 2.0)", AerialAreas.France),
        new("Spain", "https://www.ign.es/wmts/pnoa-ma?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER=OI.OrthoimageCoverage&STYLE=default&TILEMATRIXSET=GoogleMapsCompatible&TILEMATRIX={z}&TILEROW={y}&TILECOL={x}&FORMAT=image/jpeg", 19, 0.25,
            "Spain: PNOA, CC BY 4.0 scne.es", AerialAreas.Spain, (32, 26, 38)),
        new("Austria", "https://mapsneu.wien.gv.at/basemap/bmaporthofoto30cm/normal/google3857/{z}/{y}/{x}.jpeg", 19, 0.3,
            "Austria: basemap.at (CC BY 4.0)", AerialAreas.Austria),
    ];
}

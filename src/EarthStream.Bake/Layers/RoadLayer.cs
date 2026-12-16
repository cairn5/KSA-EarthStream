using System.Collections.Concurrent;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Maps;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Roads and railways painted into the ground from map data (design 11 §2), at L13..L17: transparent pages with the road
/// surface on them, over Sentinel-2 (which ends at L12) and under the aerials, which show the real road.
/// </summary>
/// <param name="aerialLayer">The aerial layer whose photos already show the roads; null when there is none.</param>
/// <param name="mapRoot">Folder URL of the map archives; null = Overture's newest release.</param>
/// <remarks>
/// <para>Where the aerial page is opaque there is nothing to paint, so the page is "no data" without reading the map.</para>
/// <para>A page is "no data" only if no road of any class crosses it, so nothing lies under a no-data page at finer
/// levels either (the camera walk relies on that). A page whose roads are all too minor for its level is transparent.</para>
/// <para>Widths come from the class: almost no road in the data states one. A road narrower than a texel is drawn one
/// texel wide and fainter, so it keeps its weight from level to level.</para>
/// </remarks>
public sealed class RoadLayer(string groundLayer = Sentinel2Layer.LayerName, string? aerialLayer = AerialLayer.LayerName, string? mapRoot = null) : IOnDemandLayer
{
    public const string LayerName = "ondemand_roads";

    private static readonly HashSet<string> Keep = ["class", "subclass", "subtype", "road_surface", "road_flags", "rail_flags"];

    /// <summary>How a class is drawn. Rank: higher is painted over lower.</summary>
    internal readonly record struct Style(int Rank, float WidthM, int MinLevel, Surface Surface, bool CentreLine = false);

    internal enum Surface { Asphalt, Dirt, Path, Rail }

    private readonly MapTiles _tiles = new("transportation", "segment", Keep, mapRoot);

    public string Name => LayerName;
    public string CacheGroup => MapTiles.CacheGroup;
    public int MinLevel => 13;
    public int MaxLevel => 17;
    public int Priority => 60;
    /// <summary>Its own number without aerials: "no data" under a photo must not outlive the photo layer.</summary>
    public int BakeVersion => Recipe.Version(Recipe.Roads, aerialLayer == null ? 1001 : 1);
    public int CodeVersion => Recipe.Roads;
    public string Attribution => "Roads: " + MapTiles.Attribution;

    public bool MayCover(PageKey key)
    {
        if (key.Level < MinLevel || key.Level > MaxLevel) return false;
        // Web Mercator ends at 85 degrees. The page centre is enough: the widest page here is 1.6 km.
        double n = key.PagesPerEdge;
        Vec3d c = CubeMap.FaceUvToDirection(key.Face, (key.X + 0.5) / n, (key.Y + 0.5) / n);
        return Math.Abs(c.Z) < 0.996; // sin 84.9
    }

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key)) return null;
        var aerial = aerialLayer == null ? null : await context.GetPageAsync(aerialLayer, key, ct);
        if (aerial != null && Opaque(aerial.Rgba)) return null;

        var tiles = await _tiles.TilesAsync(PageFootprint.LatLonBounds(key), context.Open, ct);
        var lines = Collect(key, tiles);
        if (lines.Count == 0) return null;
        var drawn = lines.Where(l => key.Level >= l.Style.MinLevel).ToList();
        if (drawn.Count == 0) return Transparent(key);
        ct.ThrowIfCancellationRequested();

        var ground = await GroundAsync(key, context, ct);
        var (rgb, alpha) = Paint(key, drawn, ground);
        var rgba = PageBaker.EncodeDisplay(rgb, alpha);
        if (rgba == null) return Transparent(key);
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }

    private static BakedPage Transparent(PageKey key)
    {
        var rgba = new byte[PageLayout.PageBytes];
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }

    private static bool Opaque(byte[] rgba)
    {
        for (int i = 3; i < rgba.Length; i += 4)
            if (rgba[i] < 255) return false;
        return true;
    }

    // ---- which roads, and how ----

    internal static Style? StyleOf(MapProperties p)
    {
        string Text(string key) => p.TryGetValue(key, out string? v) ? v : "";
        string kind = Text("class");
        // Flags come as JSON text, with a range where only part of the road has them. A road with any tunnel in it is
        // left out whole: the ranges are not read.
        if (Text("road_flags").Contains("is_tunnel", StringComparison.Ordinal) || Text("rail_flags").Contains("is_tunnel", StringComparison.Ordinal)) return null;
        switch (Text("subtype"))
        {
            case "rail": return kind is "subway" or "funicular" or "monorail" ? null : new Style(2, 3.2f, 15, Surface.Rail);
            case "water": return null; // ferry routes
        }
        string surface = Text("road_surface");
        bool dirt = surface.Contains("unpaved", StringComparison.Ordinal) || surface.Contains("gravel", StringComparison.Ordinal) || surface.Contains("dirt", StringComparison.Ordinal);
        bool link = Text("subclass") == "link";
        Surface s = dirt ? Surface.Dirt : Surface.Asphalt;
        return kind switch
        {
            "motorway" => new Style(12, link ? 6f : 11f, 13, s, !link),
            "trunk" => new Style(11, link ? 6f : 10f, 13, s, !link),
            "primary" => new Style(10, link ? 5f : 8f, 13, s, !link && !dirt),
            "secondary" => new Style(9, link ? 5f : 7.5f, 13, s, !link && !dirt),
            "tertiary" => new Style(8, 7f, 13, s),
            "residential" or "unclassified" or "living_street" => new Style(7, 6f, 14, s),
            "unknown" => new Style(5, 4f, 15, s),
            "service" => new Style(6, 4f, 15, s),
            "track" => new Style(3, 3f, 15, surface.Length > 0 && !dirt ? Surface.Asphalt : Surface.Dirt),
            "footway" or "path" or "pedestrian" or "cycleway" or "steps" or "bridleway" => new Style(1, 1.6f, 16, Surface.Path),
            _ => null,
        };
    }

    /// <summary>A road on a page: its points in page image texels (centres at integers).</summary>
    internal sealed record Line(Style Style, (double X, double Y)[] Points);

    [ThreadStatic] private static (double X, double Y)[]? _points;

    /// <summary>Every road that comes within a road's width (and <paramref name="reach"/> texels) of the page, gutter included, whatever its class.</summary>
    internal static List<Line> Collect(PageKey key, IReadOnlyList<MapTile> tiles, double reach = 0)
    {
        double n = key.PagesPerEdge;
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / n, (key.Y + 0.5) / n);
        var lines = new List<Line>();
        foreach (var tile in tiles)
            foreach (var f in tile.Features)
            {
                if (f.Type != MapGeometry.Line || StyleOf(f.Properties) is not { } style) continue;
                double margin = style.WidthM / texel + 2 + reach;
                foreach (var part in f.Parts)
                {
                    // Most roads of a tile are not on the page: only those that are get an array of their own.
                    if (_points == null || _points.Length < part.Length) _points = new (double, double)[Math.Max(1024, part.Length * 2)];
                    Span<(double X, double Y)> points = _points.AsSpan(0, part.Length);
                    double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                    bool behind = false;
                    for (int i = 0; i < part.Length; i++)
                    {
                        var (lat, lon) = tile.LatLon(part[i].X, part[i].Y);
                        if (!CubeMap.DirectionToUvOnFace(CubeMap.LatLonToDirection(lat, lon), key.Face, out double u, out double v)) { behind = true; break; }
                        double x = (u * n - key.X) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
                        double y = (v * n - key.Y) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
                        points[i] = (x, y);
                        x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                        y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                    }
                    if (behind || points.Length < 2) continue;
                    if (x1 < -margin || y1 < -margin || x0 > PageLayout.PageSize + margin || y0 > PageLayout.PageSize + margin) continue;
                    bool near = false;
                    for (int i = 1; i < points.Length && !near; i++) near = Touches(points[i - 1], points[i], margin);
                    if (near) lines.Add(new Line(style, points.ToArray()));
                }
            }
        return lines;
    }

    /// <summary>Whether a segment's clipped stretch lies within <paramref name="margin"/> texels of the page image.</summary>
    private static bool Touches((double X, double Y) a, (double X, double Y) b, double margin)
        => Clip(a, b, -margin, PageLayout.PageSize + margin, out _, out _);

    /// <summary>The stretch [t0, t1] of a segment inside a square (Liang-Barsky); false if none.</summary>
    private static bool Clip((double X, double Y) a, (double X, double Y) b, double lo, double hi, out double t0, out double t1)
    {
        double s = 0, e = 1;
        bool Edge(double p, double q)
        {
            if (p == 0) return q >= 0;
            double r = q / p;
            if (p < 0) s = Math.Max(s, r);
            else e = Math.Min(e, r);
            return s <= e;
        }
        double dx = b.X - a.X, dy = b.Y - a.Y;
        bool inside = Edge(-dx, a.X - lo) && Edge(dx, hi - a.X) && Edge(-dy, a.Y - lo) && Edge(dy, hi - a.Y);
        (t0, t1) = (s, e);
        return inside;
    }

    // ---- painting ----

    /// <summary>Mean surface colours, display-linear: worn asphalt, gravel and earth, path, rail ballast.</summary>
    private static readonly float[][] Colour = [[0.165f, 0.160f, 0.152f], [0.300f, 0.245f, 0.175f], [0.270f, 0.240f, 0.195f], [0.125f, 0.112f, 0.100f]];

    /// <summary>How much of the ground's own colour the surface takes on: a country road looks like its country.</summary>
    private static readonly float[] GroundShare = [0.25f, 0.45f, 0.5f, 0.2f];
    private static readonly float[] Strength = [0.92f, 0.75f, 0.6f, 0.8f];

    /// <summary>Straight display-linear colour and alpha of a page.</summary>
    internal static (float[] Rgb, float[] Alpha) Paint(PageKey key, IReadOnlyList<Line> lines, float[]? ground)
    {
        const int size = PageLayout.PageSize, n = size * size;
        double ppe = key.PagesPerEdge;
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / ppe, (key.Y + 0.5) / ppe);
        var rgb = new float[n * 3];
        var alpha = new float[n];
        var cover = new float[n];
        // One coverage field per style, so that the pieces of one road network join without a seam.
        foreach (var group in lines.GroupBy(l => l.Style with { CentreLine = false }).OrderBy(g => g.Key.Rank))
        {
            Array.Clear(cover);
            foreach (var line in group) Stroke(cover, line.Points, group.Key.WidthM / texel);
            int s = (int)group.Key.Surface;
            Over(cover, Colour[s], Strength[s], GroundShare[s]);
        }
        if (key.Level >= 16)
        {
            // Lane marks on the main roads: 0.15 m wide, 3 m long, 9 m apart.
            Array.Clear(cover);
            foreach (var line in lines)
                if (line.Style.CentreLine) Stroke(cover, line.Points, 0.15 / texel, 3 / texel, 9 / texel);
            Over(cover, [0.55f, 0.55f, 0.52f], 0.9f, 0f);
        }
        return (rgb, alpha);

        void Over(float[] c, float[] colour, float strength, float share)
        {
            for (int t = 0; t < n; t++)
            {
                if (c[t] <= 0f) continue;
                float a = c[t] * strength, under = alpha[t] * (1 - a), sum = a + under;
                for (int k = 0; k < 3; k++)
                {
                    float own = ground == null ? colour[k] : colour[k] * (1 - share) + ground[t * 3 + k] * share;
                    rgb[t * 3 + k] = (own * a + rgb[t * 3 + k] * under) / sum;
                }
                alpha[t] = sum;
            }
        }
    }

    /// <summary>
    /// Adds a line to a coverage field (the larger of old and new). Lengths in texels; with <paramref name="dash"/>
    /// &gt; 0 only dashes of that length, <paramref name="gap"/> apart.
    /// </summary>
    private static void Stroke(float[] cover, (double X, double Y)[] points, double width, double dash = 0, double gap = 0)
    {
        const int size = PageLayout.PageSize;
        // Thinner than a texel: a texel wide, and as much fainter.
        double half = Math.Max(width, 1.0) / 2, faint = Math.Min(width, 1.0), reach = half + 0.5, along = 0;
        for (int i = 1; i < points.Length; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
            if (length > 0 && Clip(a, b, -reach - 1, size + reach, out double t0, out double t1))
            {
                double ux = dx / length, uy = dy / length;
                // Only rows and columns near the stretch on the page.
                double ax = a.X + dx * t0, ay = a.Y + dy * t0, bx = a.X + dx * t1, by = a.Y + dy * t1;
                int y0 = Math.Max(0, (int)Math.Floor(Math.Min(ay, by) - reach)), y1 = Math.Min(size - 1, (int)Math.Ceiling(Math.Max(ay, by) + reach));
                for (int y = y0; y <= y1; y++)
                {
                    // The stretch of the line within reach of this row, then reach to each side: far fewer texels than its box.
                    double lo = Math.Min(ax, bx), hi = Math.Max(ax, bx);
                    if (Math.Abs(uy) > 1e-6)
                    {
                        double s0 = (y - reach * 1.5 - a.Y) / uy * ux + a.X, s1 = (y + reach * 1.5 - a.Y) / uy * ux + a.X;
                        lo = Math.Max(lo, Math.Min(s0, s1));
                        hi = Math.Min(hi, Math.Max(s0, s1));
                        if (lo > hi) (lo, hi) = (Math.Min(Math.Min(ax, bx), hi), Math.Max(Math.Max(ax, bx), lo));
                    }
                    int x0 = Math.Max(0, (int)Math.Floor(lo - reach)), x1 = Math.Min(size - 1, (int)Math.Ceiling(hi + reach));
                    for (int x = x0; x <= x1; x++)
                    {
                        double px = x - a.X, py = y - a.Y, s = Math.Clamp(px * ux + py * uy, 0, length);
                        double ex = px - ux * s, ey = py - uy * s, d = Math.Sqrt(ex * ex + ey * ey);
                        double c = Math.Clamp(reach - d, 0, 1) * faint;
                        if (c <= 0) continue;
                        if (dash > 0)
                        {
                            double at = (along + s) % (dash + gap);
                            if (at > dash) continue;
                        }
                        int t = y * size + x;
                        if (c > cover[t]) cover[t] = (float)c;
                    }
                }
            }
            along += length;
        }
    }

    /// <summary>The ground layer's colour under each texel (display-linear), from its finest page above this one; null if it has none.</summary>
    private async Task<float[]?> GroundAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        const int level = 12, size = PageLayout.PageSize;
        PageKey above = key.AncestorAt(level);
        var page = await context.GetPageAsync(groundLayer, above, ct);
        if (page == null) return null;
        int d = key.Level - level;
        double scale = 1.0 / (1 << d);
        double ox = (key.X & ((1 << d) - 1)) * scale, oy = (key.Y & ((1 << d) - 1)) * scale;
        var lin = ColourMath.Srgb8ToLinear;
        var planes = new float[3][];
        for (int c = 0; c < 3; c++)
        {
            planes[c] = new float[size * size];
            for (int t = 0; t < size * size; t++) planes[c][t] = lin[page.Rgba[t * 4 + c]];
        }
        var ground = new float[size * size * 3];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double gx = (ox + (x - PageLayout.Gutter + 0.5) / PageLayout.PayloadSize * scale) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
                double gy = (oy + (y - PageLayout.Gutter + 0.5) / PageLayout.PayloadSize * scale) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
                for (int c = 0; c < 3; c++) ground[(y * size + x) * 3 + c] = GroundFields.Bilinear(planes[c], size, size, gx, gy);
            }
        return ground;
    }
}

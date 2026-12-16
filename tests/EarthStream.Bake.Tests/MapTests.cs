using System.Text.Json;
using EarthStream.Bake;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Maps;
using EarthStream.Core;

namespace EarthStream.Bake.Tests;

/// <summary>
/// The map reader and the road layer offline. Fixtures/maps/mini.pmtiles holds two real Overture transportation tiles
/// (Starbase, Mahia; release 2026-11-18.0, ODbL) among 12,000 fillers, so that it has leaf directories; reference.json
/// is what Python's pmtiles and mapbox-vector-tile packages read from the same tiles.
/// </summary>
public static class MapTests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "maps");
    private static JsonElement Reference => JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "reference.json"))).RootElement;
    private static readonly HashSet<string> Keep = ["class"];

    private static IRangeSource Open(string url) => new LocalFileRangeSource(Path.Combine(Dir, "mini.pmtiles"));

    private static T Wait<T>(Task<T> t) => t.GetAwaiter().GetResult();

    [Test]
    public static void TileIdsMatchTheReference()
    {
        foreach (var e in Reference.GetProperty("ids").EnumerateArray())
            Assert.Equal(e[3].GetUInt64(), PmTiles.TileId(e[0].GetInt32(), e[1].GetInt32(), e[2].GetInt32()));
    }

    [Test]
    public static void RealTilesDecodeLikeTheReference()
    {
        var archive = Wait(PmTiles.OpenAsync(Open("")));
        foreach (string place in new[] { "starbase", "mahia" })
        {
            var r = Reference.GetProperty(place);
            byte[] tile = Wait(archive.ReadTileAsync(Open(""), 14, r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32()))!;
            var (extent, features) = VectorTile.Decode(tile, "segment", Keep);
            Assert.Equal(r.GetProperty("extent").GetInt32(), extent);
            var want = r.GetProperty("features").EnumerateArray().ToArray();
            Assert.Equal(want.Length, features.Count);
            for (int i = 0; i < want.Length; i++)
            {
                var f = features[i];
                Assert.True(f.Type == MapGeometry.Line, $"{place} {i} is a line");
                Assert.Equal(want[i][0].GetString(), f.Properties["class"]);
                Assert.Equal(want[i][1].GetInt32(), f.Parts.Count);
                int points = 0;
                long sumX = 0, sumY = 0;
                foreach (var part in f.Parts)
                    foreach (var (x, y) in part) { points++; sumX += x; sumY += y; }
                Assert.Equal(want[i][2].GetInt32(), points);
                Assert.Equal(want[i][3].GetInt64(), sumX);
                Assert.Equal(want[i][4].GetInt64(), sumY);
            }
            Assert.Equal(0, VectorTile.Decode(tile, "no such layer", Keep).Features.Count);
        }
        Assert.True(Wait(archive.ReadTileAsync(Open(""), 14, 0, 0)) == null, "a tile the archive does not have");
        Assert.True(Wait(archive.ReadTileAsync(Open(""), 3, 0, 0)) == null, "a zoom the archive does not have");
    }

    [Test]
    public static void DamagedTilesThrowInvalidData()
    {
        var r = Reference.GetProperty("mahia");
        byte[] tile = Wait(Wait(PmTiles.OpenAsync(Open(""))).ReadTileAsync(Open(""), 14, r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32()))!;
        var random = new Random(5);
        for (int i = 0; i < 400; i++)
        {
            byte[] bad = i % 2 == 0 ? tile[..random.Next(1, tile.Length)] : (byte[])tile.Clone();
            if (i % 2 == 1) for (int k = 0; k < 4; k++) bad[random.Next(bad.Length)] = (byte)random.Next(256);
            try { VectorTile.Decode(bad, "segment", Keep); }
            catch (Exception e) when (e is InvalidDataException or OverflowException) { }
        }
    }

    [Test]
    public static void TilesComeBackAfterTheirCacheIsDeleted()
    {
        // A delete closes every open source; the reader must not hold on to one.
        var opened = new List<ClosableSource>();
        IRangeSource OpenNew(string url) { var s = new ClosableSource(Open(url)); opened.Add(s); return s; }
        var r = Reference.GetProperty("mahia");
        int x = r.GetProperty("x").GetInt32(), y = r.GetProperty("y").GetInt32();
        var tiles = new MapTiles("transportation", "segment", Keep, "maps", keepTiles: 0);
        Assert.True(Wait(tiles.TileAsync(x, y, OpenNew, CancellationToken.None)).Features.Count > 0);
        foreach (var s in opened) s.Closed = true;
        Wait(tiles.TileAsync(0, 0, OpenNew, CancellationToken.None)); // pushes the first out of memory
        Assert.True(Wait(tiles.TileAsync(x, y, OpenNew, CancellationToken.None)).Features.Count > 0);
    }

    private sealed class ClosableSource(IRangeSource inner) : IRangeSource
    {
        public bool Closed;
        public string Id => inner.Id;
        public long? Length => inner.Length;
        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default) =>
            Closed ? throw new SourceUnavailableException(Id, false, "closed") : inner.ReadAsync(offset, length, ct);
    }

    // ---- the road layer ----

    private static PageKey Mahia(int level)
    {
        // The middle of the tile's longest road, so that every level has something on it.
        var tile = MahiaTile();
        var road = tile.Features.Where(f => RoadLayer.StyleOf(f.Properties) is { MinLevel: <= 15 }).MaxBy(f => f.Parts[0].Length);
        var p = road.Parts[0][road.Parts[0].Length / 2];
        var (lat, lon) = tile.LatLon(p.X, p.Y);
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(lat, lon), out double u, out double v);
        return PageKey.FromFaceUv(face, u, v, level);
    }

    private static MapTile MahiaTile()
    {
        var r = Reference.GetProperty("mahia");
        int x = r.GetProperty("x").GetInt32(), y = r.GetProperty("y").GetInt32();
        var (extent, features) = VectorTile.Decode(Wait(Wait(PmTiles.OpenAsync(Open(""))).ReadTileAsync(Open(""), 14, x, y))!, "segment",
            new HashSet<string> { "class", "subtype", "road_surface", "road_flags" });
        return new MapTile(14, x, y, extent, features);
    }

    private static RoadLayer Layer() => new(mapRoot: "maps");

    [Test]
    public static void RoadPagesAreTransparentButForTheRoads()
    {
        var context = new LayerTestContext(Open);
        var layer = Layer();
        foreach (int level in new[] { 15, 16, 17 })
        {
            var page = Wait(layer.BakeAsync(Mahia(level), context, CancellationToken.None)) ?? throw new AssertionException($"L{level}: no page");
            int painted = 0, clear = 0;
            for (int i = 3; i < page.Rgba.Length; i += 4) { if (page.Rgba[i] > 100) painted++; if (page.Rgba[i] == 0) clear++; }
            Assert.True(painted > 100, $"L{level}: {painted} road texels");
            Assert.True(clear > page.Rgba.Length / 8, $"L{level}: only {clear} clear texels");
        }
    }

    [Test]
    public static void NoPageUnderAnOpaquePhotoAndNoMapRead()
    {
        var key = Mahia(15);
        var context = new LayerTestContext(_ => throw new AssertionException("the map was read"));
        var rgba = new byte[PageLayout.PageBytes];
        Array.Fill(rgba, (byte)255);
        var (blob, constant) = PageBaker.Blob(rgba);
        context.Fixed[(AerialLayer.LayerName, key.Value)] = new BakedPage(key, rgba, blob, constant);
        Assert.True(Wait(Layer().BakeAsync(key, context, CancellationToken.None)) == null);
    }

    [Test]
    public static void MinorRoadsKeepTheirPageSoFinerOnesAreAskedFor()
    {
        // Only a path on the page: nothing to see at L13, but "no data" there would end the walk down to L16.
        var tile = MahiaTile();
        var path = tile.Features.First(f => RoadLayer.StyleOf(f.Properties) is { MinLevel: 16 });
        var only = new MapTile(tile.Zoom, tile.X, tile.Y, tile.Extent, [path]);
        var (lat, lon) = only.LatLon(path.Parts[0][0].X, path.Parts[0][0].Y);
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(lat, lon), out double u, out double v);
        Assert.Equal(1, RoadLayer.Collect(PageKey.FromFaceUv(face, u, v, 13), [only]).Count);
    }

    [Test]
    public static void ARoadHasItsWidthAndPagesMeet()
    {
        var style = new RoadLayer.Style(10, 8f, 13, RoadLayer.Surface.Asphalt);
        var key = Mahia(16);
        double n = key.PagesPerEdge, texel = CubeMap.TexelSize(16, (key.X + 0.5) / n, (key.Y + 0.5) / n);
        // Straight down the page: the coverage across it adds up to the width.
        var (_, alpha) = RoadLayer.Paint(key, [new(style, [(100.3, -50), (100.3, 300)])], null);
        double sum = 0;
        for (int x = 0; x < PageLayout.PageSize; x++) sum += alpha[128 * PageLayout.PageSize + x];
        Assert.True(Math.Abs(sum * texel / 0.92 - 8) < 0.2, $"{sum * texel / 0.92:F2} m wide");
        // A slanted road crossing into the next page: the gutter there repeats this page's last columns.
        const int payload = PageLayout.PayloadSize;
        (double, double)[] line = [(120, 40), (400, 170)];
        var left = RoadLayer.Paint(key, [new(style, line)], null).Alpha;
        var right = RoadLayer.Paint(key, [new(style, [.. line.Select(p => (p.Item1 - payload, p.Item2))])], null).Alpha;
        for (int y = 0; y < PageLayout.PageSize; y++)
            for (int x = 0; x < PageLayout.PageSize - payload; x++)
                Assert.True(Math.Abs(left[y * PageLayout.PageSize + x + payload] - right[y * PageLayout.PageSize + x]) < 1e-4, $"seam at {x},{y}");
    }

    [Test]
    public static void TunnelsAndFerriesAreLeftOut()
    {
        static MapProperties P(params (string, string)[] p) => MapProperties.Of(p);
        Assert.True(RoadLayer.StyleOf(P(("subtype", "road"), ("class", "primary"), ("road_flags", "[{\"values\":[\"is_tunnel\"]}]"))) == null);
        Assert.True(RoadLayer.StyleOf(P(("subtype", "water"))) == null);
        Assert.True(RoadLayer.StyleOf(P(("subtype", "road"), ("class", "primary"), ("road_surface", "[{\"value\":\"gravel\"}]")))!.Value.Surface == RoadLayer.Surface.Dirt);
    }
}

using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Night;
using EarthStream.Core;
using EarthStream.Core.Night;

namespace EarthStream.Bake.Tests;

public static class NightTests
{
    private static T Wait<T>(Task<T> t) => t.GetAwaiter().GetResult();

    /// <summary>An RGBA PNG whose rows use each filter in turn. Checksums are left out: they are not read.</summary>
    private static byte[] Png(int w, int h, Func<int, int, byte> red)
    {
        const int ch = 4;
        var raw = new byte[h][];
        for (int y = 0; y < h; y++)
        {
            raw[y] = new byte[w * ch];
            for (int x = 0; x < w; x++) (raw[y][x * ch], raw[y][x * ch + 1], raw[y][x * ch + 3]) = (red(x, y), (byte)(x * 7), 255);
        }
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            for (int y = 0; y < h; y++)
            {
                int f = y % 5;
                z.WriteByte((byte)f);
                for (int i = 0; i < w * ch; i++)
                {
                    int a = i >= ch ? raw[y][i - ch] : 0, b = y > 0 ? raw[y - 1][i] : 0, c = i >= ch && y > 0 ? raw[y - 1][i - ch] : 0;
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    int guess = f switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => pa <= pb && pa <= pc ? a : pb <= pc ? b : c };
                    z.WriteByte((byte)(raw[y][i] - guess));
                }
            }
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, w);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), h);
        (head[8], head[9]) = (8, 6);
        var png = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        void Chunk(string type, byte[] data)
        {
            var n = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
            png.AddRange(n);
            png.AddRange(System.Text.Encoding.ASCII.GetBytes(type));
            png.AddRange(data);
            png.AddRange(new byte[4]);
        }
        Chunk("IHDR", head);
        byte[] body = packed.ToArray();
        Chunk("IDAT", body[..(body.Length / 2)]); // split, as real files are
        Chunk("IDAT", body[(body.Length / 2)..]);
        Chunk("IEND", []);
        return [.. png];
    }

    [Test]
    public static void PngWithEveryFilterDecodes()
    {
        static byte Red(int x, int y) => (byte)(x * x + 31 * y);
        byte[] png = Png(37, 23, Red), grey = GreyPng.Decode(png, 37, 23);
        for (int y = 0; y < 23; y++)
            for (int x = 0; x < 37; x++) Assert.Equal(Red(x, y), grey[y * 37 + x]);
        foreach (byte[] bad in new[] { png[..200], [1, 2, 3], Png(5, 5, Red) })
            Assert.Throws<InvalidDataException>(() => GreyPng.Decode(bad, 37, 23));
    }

    private sealed class Server(byte[] png) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        public HttpStatusCode Answer = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request.RequestUri!.AbsolutePath);
            Assert.True(request.Headers.Range == null, "the server refuses byte ranges");
            return Task.FromResult(new HttpResponseMessage(Answer) { Content = new ByteArrayContent(png) });
        }
    }

    [Test]
    public static void TilesAreKeptWrappedAndReadOffline()
    {
        string dir = Path.Combine(Path.GetTempPath(), "es-night-" + Guid.NewGuid().ToString("N"));
        bool offline = false;
        var server = new Server(Png(512, 512, (x, y) => (byte)(x ^ y)));
        using var tiles = new NightTiles(dir, () => offline, server);
        try
        {
            Assert.Equal((byte)(5 ^ 9), Wait(tiles.TileAsync(7, -1, 22))![9 * 512 + 5]);
            Assert.True(server.Asked.Single().EndsWith("/7/22/159.png", StringComparison.Ordinal), server.Asked[0]);
            offline = true;
            Assert.True(Wait(tiles.TileAsync(7, 159, 22)) != null, "kept, under the same name");
            Assert.Throws<SourceUnavailableException>(() => Wait(tiles.TileAsync(7, 3, 22)));
            Assert.True(Wait(tiles.TileAsync(7, 3, -1)) == null && Wait(tiles.TileAsync(7, 3, 80)) == null, "beyond the poles");
            Assert.Equal(1, server.Asked.Count);
            offline = false;
            server.Answer = HttpStatusCode.ServiceUnavailable;
            Assert.Throws<SourceUnavailableException>(() => Wait(tiles.TileAsync(7, 4, 22)));
            Assert.True(tiles.Delete() > 0);
            Assert.Equal(0, Directory.GetFiles(dir).Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Test]
    public static void StreetLampsGiveBackTheMeanTheyAreDividedBy()
    {
        // A street grid 100 m apart: light / mean must average one, or a town would change brightness on the way down.
        var key = new PageKey(4, StreetLightLayer.Level, 4000, 4100);
        double n = key.PagesPerEdge, texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / n, (key.Y + 0.5) / n);
        var style = new RoadLayer.Style(7, 6f, 14, RoadLayer.Surface.Asphalt);
        var lines = new List<RoadLayer.Line>();
        for (double at = -200; at < 460; at += 100 / texel)
        {
            lines.Add(new(style, [(at, -200), (at, 460)]));
            lines.Add(new(style, [(-200, at), (460, at)]));
        }
        byte[] rgba = StreetLightLayer.Paint(key, lines)!;
        double light = 0, ratio = 0;
        int peak = 0;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            double l = 2 * Math.Pow(rgba[i] / 255.0, 2), m = 2 * Math.Pow(rgba[i + 1] / 255.0, 2);
            light += l;
            ratio += l / m;
            peak = Math.Max(peak, rgba[i]);
        }
        Assert.Near(1, ratio / (rgba.Length / 4), 0.06);
        Assert.True(peak is > 80 and < 255, $"streets stand out and do not clip ({peak})");
        Assert.True(StreetLightLayer.Paint(key, [new(style with { Surface = RoadLayer.Surface.Dirt }, [(0, 0), (200, 200)])]) == null, "tracks have no lamps");
    }

    [Test]
    public static void LampsStandWhereTheirLightIsPainted()
    {
        var key = new PageKey(4, StreetLightLayer.Level, 4000, 4100);
        var line = new RoadLayer.Line(new RoadLayer.Style(9, 7.5f, 13, RoadLayer.Surface.Asphalt), [(-300, 100), (560, 160)]);
        var lamps = new List<StreetLightLayer.Lamp>();
        Assert.True(StreetLightLayer.Paint(key, [line], lamps) == null, "nothing is painted");
        byte[] rgba = StreetLightLayer.Paint(key, [line])!;
        Assert.True(lamps.Count is > 20 and < 50, $"{lamps.Count} lamps in 1.1 km");
        double mean = Enumerable.Range(0, rgba.Length / 4).Average(i => (double)rgba[i * 4]);
        foreach (var l in lamps)
            Assert.True(rgba[(((int)l.Y + PageLayout.Gutter) * PageLayout.PageSize + (int)l.X + PageLayout.Gutter) * 4] > 1.5 * mean, "in the light");
    }

    /// <summary>One road across two pages, as each page sees it.</summary>
    private static byte[] Road(PageKey key, PageKey first, params (double X, double Y)[] points)
    {
        double ox = (key.X - first.X) * PageLayout.PayloadSize, oy = (key.Y - first.Y) * PageLayout.PayloadSize;
        return StreetLightLayer.Paint(key, [new(new RoadLayer.Style(9, 7.5f, 13, RoadLayer.Surface.Asphalt), [.. points.Select(p => (p.X - ox, p.Y - oy))])])!;
    }

    [Test]
    public static void AStreetIsARibbonNotAStringOfBeads()
    {
        var key = new PageKey(4, StreetLightLayer.Level, 4000, 4100);
        byte[] rgba = Road(key, key, (-300, 128), (560, 128));
        double L(int x) => Enumerable.Range(124, 9).Sum(y => Math.Pow(rgba[(y * PageLayout.PageSize + x) * 4] / 255.0, 2));
        double[] along = [.. Enumerable.Range(20, 216).Select(L)];
        // Along a lit street the dark gaps are never black, but it is not one even tube either.
        double mean = along.Average(), spread = Math.Sqrt(along.Average(v => (v - mean) * (v - mean))) / mean;
        Assert.True(along.OrderBy(v => v).ElementAt(along.Length / 10) > 0.3 * mean, "no black gaps between lamps");
        Assert.True(spread is > 0.1 and < 0.6, $"uneven, as real streets are ({spread:F2})");
    }

    [Test]
    public static void LampsAgreeAcrossAPageEdge()
    {
        var a = new PageKey(4, StreetLightLayer.Level, 4000, 4100);
        var b = new PageKey(4, StreetLightLayer.Level, 4001, 4100);
        (double, double)[] road = [(-100, 60), (200, 100), (420, 190), (700, 120)];
        byte[] left = Road(a, a, road), right = Road(b, a, road);
        const int size = PageLayout.PageSize, shared = 2 * PageLayout.Gutter;
        int worst = 0;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < shared; x++)
                for (int c = 0; c < 2; c++)
                    worst = Math.Max(worst, Math.Abs(left[(y * size + size - shared + x) * 4 + c] - right[(y * size + x) * 4 + c]));
        Assert.True(worst <= 3, $"gutters differ by {worst}");
    }

    [Test]
    public static void LampsFadeTowardsAMissingPage()
    {
        var plan = new VegetationWindowPlan(4, StreetLightLayer.Level, 4000, 4100, 2);
        int w = 2 * PageLayout.PayloadSize;
        var rg = new byte[VegetationWindow.ByteCount(plan)];
        Array.Fill(rg, (byte)200);
        StreetLightLayer.Feather(rg, plan, plan.Keys().Where(k => k.X == 4000).ToHashSet());
        byte At(int x, int y) => rg[(y * w + x) * 2 + 1];
        Assert.True(At(0, 100) >= 198, "a page away the lamps are whole");
        Assert.True(At(PageLayout.PayloadSize - 1, 100) < 2, "nothing left at the edge");
        for (int x = 1; x < PageLayout.PayloadSize; x++) Assert.True(At(x - 1, 100) - At(x, 100) is >= 0 and < 5, "no step");
    }
}

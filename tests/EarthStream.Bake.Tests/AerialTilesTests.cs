using EarthStream.Bake.Baking;
using EarthStream.Bake.Jpeg;
using EarthStream.Bake.Layers;
using EarthStream.Core;

namespace EarthStream.Bake.Tests;

public static class AerialTilesTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "jpeg", name));

    [Test]
    public static void JpegMatchesTheUsualDecoder()
    {
        foreach (string name in new[] { "s420", "s422", "s444", "grey", "restart", "optimised", "progressive" })
        {
            var (w, h, rgb) = JpegDecoder.Decode(Fixture(name + ".jpg"));
            byte[] want = Fixture(name + ".rgb");
            Assert.True(w == 61 && h == 45 && rgb.Length == want.Length, $"{name}: {w} x {h}");
            double sum = 0, worst = 0;
            for (int i = 0; i < rgb.Length; i++)
            {
                int d = Math.Abs(rgb[i] - want[i]);
                (sum, worst) = (sum + d, Math.Max(worst, d));
            }
            Assert.True(sum / rgb.Length < 0.7 && worst <= 8, $"{name}: {sum / rgb.Length:F2} apart on average, {worst} at most");
        }
    }

    [Test]
    public static void DamagedJpegsAreRefusedNotReadPast()
    {
        byte[] arithmetic = Fixture("s420.jpg");
        arithmetic[arithmetic.AsSpan().IndexOf([(byte)0xFF, (byte)0xC0]) + 1] = 0xC9;
        Assert.Throws<InvalidDataException>(() => JpegDecoder.Decode(arithmetic));
        Assert.Throws<InvalidDataException>(() => JpegDecoder.Decode("<HTML>no tile</HTML>"u8));
        Assert.Throws<InvalidDataException>(() => JpegDecoder.Decode(Fixture("tile.jpg"), maxPixels: 1000));
        var random = new Random(3);
        for (int i = 0; i < 4000; i++)
        {
            byte[] good = Fixture(i % 2 == 0 ? "s420.jpg" : "progressive.jpg");
            byte[] bad = [.. good.AsSpan(0, random.Next(good.Length / 2, good.Length + 1))];
            for (int k = random.Next(1, 6); k > 0; k--) bad[random.Next(2, bad.Length)] = (byte)random.Next(256);
            try { JpegDecoder.Decode(bad, 1 << 20); }
            catch (InvalidDataException) { }
        }
    }

    [Test]
    public static void CountriesEndAtTheirBorders()
    {
        bool In(AerialArea[] a, double lat, double lon) => a.Any(x => x.At(lat, lon) > 0.5f);
        Assert.True(In(AerialAreas.France, 48.86, 2.34) && In(AerialAreas.France, 4.93, -52.33) && In(AerialAreas.France, 42.15, 9.1), "Paris, Cayenne, Corsica");
        Assert.False(In(AerialAreas.France, 5.236, -52.775), "the space centre is blurred in the photos");
        Assert.True(In(AerialAreas.Spain, 40.42, -3.70) && In(AerialAreas.Spain, 28.1, -15.43) && In(AerialAreas.Spain, 39.57, 2.65), "Madrid, Gran Canaria, Mallorca");
        Assert.True(In(AerialAreas.Switzerland, 46.2, 6.15) && !In(AerialAreas.France, 46.2, 6.15), "Geneva is Swiss");
        Assert.True(In(AerialAreas.Austria, 47.26, 11.39) && In(AerialAreas.Netherlands, 52.37, 4.9), "Innsbruck, Amsterdam");
        foreach (var (lat, lon) in new[] { (45.07, 7.68), (51.22, 4.40), (48.14, 11.58), (38.72, -9.14), (51.5, -0.12) })
            Assert.False(AerialTiles.Services.Any(s => s.MayCover(new LatLonBox(lat - 0.01, lat + 0.01, lon - 0.01, lon + 0.01))), $"{lat}, {lon} has no service");
    }

    [Test]
    public static async Task APageIsMadeFromTheTilesUnderIt()
    {
        AerialTiles paris = AerialTiles.Services.Single(s => s.Name == "France");
        PageKey page = LayerLiveTests.PageAt(14, 48.86, 2.34);
        var asked = new List<string>();
        AerialLayer.RawPage? raw = await paris.RawAsync(page, Serve(_ => Fixture("tile.jpg")), default);
        Assert.True(raw != null && raw.Coverage.All(c => c > 0.999f), "whole");
        Assert.True(asked.Count is >= 4 and <= 16 && asked.All(u => u.Contains("TILEMATRIX=16&", StringComparison.Ordinal)), $"{asked.Count} tiles, {asked[0]}");
        Assert.True(Math.Abs(raw!.Rgb.Average() - 0.163) < 0.03, $"the tile's own brightness, {raw.Rgb.Average():F3}");

        Assert.True(await paris.RawAsync(page, Serve(_ => null), default) == null, "no tile there: no page");
        Assert.True(await paris.RawAsync(page, Serve(_ => Fixture("white.jpg")), default) == null, "white is no photo");
        raw = await paris.RawAsync(page, Serve(_ => Fixture("half.jpg")), default);
        Assert.True(raw!.Coverage.Average() is > 0.4f and < 0.6f, $"white half left out, {raw.Coverage.Average():F2}");
        Assert.True(raw.Coverage.Zip(raw.Rgb.Chunk(3)).Where(t => t.First > 0.2f).All(t => t.Second[2] < 0.6f), "and it does not bleed in");

        asked.Clear();
        Assert.True(await paris.RawAsync(LayerLiveTests.PageAt(14, 45.07, 7.68), Serve(_ => Fixture("tile.jpg")), default) == null && asked.Count == 0, "Turin is not asked for");
        bool later = false;
        try { await paris.RawAsync(page, Serve(_ => [1, 2, 3]), default); }
        catch (SourceUnavailableException e) { later = !e.Permanent; }
        Assert.True(later, "a damaged tile is tried again later");

        Func<string, IRangeSource> Serve(Func<string, byte[]?> tile) => url =>
        {
            lock (asked) asked.Add(url);
            return tile(url) is { } b ? new Bytes(url, b) : throw new SourceUnavailableException(url, true, "404");
        };
    }

    private sealed class Bytes(string id, byte[] data) : IRangeSource
    {
        public string Id => id;
        public long? Length => data.Length;
        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(data.AsMemory((int)offset, Math.Min(length, data.Length - (int)offset)));
    }
}

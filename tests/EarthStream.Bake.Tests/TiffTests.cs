using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using EarthStream.Bake.Tiff;

namespace EarthStream.Bake.Tests;

/// <summary>
/// The COG/GeoTIFF reader against fixtures written by GDAL (Fixtures/make_fixtures.py): byte-exact pixels for every
/// level of every file, georeferencing equal to rasterio's, and the lazy/concurrent paths.
/// </summary>
public static class TiffTests
{
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tiff");
    private const string Unsupported = "unsupported_zstd.gtif";

    private static JsonElement Expected()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureDir, "expected.json")));
        return doc.RootElement.Clone();
    }

    private static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static IEnumerable<(string Name, JsonElement Rec)> Fixtures() =>
        Expected().EnumerateObject().Where(p => p.Name != Unsupported).Select(p => (p.Name, p.Value));

    private static SampleType ParseDtype(string d) => d switch
    {
        "uint8" => SampleType.UInt8, "int8" => SampleType.Int8, "uint16" => SampleType.UInt16, "int16" => SampleType.Int16,
        "uint32" => SampleType.UInt32, "int32" => SampleType.Int32, "float32" => SampleType.Float32, "float64" => SampleType.Float64,
        _ => throw new ArgumentException(d),
    };

    [Test]
    public static void TiffFixturesArePresent()
    {
        Assert.True(Fixtures().Count() >= 15, "expected.json lists the fixtures");
        foreach (var (name, _) in Fixtures()) Assert.True(File.Exists(Path.Combine(FixtureDir, name)), $"missing fixture {name}");
    }

    [Test]
    public static void TiffEveryLevelOfEveryFixtureIsByteExact()
    {
        foreach (var (name, rec) in Fixtures())
        {
            using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, name));
            var cog = Run(CogFile.OpenAsync(src));
            var levels = rec.GetProperty("levels");
            Assert.Equal(levels.GetArrayLength(), cog.Levels.Count, $"{name} level count");
            for (int l = 0; l < cog.Levels.Count; l++)
            {
                var exp = levels[l];
                var lv = cog.Levels[l];
                Assert.Equal(exp.GetProperty("width").GetInt32(), lv.Width, $"{name} L{l} width");
                Assert.Equal(exp.GetProperty("height").GetInt32(), lv.Height, $"{name} L{l} height");
                var buf = Run(cog.ReadWindowAsync(l, 0, 0, lv.Width, lv.Height));
                Assert.Equal(exp.GetProperty("sha256").GetString(), Sha(buf.Data), $"{name} L{l} ({lv}) pixel hash");
                foreach (var s in exp.GetProperty("samples").EnumerateArray())
                {
                    int x = s.GetProperty("x").GetInt32(), y = s.GetProperty("y").GetInt32();
                    var v = s.GetProperty("v");
                    for (int b = 0; b < lv.SamplesPerPixel; b++)
                    {
                        double e = v[b].GetDouble(), a = buf.GetDouble(x, y, b);
                        Assert.True(e.Equals(a) || Math.Abs(e - a) <= Math.Abs(e) * 1e-7, $"{name} L{l} ({x},{y}) band {b}: expected {e}, got {a}");
                    }
                }
            }
        }
    }

    [Test]
    public static void TiffMetadataMatchesGdal()
    {
        foreach (var (name, rec) in Fixtures())
        {
            using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, name));
            var cog = Run(CogFile.OpenAsync(src));
            var full = cog.FullResolution;
            Assert.Equal(ParseDtype(rec.GetProperty("dtype").GetString()!), full.SampleType, $"{name} dtype");
            Assert.Equal(rec.GetProperty("bands").GetInt32(), full.SamplesPerPixel, $"{name} bands");
            var block = rec.GetProperty("block");
            Assert.Equal(block[0].GetInt32(), full.TileHeight, $"{name} block rows");
            Assert.Equal(block[1].GetInt32(), full.TileWidth, $"{name} block cols");
            Assert.Equal(rec.GetProperty("predictor").GetInt32(), full.Predictor, $"{name} predictor");
            var epsg = rec.GetProperty("epsg");
            Assert.Equal(epsg.ValueKind == JsonValueKind.Null ? null : epsg.GetInt32(), cog.Epsg, $"{name} EPSG");
            string aop = rec.GetProperty("area_or_point").GetString()!;
            Assert.Equal(aop == "Point" ? GeoRasterType.PixelIsPoint : GeoRasterType.PixelIsArea, cog.RasterType, $"{name} raster type");
            string compress = rec.GetProperty("compress").GetString() ?? "none";
            var expComp = compress switch { "deflate" => TiffCompression.AdobeDeflate, "lzw" => TiffCompression.Lzw, _ => TiffCompression.None };
            Assert.Equal(expComp, full.Compression, $"{name} compression");
            string interleave = rec.GetProperty("interleave").GetString()!;
            if (full.SamplesPerPixel > 1)
                Assert.Equal(interleave == "band" ? TiffPlanar.Separate : TiffPlanar.Chunky, full.Planar, $"{name} planar");

            var nd = rec.GetProperty("nodata");
            if (nd.ValueKind == JsonValueKind.Null) Assert.True(full.NoData == null, $"{name}: no nodata expected");
            else if (nd.ValueKind == JsonValueKind.String) Assert.True(double.IsNaN(full.NoData!.Value), $"{name}: NaN nodata");
            else Assert.Equal(nd.GetDouble(), full.NoData!.Value, $"{name} nodata");

            var levels = rec.GetProperty("levels");
            for (int l = 0; l < cog.Levels.Count; l++)
            {
                var t = levels[l].GetProperty("transform");
                var a = cog.Levels[l].Transform!.Value;
                double[] got = [a.A, a.B, a.C, a.D, a.E, a.F];
                for (int k = 0; k < 6; k++)
                    Assert.Near(t[k].GetDouble(), got[k], 1e-9 * Math.Max(1, Math.Abs(t[k].GetDouble())), $"{name} L{l} transform[{k}]");
                if (l > 0) Assert.Equal(cog.Levels[0].NoData?.ToString(), cog.Levels[l].NoData?.ToString(), $"{name} L{l} inherits nodata");
            }
        }
    }

    [Test]
    public static void TiffByteOrderAndBigTiffFlags()
    {
        (string File, bool Big, bool Le)[] cases =
        [
            ("noaa_u8x4_deflate_p1.gtif", false, true),
            ("bigtiff_u16x3_deflate_p2.gtif", true, true),
            ("bigendian_u16x2_deflate_p2.gtif", false, false),
            ("bigendian_bigtiff_f32_lzw_p3.gtif", true, false),
        ];
        foreach (var (file, big, le) in cases)
        {
            using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, file));
            var cog = Run(CogFile.OpenAsync(src));
            Assert.Equal(big, cog.IsBigTiff, $"{file} BigTIFF");
            Assert.Equal(le, cog.IsLittleEndian, $"{file} little-endian");
        }
    }

    [Test]
    public static void TiffPixelIsPointShiftsHalfAPixel()
    {
        using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, "copdem_f32_deflate_p3_point.gtif"));
        var cog = Run(CogFile.OpenAsync(src));
        Assert.Equal(GeoRasterType.PixelIsPoint, cog.RasterType);
        Assert.Equal(4326, cog.GeoKeys!.GeographicEpsg);
        var t = cog.FullResolution.Transform!.Value;
        // The file's tie point names the centre of pixel (0, 0) at (-98, 26); the corner is half a pixel up-left.
        var c = t.PixelCentre(0, 0);
        Assert.Near(-98.0, c.X, 1e-12);
        Assert.Near(26.0, c.Y, 1e-12);
        Assert.Near(-98.0 - 0.5 / 300, t.C, 1e-12);
        var p = t.CrsToPixel(c.X, c.Y);
        Assert.Near(0.5, p.Col, 1e-9);
        Assert.Near(0.5, p.Row, 1e-9);
    }

    [Test]
    public static void TiffRotatedTransformRoundTrips()
    {
        using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, "rotated_u8_none.gtif"));
        var cog = Run(CogFile.OpenAsync(src));
        var t = cog.FullResolution.Transform!.Value;
        Assert.False(t.IsNorthUp);
        var (x, y) = t.PixelToCrs(12.25, 33.5);
        var (col, row) = t.CrsToPixel(x, y);
        Assert.Near(12.25, col, 1e-9);
        Assert.Near(33.5, row, 1e-9);
    }

    [Test]
    public static void TiffUnsupportedCompressionThrowsNotSupported()
    {
        using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, Unsupported));
        var cog = Run(CogFile.OpenAsync(src));
        Assert.Equal(TiffCompression.Zstd, cog.FullResolution.Compression);
        var ex = Assert.Throws<NotSupportedException>(() => Run(cog.ReadTileAsync(0, 0, 0)));
        Assert.True(ex.Message.Contains("50000"), ex.Message);
    }

    [Test]
    public static void TiffTileIsPaddedAndWindowClipsEdges()
    {
        using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, "3dep_f32_lzw_p3_nodata.gtif"));
        var cog = Run(CogFile.OpenAsync(src));
        var lv = cog.FullResolution; // 330 x 270, 128 px tiles: the last column and row of tiles are partial
        int tx = lv.TilesAcross - 1, ty = lv.TilesDown - 1;
        var tile = Run(cog.ReadTileAsync(0, tx, ty));
        Assert.Equal(lv.TileWidth, tile.Width);
        Assert.Equal(lv.TileHeight, tile.Height);
        var (vw, vh) = lv.ValidTileSize(tx, ty);
        Assert.Equal(330 - 2 * 128, vw);
        Assert.Equal(270 - 2 * 128, vh);
        var win = Run(cog.ReadWindowAsync(0, tx * 128, ty * 128, vw, vh));
        var tf = tile.As<float>();
        var wf = win.As<float>();
        for (int y = 0; y < vh; y++)
            for (int x = 0; x < vw; x++)
                Assert.Equal(tf[y * tile.Width + x], wf[y * vw + x]);

        // A window hanging off the bottom-right corner: outside pixels are NoData, inside ones the image.
        var off = Run(cog.ReadWindowAsync(0, 320, 260, 20, 20));
        var inner = Run(cog.ReadWindowAsync(0, 300, 250, 30, 20));
        var of = off.As<float>();
        for (int y = 0; y < 20; y++)
            for (int x = 0; x < 20; x++)
            {
                float v = of[y * 20 + x];
                if (x < 10 && y < 10) Assert.Equal(inner.As<float>()[(y + 10) * 30 + x + 20], v);
                else Assert.Equal(-999999f, v);
            }

        // Entirely outside the image.
        var none = Run(cog.ReadWindowAsync(0, -50, -50, 10, 10));
        Assert.True(none.As<float>().ToArray().All(v => v == -999999f));
    }

    [Test]
    public static void TiffConcurrentTileReadsMatchSequential()
    {
        foreach (var file in new[] { "worldcover_u16x4_deflate_p2.gtif", "3dep_f32_lzw_p3_nodata.gtif", "planar_u8x3_lzw_p2.gtif" })
        {
            using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, file));
            // Small header reads so the tile tables load lazily, raced by many first readers.
            var cog = Run(CogFile.OpenAsync(src, 512, 256));
            var jobs = new List<(int L, int X, int Y)>();
            for (int l = 0; l < cog.Levels.Count; l++)
                for (int y = 0; y < cog.Levels[l].TilesDown; y++)
                    for (int x = 0; x < cog.Levels[l].TilesAcross; x++)
                        jobs.Add((l, x, y));
            var parallel = new ConcurrentDictionary<(int, int, int), string>();
            var all = Enumerable.Range(0, 4).SelectMany(_ => jobs).ToArray();
            Parallel.ForEach(all, new ParallelOptions { MaxDegreeOfParallelism = 16 }, j =>
            {
                var h = Sha(Run(cog.ReadTileAsync(j.L, j.X, j.Y)).Data);
                parallel.AddOrUpdate(j, h, (_, old) => old == h ? old : "MISMATCH");
            });
            using var src2 = new LocalFileRangeSource(Path.Combine(FixtureDir, file));
            var seq = Run(CogFile.OpenAsync(src2));
            foreach (var j in jobs)
                Assert.Equal(Sha(Run(seq.ReadTileAsync(j.L, j.X, j.Y)).Data), parallel[j], $"{file} tile {j}");
        }
    }

    /// <summary>Counts reads, to check the header and tile tables are fetched lazily and with few requests.</summary>
    internal sealed class CountingSource(IRangeSource inner) : IRangeSource
    {
        public int Reads;
        public long Bytes;
        public string Id => inner.Id;
        public long? Length => inner.Length;
        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            Interlocked.Add(ref Bytes, length);
            return inner.ReadAsync(offset, length, ct);
        }
    }

    [Test]
    public static void TiffOpenUsesOneReadAndTilesOneEach()
    {
        using var file = new LocalFileRangeSource(Path.Combine(FixtureDir, "noaa_u8x4_deflate_p1.gtif"));
        var src = new CountingSource(file);
        var cog = Run(CogFile.OpenAsync(src));
        Assert.Equal(1, src.Reads, "a GDAL COG opens with its first 64 KB");
        Run(cog.ReadTileAsync(0, 1, 1));
        Assert.Equal(2, src.Reads, "one tile, one read");
    }

    [Test]
    public static void TiffTinyHeaderReadsGiveTheSamePixels()
    {
        var exp = Expected();
        foreach (var name in new[] { "naip_u8x4_deflate_p2_mask.gtif", "bigendian_bigtiff_f32_lzw_p3.gtif", "strips_u16_deflate_p2.gtif" })
        {
            using var file = new LocalFileRangeSource(Path.Combine(FixtureDir, name));
            var src = new CountingSource(file);
            var cog = Run(CogFile.OpenAsync(src, 64, 64));
            int afterOpen = src.Reads;
            Assert.True(afterOpen > 1, $"{name}: tiny reads need several requests");
            var levels = exp.GetProperty(name).GetProperty("levels");
            for (int l = 0; l < cog.Levels.Count; l++)
            {
                var lv = cog.Levels[l];
                Assert.Equal(levels[l].GetProperty("sha256").GetString(), Sha(Run(cog.ReadWindowAsync(l, 0, 0, lv.Width, lv.Height)).Data), $"{name} L{l}");
            }
        }
    }

    [Test]
    public static void TiffMaskIfdsAreNotLevels()
    {
        using var src = new LocalFileRangeSource(Path.Combine(FixtureDir, "naip_u8x4_deflate_p2_mask.gtif"));
        var cog = Run(CogFile.OpenAsync(src));
        Assert.Equal(3, cog.Levels.Count);
        Assert.True(cog.Levels.All(l => l.SamplesPerPixel == 4));
        Assert.Equal("520,260,130", string.Join(",", cog.Levels.Select(l => l.Width)));
    }

    [Test]
    public static void TiffNotATiffIsInvalidData()
    {
        string path = Path.Combine(Path.GetTempPath(), $"es-not-tiff-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, "PK\x03\x04 hello world"u8.ToArray());
        try
        {
            using var src = new LocalFileRangeSource(path);
            Assert.Throws<InvalidDataException>(() => Run(CogFile.OpenAsync(src)));
        }
        finally { File.Delete(path); }
    }
}

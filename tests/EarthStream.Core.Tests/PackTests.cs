using System.Buffers.Binary;
using System.Text;
using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Tests;

public static class PackTests
{
    /// <summary>A temp directory deleted on dispose. Fixtures are a few MB at most.</summary>
    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "EarthStreamTests", Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private static LayerInfo Info(string name = "test", int min = 11, int max = 12, int priority = 10) => new()
    {
        Name = name, Kind = "albedo", MinLevel = min, MaxLevel = max, Priority = priority, Licence = "CC0",
    };

    /// <summary>A page whose pixels depend on the key and the texel, so mix-ups and offsets show.</summary>
    private static byte[] Pattern(PageKey key, byte alpha = 255)
    {
        var rgba = new byte[PageLayout.PageBytes];
        for (int row = 0; row < PageLayout.PageSize; row++)
        for (int col = 0; col < PageLayout.PageSize; col++)
        {
            int i = (row * PageLayout.PageSize + col) * 4;
            rgba[i] = (byte)(col + key.X);
            rgba[i + 1] = (byte)(row + key.Y);
            rgba[i + 2] = (byte)(key.Level * 10 + key.Face);
            rgba[i + 3] = alpha;
        }
        return rgba;
    }

    private static readonly PageKey A = new(3, 11, 894, 520);
    private static readonly PageKey B = new(3, 11, 895, 520);
    private static readonly PageKey C = new(3, 11, 894, 521);   // constant page
    private static readonly PageKey D = new(3, 12, 1789, 1041); // child of A
    private static readonly PageKey E = new(0, 11, 0, 0);

    private static void WriteFixture(string dir)
    {
        PackWriter.WriteLayer(dir, Info(), new[]
        {
            PackWriter.FromRgba(B, Pattern(B)), // deliberately unsorted: the writer sorts
            PackWriter.FromRgba(A, Pattern(A)),
            PackWriter.FromColour(C, 10, 20, 30, 0),
            PackWriter.FromRgba(D, Pattern(D)),
            PackWriter.FromRgba(E, Pattern(E)),
        });
    }

    [Test]
    public static void SiteCorrectionsRespectCoverageAndLeaveCachedBytesAlone()
    {
        using var original = new TempDir();
        using var patch = new TempDir();
        PackWriter.WriteLayer(original.Path, Info(), [
            PackWriter.FromColour(A, 0, 0, 0, 135),
            PackWriter.FromColour(B, 50, 60, 70, 0)]);
        PackWriter.WriteLayer(patch.Path, Info(), [
            PackWriter.FromColour(A, 255, 255, 255, 128),
            PackWriter.FromColour(B, 255, 255, 255, 255),
            PackWriter.FromColour(C, 255, 255, 255, 255)]);
        using var layer = PackLayer.Open(original.Path);
        bool active = true;
        using var source = new SitePhotoSource(layer, message => Assert.Fail(message));
        source.Add(patch.Path, () => active);
        var buf = new byte[PageLayout.PageBytes];
        Assert.Equal(PageLoadStatus.Loaded, source.Load(A, buf));
        Assert.Near(188, buf[0], 1);
        Assert.Equal((byte)135, buf[3]);
        Assert.Equal(PageLoadStatus.Loaded, source.Load(B, buf));
        Assert.Equal((byte)50, buf[0]);
        Assert.Equal((byte)0, buf[3]);
        Assert.False(source.HasPage(C));
        Assert.Equal(PageLoadStatus.Missing, source.Load(C, buf));
        active = false;
        Assert.Equal(PageLoadStatus.Loaded, source.Load(A, buf));
        Assert.Equal((byte)0, buf[0]);
    }

    [Test]
    public static void PreparedSitePacksDecodeWithGamePageReader()
    {
        foreach (string site in new[] { "lc39a", "starbase_merged2" })
        {
            string root = Path.Combine(BuildingTests.DataRoot, "buildings", site);
            if (!Directory.Exists(Path.Combine(root, "prepared"))) continue;
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(Path.Combine(root, "manifest.json"))));
            string path = Path.Combine(root, "prepared", site == "lc39a" ? "v3" : "v2", hash);
            if (!Directory.Exists(path)) continue;
            var messages = new List<string>();
            var set = Buildings.BuildingSet.Load(Path.Combine(path, "manifest.json"), messages);
            Assert.True(set != null && messages.Count == 0);
            using var layer = PackLayer.Open(Path.Combine(path, "ground"));
            var rgba = new byte[PageLayout.PageBytes];
            int count = 0;
            for (int level = 13; level <= 18; level++)
            {
                var file = layer.GetPack(3, level) ?? throw new AssertionException($"missing L{level}");
                foreach (ulong value in file.Keys)
                {
                    var key = PageKey.FromValue(value);
                    Assert.Equal(PageLoadStatus.Loaded, layer.Load(key, rgba));
                    if (level > 13) Assert.True(layer.HasPage(key.Parent), $"no parent of {key}");
                    count++;
                }
            }
            Console.WriteLine($"      {site}: {count} corrected pages checked");
            Assert.True(count > 0);
        }
    }

    [Test]
    public static void WriteThenReadLayer()
    {
        using var tmp = new TempDir();
        WriteFixture(tmp.Path);
        using var layer = PackLayer.Open(tmp.Path);
        Assert.Equal("test", layer.Info.Name);

        var buf = new byte[PageLayout.PageBytes];
        foreach (var k in new[] { A, B, D, E })
        {
            Assert.True(layer.HasPage(k));
            Assert.Equal(PageLoadStatus.Loaded, layer.Load(k, buf));
            Assert.True(buf.AsSpan().SequenceEqual(Pattern(k)), $"pixels of {k}");
        }

        Assert.Equal(PageLoadStatus.Loaded, layer.Load(C, buf));
        for (int i = 0; i < buf.Length; i += 4)
            if (buf[i] != 10 || buf[i + 1] != 20 || buf[i + 2] != 30 || buf[i + 3] != 0) Assert.Fail($"constant page wrong at byte {i}");

        Assert.False(layer.HasPage(new PageKey(3, 11, 0, 0)));
        Assert.Equal(PageLoadStatus.Missing, layer.Load(new PageKey(3, 11, 0, 0), buf));
        Assert.Equal(PageLoadStatus.Missing, layer.Load(new PageKey(4, 11, 0, 0), buf), "no pack file at all");
        Assert.Equal(PageLoadStatus.Missing, layer.Load(new PageKey(3, 5, 0, 0), buf), "level outside the layer");
    }

    [Test]
    public static void MayHaveDataCoversLevelsAboveTheLayer()
    {
        using var tmp = new TempDir();
        WriteFixture(tmp.Path);
        using var layer = PackLayer.Open(tmp.Path);
        Assert.True(layer.MayHaveData(A.AncestorAt(0)));
        Assert.True(layer.MayHaveData(A.AncestorAt(5)));
        Assert.True(layer.MayHaveData(E.AncestorAt(3)));
        Assert.False(layer.MayHaveData(new PageKey(3, 5, 0, 0)));
        Assert.False(layer.MayHaveData(new PageKey(1, 0, 0, 0)));
        Assert.True(layer.MayHaveData(D));
        Assert.False(layer.MayHaveData(D.Child(0)), "below maxLevel");
    }

    /// <summary>The bytes on disk follow format.md §3 exactly (independent of the reader).</summary>
    [Test]
    public static void OnDiskLayoutMatchesFormat()
    {
        using var tmp = new TempDir();
        WriteFixture(tmp.Path);
        byte[] file = File.ReadAllBytes(PackFormat.PackPath(tmp.Path, 3, 11));
        Assert.Equal("ESPK", Encoding.ASCII.GetString(file, 0, 4));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(8)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(12)));

        ulong previous = 0;
        for (int i = 0; i < 3; i++)
        {
            var e = file.AsSpan(16 + 24 * i);
            ulong key = BinaryPrimitives.ReadUInt64LittleEndian(e);
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(e[8..]);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(e[16..]);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(e[20..]);
            Assert.True(key > previous, "index sorted by key");
            previous = key;
            Assert.True(offset >= 16 + 24 * 3 && offset + length <= (ulong)file.Length);
            if (key == C.Value)
            {
                Assert.Equal(1u, flags);
                Assert.Equal(4u, length);
            }
            else
            {
                Assert.Equal(0u, flags);
                Assert.Equal(0x78, (int)file[offset], "zlib header byte (RFC 1950)");
            }
        }
        Assert.Equal(A.Value, BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(16)), "A (y=520, x=894) sorts first");
    }

    [Test]
    public static void ParsesLayerJsonFromSpec()
    {
        const string json = """
            { "name": "starbase_noaa2022", "kind": "albedo", "format": "rgba8-deflate",
              "pageSize": 256, "gutter": 8, "minLevel": 11, "maxLevel": 18,
              "priority": 100, "attribution": "...", "licence": "CC0",
              "source": ["..."], "built": "2026-12-13T00:00:00Z", "builderVersion": "0.1" }
            """;
        var info = LayerInfo.Parse(json);
        info.Validate();
        Assert.Equal(("starbase_noaa2022", 11, 18, 100), (info.Name, info.MinLevel, info.MaxLevel, info.Priority));
        Assert.Throws<NotSupportedException>(() => (info with { Format = "bc7-zstd" }).Validate());
        Assert.Throws<NotSupportedException>(() => (info with { Gutter = 4 }).Validate());
        Assert.Throws<InvalidDataException>(() => (info with { Kind = "elevation" }).Validate());
        foreach (string kind in new[] { "albedo", "night", "water" }) (info with { Kind = kind }).Validate();

        // The level range and kind are required: a missing range must not read as 0..0.
        Assert.Throws<InvalidDataException>(() => LayerInfo.Parse(json.Replace("\"minLevel\": 11,", "")));
        Assert.Throws<InvalidDataException>(() => LayerInfo.Parse(json.Replace("\"maxLevel\": 18,", "")));
        Assert.Throws<InvalidDataException>(() => LayerInfo.Parse(json.Replace("\"kind\": \"albedo\",", "")));
        Assert.Throws<InvalidDataException>(() => LayerInfo.Parse("{ not json"));
        // Optional fields may be left out.
        var minimal = LayerInfo.Parse("""{ "name": "m", "kind": "night", "minLevel": 5, "maxLevel": 10 }""");
        minimal.Validate();
        Assert.Equal(("night", LayerInfo.FormatRgba8Deflate, 5, 10), (minimal.Kind, minimal.Format, minimal.MinLevel, minimal.MaxLevel));
    }

    [Test]
    public static void RejectsMalformedPacks()
    {
        using var tmp = new TempDir();
        string path = Path.Combine(tmp.Path, "bad.pack");

        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("NOPE").Concat(new byte[12]).ToArray());
        Assert.Throws<InvalidDataException>(() => PackFile.Open(path, 3, 11).Dispose());

        // Unsorted index, written by hand.
        var blob = PackFormat.ConstantBlob(1, 2, 3, 4);
        var bytes = new byte[16 + 48 + 8];
        PackFormat.WriteHeader(bytes, 2);
        PackFormat.WriteEntry(bytes.AsSpan(16), new PackFormat.IndexEntry(B.Value, 64, 4, 1));
        PackFormat.WriteEntry(bytes.AsSpan(40), new PackFormat.IndexEntry(A.Value, 68, 4, 1));
        blob.CopyTo(bytes, 64); blob.CopyTo(bytes, 68);
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => PackFile.Open(path, 3, 11).Dispose());

        // Correctly sorted, but in the wrong file for its keys.
        PackFormat.WriteEntry(bytes.AsSpan(16), new PackFormat.IndexEntry(A.Value, 64, 4, 1));
        PackFormat.WriteEntry(bytes.AsSpan(40), new PackFormat.IndexEntry(B.Value, 68, 4, 1));
        File.WriteAllBytes(path, bytes);
        using (var ok = PackFile.Open(path, 3, 11)) Assert.Equal(2, ok.PageCount);
        Assert.Throws<InvalidDataException>(() => PackFile.Open(path, 3, 12).Dispose());

        // Blob past the end of file.
        PackFormat.WriteEntry(bytes.AsSpan(40), new PackFormat.IndexEntry(B.Value, 68, 400, 0));
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => PackFile.Open(path, 3, 11).Dispose());

        // Offset + length wraps around 2^64 to a small number: must be rejected, not read as "inside the file".
        PackFormat.WriteEntry(bytes.AsSpan(40), new PackFormat.IndexEntry(B.Value, ulong.MaxValue - 5, 10, 0));
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => PackFile.Open(path, 3, 11).Dispose());

        // Offset inside the index area.
        PackFormat.WriteEntry(bytes.AsSpan(40), new PackFormat.IndexEntry(B.Value, 20, 4, 1));
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => PackFile.Open(path, 3, 11).Dispose());
    }

    /// <summary>The compact in-memory index gives back exactly what the file says, across chunk boundaries.</summary>
    [Test]
    public static void LargeIndexRoundTrips()
    {
        using var tmp = new TempDir();
        string path = Path.Combine(tmp.Path, "f1", "L7.pack");
        var rng = new Random(3);
        var pages = new List<PackWriter.Page>();
        for (int i = 0; i < 5000; i++) // more than two read chunks
        {
            var key = new PageKey(1, 7, i % 128, i / 128);
            pages.Add(rng.Next(3) == 0
                ? PackWriter.FromColour(key, (byte)i, (byte)(i >> 8), 7, 255)
                : new PackWriter.Page(key, new byte[rng.Next(1, 40)], false));
        }
        PackWriter.WritePack(path, pages);
        using var pack = PackFile.Open(path, 1, 7);
        Assert.Equal(5000, pack.PageCount);
        ulong expectedOffset = PackFormat.HeaderSize + 5000UL * PackFormat.IndexEntrySize;
        foreach (var p in pages) // the writer keeps this order: keys are already ascending
        {
            Assert.True(pack.TryGetEntry(p.Key, out var e), $"{p.Key} found");
            Assert.Equal(new PackFormat.IndexEntry(p.Key.Value, expectedOffset, (uint)p.Blob.Length, p.Constant ? PackFormat.FlagConstant : 0), e);
            expectedOffset += (ulong)p.Blob.Length;
        }
        Assert.False(pack.Contains(new PageKey(1, 7, 127, 127)));
    }

    /// <summary>A corrupt pack inside a layer fails soft: it reads as missing and the reason is queued for logging.</summary>
    [Test]
    public static void CorruptPackInLayerFailsSoft()
    {
        using var tmp = new TempDir();
        WriteFixture(tmp.Path);
        File.WriteAllBytes(PackFormat.PackPath(tmp.Path, 3, 12), new byte[10]);
        using var layer = PackLayer.Open(tmp.Path);
        Assert.False(layer.HasPage(D));
        Assert.True(layer.Errors.TryDequeue(out var msg) && msg.Contains("L12.pack"), "error queued");
        Assert.True(layer.HasPage(A), "other packs unaffected");
    }

    /// <summary>A blob that does not inflate to a full page throws, which the loader turns into Failed.</summary>
    [Test]
    public static void TruncatedBlobFails()
    {
        using var tmp = new TempDir();
        var full = PackFormat.EncodeRgba(Pattern(A));
        PackWriter.WriteLayer(tmp.Path, Info(), new[] { new PackWriter.Page(A, full[..(full.Length / 2)], false) });
        using var layer = PackLayer.Open(tmp.Path);
        Assert.Throws<InvalidDataException>(() => layer.Load(A, new byte[PageLayout.PageBytes]));

        using var loader = new PageLoader(layer, workerCount: 1);
        loader.Request(A, PagePriority.Now(11, 1));
        var results = LoaderTests.DrainUntil(loader, 1);
        Assert.Equal(PageLoadStatus.Failed, results[0].Status);
        Assert.True(results[0].Error!.Contains("InvalidData"));
    }

    [Test]
    public static void ConcurrentReadsAreConsistent()
    {
        using var tmp = new TempDir();
        WriteFixture(tmp.Path);
        using var layer = PackLayer.Open(tmp.Path);
        var keys = new[] { A, B, D, E };
        var expected = keys.ToDictionary(k => k.Value, k => Pattern(k));
        int failures = 0;
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, t =>
        {
            var buf = new byte[PageLayout.PageBytes];
            var rng = new Random(t);
            for (int i = 0; i < 60; i++)
            {
                var k = keys[rng.Next(keys.Length)];
                if (layer.Load(k, buf) != PageLoadStatus.Loaded || !buf.AsSpan().SequenceEqual(expected[k.Value]))
                    Interlocked.Increment(ref failures);
            }
        });
        Assert.Equal(0, failures, "mismatched concurrent reads");
    }

    /// <summary>Transparent texels of the higher-priority layer show the lower layer through.</summary>
    [Test]
    public static void LayerStackComposites()
    {
        using var tmp = new TempDir();
        string top = Path.Combine(tmp.Path, "top"), bottom = Path.Combine(tmp.Path, "bottom");

        // Top: left half opaque red, right half transparent, one column half-transparent green.
        var topPixels = new byte[PageLayout.PageBytes];
        for (int row = 0; row < 256; row++)
        for (int col = 0; col < 256; col++)
        {
            int i = (row * 256 + col) * 4;
            if (col < 128) { topPixels[i] = 255; topPixels[i + 3] = 255; }
            else if (col == 200) { topPixels[i + 1] = 255; topPixels[i + 3] = 128; }
        }
        PackWriter.WriteLayer(top, Info("top", priority: 100), new[] { PackWriter.FromRgba(A, topPixels) });
        PackWriter.WriteLayer(bottom, Info("bottom", priority: 10), new[]
        {
            PackWriter.FromColour(A, 0, 0, 255, 255),
            PackWriter.FromColour(B, 1, 2, 3, 255),
        });

        using var l1 = PackLayer.Open(top);
        using var l2 = PackLayer.Open(bottom);
        var stack = LayerStack.FromPackLayers(new[] { l2, l1 }); // order given wrong on purpose
        Assert.Equal("top", ((PackLayer)stack.Layers[0]).Info.Name);

        var buf = new byte[PageLayout.PageBytes];
        Assert.Equal(PageLoadStatus.Loaded, stack.Load(A, buf));
        Assert.Equal((255, 0, 0, 255), Pixel(buf, 10, 10), "top wins where opaque");
        Assert.Equal((0, 0, 255, 255), Pixel(buf, 150, 10), "bottom shows through");
        var (r, g, b, a) = Pixel(buf, 200, 10);
        Assert.Equal(255, a);
        // Blended in linear light (LinearBlend): 50 % of full green / blue is sRGB 188 / 187, not 128 / 127.
        Assert.Near(188, g, 1); Assert.Near(187, b, 1); Assert.Equal(0, r);

        Assert.Equal(PageLoadStatus.Loaded, stack.Load(B, buf), "page only in the bottom layer");
        Assert.Equal((1, 2, 3, 255), Pixel(buf, 0, 0));
        Assert.Equal(PageLoadStatus.Missing, stack.Load(E, buf));
        Assert.True(stack.MayHaveData(A.AncestorAt(2)));
    }

    /// <summary>A corrupt blob in the top layer does not hide the same page in the layer underneath.</summary>
    [Test]
    public static void LayerStackSkipsACorruptLayer()
    {
        using var tmp = new TempDir();
        string top = Path.Combine(tmp.Path, "top"), bottom = Path.Combine(tmp.Path, "bottom");
        var full = PackFormat.EncodeRgba(Pattern(A));
        PackWriter.WriteLayer(top, Info("top", priority: 100), new[]
        {
            new PackWriter.Page(A, full[..(full.Length / 2)], false), // truncated
            new PackWriter.Page(B, full[..(full.Length / 2)], false), // truncated, and nowhere else
        });
        PackWriter.WriteLayer(bottom, Info("bottom", priority: 10), new[] { PackWriter.FromColour(A, 9, 8, 7, 255) });
        using var l1 = PackLayer.Open(top);
        using var l2 = PackLayer.Open(bottom);
        var stack = LayerStack.FromPackLayers(new[] { l1, l2 });

        var buf = new byte[PageLayout.PageBytes];
        Assert.Equal(PageLoadStatus.Loaded, stack.Load(A, buf), "the bottom layer serves the page");
        Assert.Equal((9, 8, 7, 255), Pixel(buf, 100, 100));

        // With no layer to fall back on, the error still surfaces (and the loader reports it as Failed).
        Assert.Throws<InvalidDataException>(() => stack.Load(B, buf));
    }

    private static (int R, int G, int B, int A) Pixel(byte[] rgba, int col, int row)
    {
        int i = (row * 256 + col) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
    }
}

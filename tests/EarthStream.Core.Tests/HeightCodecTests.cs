using System.Buffers.Binary;
using EarthStream.Core.Buildings;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;

namespace EarthStream.Core.Tests;

public static class HeightCodecTests
{
    private static string Hex(uint code)
    {
        Span<byte> b = stackalloc byte[4];
        HeightCodec.Write(b, code);
        return Convert.ToHexString(b);
    }

    [Test]
    public static void GoldenVectors()
    {
        // Design 09 §3.2, bytes in file order; the baker's twin codec carries the same three.
        Assert.Equal("D693E1FF", Hex(HeightCodec.Encode(2.67, 1)));
        Assert.Equal("84912180", Hex(HeightCodec.Encode(-0.30, 0.5)));
        Assert.Equal("C0912100", Hex(HeightCodec.Encode(0, 0)));
    }

    [Test]
    public static void DecodeRoundTripsAndClamps()
    {
        foreach (double h in new[] { 0.0, 2.67, -0.3, 0.15, -95.0, 8848.86, -10935.0 })
            Assert.Near(h, HeightCodec.DecodeHeight(HeightCodec.Encode(h, 1)), 0.0035, $"h {h}");
        Assert.Near(-11000, HeightCodec.DecodeHeight(HeightCodec.Encode(-20000, 1)), 1e-3);
        Assert.Near(9971.515, HeightCodec.DecodeHeight(HeightCodec.Encode(20000, 1)), 1e-2);
        Assert.Equal(1f, HeightCodec.DecodeCoverage(HeightCodec.Encode(0, 7)));
        Assert.Equal(0f, HeightCodec.DecodeCoverage(HeightCodec.Encode(0, -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => HeightCodec.Encode(double.NaN, 1));
        // The alpha byte is the top 8 bits of coverage.
        for (int c = 0; c <= HeightCodec.MaxCoverage; c += 31)
        {
            uint code = HeightCodec.Encode(1.0, c / 1023.0);
            Assert.Equal(c >> 2, (int)(code >> 24));
        }
    }

    [Test]
    public static void BilinearIsPremultipliedAndHitsTexelCentres()
    {
        var page = new byte[PageLayout.PageBytes];
        void Set(int x, int y, double h, double c) => HeightCodec.Write(page.AsSpan((y * 256 + x) * 4, 4), HeightCodec.Encode(h, c));
        Set(100, 50, 10, 1);
        Set(101, 50, 20, 0);   // no weight: its height must not leak in
        Set(100, 51, 10, 1);
        Set(101, 51, 30, 0);
        HeightSampling.Bilinear(page, 100.5, 50.5, out float h, out float c);
        Assert.Equal(10f, h);
        Assert.Equal(1f, c);
        HeightSampling.Bilinear(page, 101.0, 51.0, out h, out c);
        Assert.Near(10, h, 1e-5);
        Assert.Near(0.5, c, 1e-6);
        // All weights 0: plain bilinear of the heights (unused, but defined).
        HeightSampling.Bilinear(page, 101.5, 50.5, out h, out c);
        Assert.Equal(0f, c);
        Assert.Equal(20f, h);
    }

    [Test]
    public static void CapeDeckIndependentOfVisiblePlate()
    {
        var header = new ClipmapHeader { Armed = true, CapeDeck = true };
        var row = new byte[ClipmapLayout.HeaderRowBytes];
        ClipmapLayout.WriteHeader(row, header);
        Assert.Equal(9, row[5]);
        header.CapePlate = true;
        ClipmapLayout.WriteHeader(row, header);
        Assert.Equal(13, row[5]);
    }

    [Test]
    public static void HeaderLayout()
    {
        var header = new ClipmapHeader
        {
            Armed = true, DebugTint = true, WindowFace = 3, LevelBias = -0.5f, SagK = 0.003f, SagCapM = 5f,
            OceanD0M = 0.15f, OceanD1M = 0.8f, OceanMaxLevel = 9,
        };
        header.Levels[0] = (12_345, -6_789, true);
        header.Levels[10] = (7_000_000, 4_000_000, false);
        var row = new byte[ClipmapLayout.HeaderRowBytes];
        row.AsSpan().Fill(0xAA);
        ClipmapLayout.WriteHeader(row, header);
        Assert.Equal("45534831", Convert.ToHexString(row, 0, 4));
        Span<byte> seed = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(seed, ClipmapLayout.Seed);
        Assert.True(seed.SequenceEqual(row.AsSpan(0, 4)), "Seed bytes are the magic");
        Assert.Equal("0103050F", Convert.ToHexString(row, 4, 4));
        Assert.Equal("037C0632", Convert.ToHexString(row, 8, 4));     // face 3, bias -4 + 128, sag 6 x 0.0005, cap 50 dm
        Assert.Equal("0F080900", Convert.ToHexString(row, 12, 4));    // 15 cm, 8 dm, max level 9
        Assert.Equal(0, row[16]);                                     // reserved texels are zero
        Assert.Equal(12_345, BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(8 * 4)));
        Assert.Equal(-6_789, BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(9 * 4)));
        Assert.Equal(1, row[10 * 4]);
        int t10 = 8 + 4 * 10;
        Assert.Equal(7_000_000, BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(t10 * 4)));
        Assert.Equal(4_000_000, BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan((t10 + 1) * 4)));
        Assert.Equal(0, row[(t10 + 2) * 4]);
        Assert.Equal(0, row[^1]);
        Assert.Equal((1024, 2048), ClipmapLayout.TileOrigin(9));
        Assert.Equal((3072, 2048), ClipmapLayout.TileOrigin(ClipmapLayout.HeaderTile));
    }

    [Test]
    public static void LevelForVertexSpacing()
    {
        // The 2.22 m ring: log2(2 / (240 · spacing)) = 14.36 (design 09 §1.6 step 3).
        double spacing = 2.0 / (240 * Math.Pow(2, 14.36));
        Assert.Equal(15, HeightLevelMath.LevelForVertexSpacing(spacing, 0));
        Assert.Equal(14, HeightLevelMath.LevelForVertexSpacing(spacing, -0.5));
        Assert.Equal(15, HeightLevelMath.LevelForVertexSpacing(0, -0.5));
        Assert.Equal(5, HeightLevelMath.LevelForVertexSpacing(1, 0));
        Assert.Equal(124, HeightLevelMath.BiasByte(-0.5));
        Assert.Equal(-0.5, HeightLevelMath.BiasFromByte(124));
        Assert.Equal(-1, HeightLevelMath.FloorDiv(-1, 240));
        Assert.Equal(-1, HeightLevelMath.FloorDiv(-240, 240));
        Assert.Equal(-2, HeightLevelMath.FloorDiv(-241, 240));
    }

    [Test]
    public static void LayerInfoAcceptsHeightOnlyWithItsCode()
    {
        var info = HeightTestFixtures.Info("h", 5, 15);
        info.Validate();
        var json = LayerInfo.Parse("""
            { "name": "starbase_heights", "kind": "height", "format": "rgba8-deflate", "minLevel": 5, "maxLevel": 15, "priority": 100,
              "heightCoding": { "name": "h22c10", "stepM": 0.005, "zeroCode": 2200000 },
              "verticalDatum": { "source": "NAVD88", "offsetM": 0.02 }, "seaBand": { "waterMaxM": -0.3, "landMinM": 0.15 },
              "sources": ["a"] }
            """);
        json.Validate();
        Assert.Equal(0.02, json.VerticalDatum!.OffsetM);
        Assert.Equal(-0.3, json.SeaBand!.WaterMaxM);
        Assert.Throws<InvalidDataException>(() => (info with { HeightCoding = null }).Validate());
        Assert.Throws<NotSupportedException>(() => (info with { HeightCoding = info.HeightCoding! with { StepM = 0.01 } }).Validate());
    }
}

public static class HeightDryLandTests
{
    [Test]
    public static void DryLand()
    {
        Assert.True(DryLandRule.IsDryLand(true, 1f, 2.9f, 0));
        Assert.True(DryLandRule.IsDryLand(true, 1022f / 1023f, 0.15f, 0));
        Assert.False(DryLandRule.IsDryLand(true, 0.998f, 2.9f, 0));
        Assert.False(DryLandRule.IsDryLand(true, 1f, 0.10f, 0));          // exactly +0.10 m
        Assert.False(DryLandRule.IsDryLand(true, 1f, -0.3f, 0));
        Assert.False(DryLandRule.IsDryLand(true, 1f, float.NaN, 0));
        Assert.False(DryLandRule.IsDryLand(true, float.NaN, 2.9f, 0));
        Assert.False(DryLandRule.IsDryLand(true, 1f, 2.9f, double.NaN));
        Assert.False(DryLandRule.IsDryLand(false, 1f, 2.9f, 0));          // no sample
    }

    [Test]
    public static void FloatingCraftKeepsTheOcean()
    {
        Assert.True(DryLandRule.ShouldZeroOcean(dryLand: true, floating: false));
        Assert.False(DryLandRule.ShouldZeroOcean(dryLand: true, floating: true));
        Assert.False(DryLandRule.ShouldZeroOcean(dryLand: false, floating: false));
        Assert.False(DryLandRule.ShouldZeroOcean(dryLand: false, floating: true));
    }
}

public static class HeightBuildingTests
{
    [Test]
    public static void BaseFloorAndReadinessForRealHeights()
    {
        double[] flats = [0.36, 0.41, 0.44];
        Assert.Equal(BaseStatus.UnderSea, BasePlacement.Compute(flats, 8).Status);
        var r = BasePlacement.Compute(flats, 8, BasePlacement.MinBaseHeightsM);
        Assert.Equal(BaseStatus.Ok, r.Status);
        Assert.Equal(0.36, r.Base);
        Assert.Equal(BaseStatus.UnderSea, BasePlacement.Compute([0.05, 0.06], 8, BasePlacement.MinBaseHeightsM).Status);
        Assert.True(BasePlacement.LandmarkReadyAnyDatum(2.9));
        Assert.False(BasePlacement.LandmarkReady(2.9));
        Assert.False(BasePlacement.LandmarkReadyAnyDatum(0));
        Assert.False(BasePlacement.LandmarkReadyAnyDatum(double.NaN));
    }
}

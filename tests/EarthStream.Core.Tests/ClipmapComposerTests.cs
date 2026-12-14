using EarthStream.Core.Heights;
using EarthStream.Core.Packs;
using static EarthStream.Core.Tests.HeightTestFixtures;

namespace EarthStream.Core.Tests;

public static class ClipmapComposerTests
{
    /// <summary>
    /// Every <paramref name="stride"/>-th texel of a composed tile against the shared sampling rule at that level, at
    /// the texel centre (through the direction when it is off the face). Returns how many texels had coverage.
    /// </summary>
    private static int CheckAgainstSampler(HeightLayerSet set, HeightPageStore store, int level, int face, int ox, int oy, byte[] tile, int stride)
    {
        long n = HeightLevelMath.FaceTexels(level);
        int covered = 0;
        for (int j = 0; j < ClipmapLayout.TileSize; j += stride)
        for (int i = (j / stride) % stride; i < ClipmapLayout.TileSize; i += stride)
        {
            long gx = ox + i, gy = oy + j;
            double u = HeightLevelMath.TexelCentre(gx, level), v = HeightLevelMath.TexelCentre(gy, level);
            int f = face;
            if (gx < 0 || gy < 0 || gx >= n || gy >= n) f = CubeMap.DirectionToFaceUv(CubeMap.FaceUvToCubePoint(face, u, v), out u, out v);
            uint code = HeightCodec.Read(tile.AsSpan((j * ClipmapLayout.TileSize + i) * 4, 4));
            if (!HeightField.Sample(set, f, u, v, level, store.GetForSampler, out float h, out float c))
            {
                Assert.Equal(0, HeightCodec.CoverageCode(code), $"L{level} texel {i},{j}: no data, so no coverage");
                continue;
            }
            Assert.Near(h, HeightCodec.DecodeHeight(code), 0.5 * HeightCodec.StepM + 1e-3, $"L{level} texel {i},{j} height");
            Assert.Near(c, HeightCodec.DecodeCoverage(code), 0.5 / 1023 + 1e-6, $"L{level} texel {i},{j} coverage");
            if (HeightCodec.CoverageCode(code) > 0) covered++;
        }
        return covered;
    }

    [Test]
    public static void ComposerEqualsSamplerAtTexelCentres()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (set, store, _) = Open(ramp.Layer);
        var tile = new byte[ClipmapLayout.TileBytes];
        var composer = new ClipmapComposer(set, store);
        foreach (int level in new[] { 15, 14, 13, 11, 8, 5 })
        {
            // Centred on the level-availability line at L15 and L14, so both the copy and the upsampled halves show.
            int ox = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.UMid, level));
            int oy = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.Vc, level));
            Assert.True(composer.ComposeTile(level, Face, ox, oy, tile, pinnedOnly: false), $"L{level} has coverage");
            int covered = CheckAgainstSampler(set, store, level, Face, ox, oy, tile, level >= 13 ? 3 : 1);
            Assert.True(covered > 1000, $"L{level}: {covered} covered texels checked");
        }
        store.Dispose();
    }

    [Test]
    public static void LevelAvailabilityBorderIsSeamlessInTheTile()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (set, store, _) = Open(ramp.Layer);
        var tile = new byte[ClipmapLayout.TileBytes];
        int ox = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.UMid, 15));
        int oy = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.Vc, 15));
        Assert.True(new ClipmapComposer(set, store).ComposeTile(15, Face, ox, oy, tile, false));
        long line = (long)Math.Round(HeightLevelMath.TexelCoord(ramp.UMid, 15)) - ox;   // first texel without an L15 page
        double slope = Ramp.SlopeU / HeightLevelMath.FaceTexels(15);
        for (int j = 0; j < ClipmapLayout.TileSize; j += 17)
        {
            float a = HeightCodec.DecodeHeight(HeightCodec.Read(tile.AsSpan((int)((j * 1024 + line - 1) * 4), 4)));
            float b = HeightCodec.DecodeHeight(HeightCodec.Read(tile.AsSpan((int)((j * 1024 + line) * 4), 4)));
            Assert.Near(slope, b - a, 2 * HeightCodec.StepM, $"row {j}: copied L15 texel next to upsampled L14 texel");
        }
        store.Dispose();
    }

    [Test]
    public static void OffFaceTexelsGoThroughTheNeighbouringFace()
    {
        using var tmp = new TempDir();
        static (double, double) F(Vec3d d) => (1000 * (d.X + 2 * d.Y + 3 * d.Z), 1.0);
        const int level = 10;
        long n = HeightLevelMath.FaceTexels(level);
        int ox = (int)n - 512, oy = (int)(n / 2) - 512;
        var keys = new HashSet<PageKey>();
        for (int j = 0; j < 1024; j += 8)
        for (int i = 0; i < 1024; i += 8)
        {
            var p = CubeMap.FaceUvToCubePoint(Face, HeightLevelMath.TexelCentre(ox + i, level), HeightLevelMath.TexelCentre(oy + j, level));
            for (int l = 5; l <= level; l++) keys.Add(PageKey.FromDirection(p, l));
        }
        var layer = Write(tmp.Sub("edge"), Info("edge", 5, level), keys, F);
        var (set, store, _) = Open(layer);
        var tile = new byte[ClipmapLayout.TileBytes];
        Assert.True(new ClipmapComposer(set, store).ComposeTile(level, Face, ox, oy, tile, false));
        int covered = CheckAgainstSampler(set, store, level, Face, ox, oy, tile, 5);
        Assert.True(covered > 30000, $"{covered} covered texels");
        // Across the edge the tile is as smooth as the field.
        int row = 512;
        float a = HeightCodec.DecodeHeight(HeightCodec.Read(tile.AsSpan((row * 1024 + 511) * 4, 4)));
        float b = HeightCodec.DecodeHeight(HeightCodec.Read(tile.AsSpan((row * 1024 + 512) * 4, 4)));
        Assert.AtMost(1.0, Math.Abs(a - b));
        store.Dispose();
    }

    [Test]
    public static void EmptyWindowIsNotUploaded()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (set, store, _) = Open(ramp.Layer);
        var tile = new byte[ClipmapLayout.TileBytes];
        tile.AsSpan().Fill(0x5A);
        Assert.False(new ClipmapComposer(set, store).ComposeTile(12, 0, 4096, 4096, tile, false));
        Assert.True(tile.AsSpan().IndexOfAnyExcept((byte)0) < 0, "an empty tile is cleared");
        store.Dispose();
    }

    [Test]
    public static void ComposerLeavesTheLruAlone()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (set, store, field) = Open(ramp.Layer);
        store.LoadPinned();
        var rng = new Random(2);
        for (int i = 0; i < 50; i++)
            field.TrySample(ramp.Dir(ramp.U0 + rng.NextDouble() * (ramp.U1 - ramp.U0), ramp.V0 + rng.NextDouble() * (ramp.V1 - ramp.V0)), out _, out _);
        var before = store.LruOrder();
        long loads = store.SyncLoads;
        Assert.True(before.Count > 3);

        var composer = new ClipmapComposer(set, store);
        var tile = new byte[ClipmapLayout.TileBytes];
        // Pinned only: a fine window is upsampled from the pinned L9 pages, with no IO.
        int ox = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.UMid, 15));
        int oy = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.Vc, 15));
        Assert.True(composer.ComposeTile(15, Face, ox, oy, tile, pinnedOnly: true));
        Assert.Equal(0, store.ComposerPages);
        int ox9 = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.Uc, 9));
        int oy9 = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.Vc, 9));
        Assert.True(composer.ComposeTile(9, Face, ox9, oy9, tile, pinnedOnly: true), "L9 composes from pinned pages");
        Assert.Equal(0, store.ComposerPages);

        foreach (int level in new[] { 15, 14, 13, 12 })
        {
            int x = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.UMid, level));
            int y = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(ramp.Vc, level));
            Assert.True(composer.ComposeTile(level, Face, x, y, tile, pinnedOnly: false));
        }
        Assert.True(store.ComposerPages > 0);
        Assert.AtMost(HeightPageStore.ComposerCapacity, store.ComposerPages);
        var after = store.LruOrder();
        Assert.Equal(before.Count, after.Count);
        for (int i = 0; i < before.Count; i++) Assert.Equal(before[i], after[i], $"LRU entry {i}");
        Assert.Equal(loads, store.SyncLoads);
        store.Dispose();
    }
}

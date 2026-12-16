using EarthStream.Core.Clutter;

namespace EarthStream.Core.Tests;

public static class ClutterTests
{
    private static ClutterMask Uniform(int face, int level, int x0, int y0, int w, int h, byte r, byte g)
    {
        var data = new byte[w * h * 2];
        for (int i = 0; i < w * h; i++)
        {
            data[2 * i] = r;
            data[2 * i + 1] = g;
        }
        return new ClutterMask(face, level, x0, y0, w, h, data);
    }

    /// <summary>Direction at the centre of mask texel (i, j).</summary>
    private static Vec3d TexelDir(ClutterMask m, double i, double j)
    {
        double n = 240.0 * Math.Pow(2, m.Level);
        return CubeMap.FaceUvToDirection(m.Face, (m.X0 + i + 0.5) / n, (m.Y0 + j + 0.5) / n);
    }

    private static float Keep(IReadOnlyList<ClutterRegion> regions, IReadOnlyList<ClutterMask> masks, Vec3d d, ClutterPolicy p) =>
        ClutterReplay.Keep(regions, masks, (float)d.X, (float)d.Y, (float)d.Z, p);

    private static ClutterRegion RegionOf(ClutterMask m, int priority = 100, string name = "a") =>
        new(m.Face, m.Level, m.X0, m.Y0, m.Width, m.Height, 1, priority, name);

    [Test]
    public static void MaskFileRoundTrips()
    {
        var rng = new Random(3);
        var data = new byte[37 * 21 * 2];
        rng.NextBytes(data);
        var mask = new ClutterMask(3, 14, 1717983, 999529, 37, 21, data);
        using var ms = new MemoryStream();
        ClutterMask.Write(ms, mask);
        ms.Position = 0;
        ClutterMask back = ClutterMask.Read(ms);
        Assert.Equal(3, back.Face);
        Assert.Equal(14, back.Level);
        Assert.Equal(1717983, back.X0);
        Assert.Equal(999529, back.Y0);
        Assert.Equal(37, back.Width);
        Assert.Equal(21, back.Height);
        Assert.True(back.Data.AsSpan().SequenceEqual(data));
    }

    [Test]
    public static void MaskFileRejectsBadInput()
    {
        Assert.Throws<InvalidDataException>(() => ClutterMask.Read(new MemoryStream("NOPE0000000000000000000000000000000000"u8.ToArray())));
        var mask = Uniform(3, 2, 0, 0, 4, 4, 1, 2);
        using var ms = new MemoryStream();
        ClutterMask.Write(ms, mask);
        byte[] bytes = ms.ToArray();
        // Claim a bigger image than the payload holds.
        bytes[24] = 8;
        Assert.Throws<InvalidDataException>(() => ClutterMask.Read(new MemoryStream(bytes)));
        // A rectangle that leaves the face (L2 has 960 texels per edge).
        Assert.Throws<InvalidDataException>(() => new ClutterMask(3, 2, 958, 0, 4, 4, new byte[32]));
    }

    [Test]
    public static void PolicyPacksAndUnpacks()
    {
        var p = new ClutterPolicy(0.2f, 0.6f, 0.4f, true);
        uint w = p.Pack();
        Assert.Equal(51u, w & 0xFF);
        Assert.Equal(153u, (w >> 8) & 0xFF);
        Assert.Equal(102u, (w >> 16) & 0xFF);
        Assert.True((w & ClutterPolicy.EnabledBit) != 0);
        ClutterPolicy back = ClutterPolicy.Unpack(w);
        Assert.Near(0.2, back.Lo, 0.5 / 255);
        Assert.Near(0.6, back.Hi, 0.5 / 255);
        Assert.Near(0.4, back.Cap, 0.5 / 255);
        Assert.Equal(0u, new ClutterPolicy(0.2f, 0.6f, 1f, false).Pack() & ClutterPolicy.EnabledBit);
        // hi never ends up <= lo after quantising
        ClutterPolicy tight = ClutterPolicy.Unpack(new ClutterPolicy(0.5f, 0.5f, 1f, true).Pack());
        Assert.True(tight.Hi > tight.Lo);
    }

    [Test]
    public static void DirectorySortsByPriorityAndTerminates()
    {
        var regions = ClutterDirectory.Order(
        [
            new ClutterRegion(3, 7, 10, 20, 30, 40, 5, 10, "gulf"),
            new ClutterRegion(3, 14, 1, 2, 3, 4, 6, 100, "noaa"),
            new ClutterRegion(3, 14, 5, 6, 7, 8, 7, 90, "naip"),
        ]);
        Assert.Equal("noaa", regions[0].Name);
        Assert.Equal("naip", regions[1].Name);
        Assert.Equal("gulf", regions[2].Name);
        float[] t = ClutterDirectory.Build(regions);
        Assert.Equal(ClutterDirectory.Width * ClutterDirectory.Height * 4, t.Length);
        Assert.Equal(3f, t[0]); Assert.Equal(14f, t[1]); Assert.Equal(1f, t[2]); Assert.Equal(2f, t[3]);
        Assert.Equal(3f, t[4]); Assert.Equal(4f, t[5]); Assert.Equal(6f, t[6]);
        Assert.Equal(7f, t[17]); Assert.Equal(10f, t[18]); Assert.Equal(5f, t[22]);
        Assert.Equal(-1f, t[24]);
        Assert.Equal(-1f, t[8 * 7]);
        // Integers up to 2^24 survive float32 exactly (L14 x0 at Starbase is ~1.7M).
        Assert.Equal(1717983f, (float)1717983);
    }

    [Test]
    public static void DirectoryPutsAWindowBeforeItsLayersMainMask()
    {
        // Same layer and priority: the finer window mask (L10) must be read before the regional L7 mask, whatever
        // order the files were found in, so the window decides inside its box and hands its feather on.
        var regions = ClutterDirectory.Order(
        [
            new ClutterRegion(3, 7, 10, 20, 30, 40, 5, 10, "gulf_landsat202507", 0.4f),
            new ClutterRegion(3, 10, 80, 160, 30, 40, 8, 10, "gulf_landsat202507", 1f),
            new ClutterRegion(3, 14, 1, 2, 3, 4, 6, 100, "starbase_noaa2022"),
        ]);
        Assert.Equal("starbase_noaa2022", regions[0].Name);
        Assert.Equal(10, regions[1].Level);
        Assert.Equal(7, regions[2].Level);
        float[] t = ClutterDirectory.Build(regions);
        Assert.Equal(1f, t[8 + 7]);     // window strength
        Assert.Equal(0.4f, t[16 + 7]);  // regional strength
    }

    [Test]
    public static void WindowHandsItsFeatherToTheRegionalMask()
    {
        // A strength-1 window over bare ground (R 0) with coverage 0.5, over a strength-0.4 regional mask fully covering
        // the same ground: keep = 0.5 * 0 + 0.5 * (1 - 0.4) = 0.3 for a policy that removes everything on bare ground.
        ClutterMask window = Uniform(3, 10, 1000, 2000, 8, 8, 0, 128);
        ClutterMask regional = Uniform(3, 7, 125, 250, 4, 4, 0, 255);
        var regions = ClutterDirectory.Order(
        [
            new ClutterRegion(3, 7, 125, 250, 4, 4, 1, 10, "landsat", 0.4f),
            new ClutterRegion(3, 10, 1000, 2000, 8, 8, 0, 10, "landsat", 1f),
        ]);
        ClutterMask[] masks = regions.Select(r => r.Level == 10 ? window : regional).ToArray();
        float keep = Keep(regions, masks, TexelDir(window, 4, 4), new ClutterPolicy(0.5f, 0.9f, 0.3f, true));
        Assert.Near(0.5 * 0.0 + (1 - 128 / 255.0) * 0.6 + 0.0, keep, 2e-3);
    }

    [Test]
    public static void SidecarStrengthsPerMaskAndLayer()
    {
        var warnings = new List<string>();
        ClutterSidecar s = ClutterSidecar.Parse(
            "{\"layer\": \"gulf\", \"strength\": 0.4, \"masks\": [{\"file\": \"clutter_L7.esmk\"}, "
            + "{\"file\": \"clutter_starbase_L10.esmk\", \"strength\": 1.0}, {\"file\": \"x.esmk\", \"strength\": 7}]}", warnings);
        Assert.Near(0.4, s.StrengthOf("clutter_L7.esmk"), 1e-6);
        Assert.Near(1.0, s.StrengthOf("CLUTTER_STARBASE_L10.esmk"), 1e-6);
        Assert.Near(0.4, s.StrengthOf("x.esmk"), 1e-6);         // out of range: the layer's value, with a warning
        Assert.Near(0.4, s.StrengthOf("unlisted.esmk"), 1e-6);
        Assert.Equal(1, warnings.Count);
        ClutterSidecar d = ClutterSidecar.Parse("{\"masks\": []}", warnings);
        Assert.Near(1.0, d.StrengthOf("clutter_L14.esmk"), 1e-6);
    }

    [Test]
    public static void KeepFollowsDensityCoverageAndCap()
    {
        var full = new ClutterPolicy(0.2f, 0.6f, 1f, true);
        ClutterMask bare = Uniform(3, 10, 100000, 60000, 16, 16, 0, 255);
        ClutterMask green = Uniform(3, 10, 100000, 60000, 16, 16, 255, 255);
        ClutterMask half = Uniform(3, 10, 100000, 60000, 16, 16, 0, 128);
        ClutterMask none = Uniform(3, 10, 100000, 60000, 16, 16, 0, 0);
        Vec3d d = TexelDir(bare, 8, 8);
        Assert.Near(0, Keep([RegionOf(bare)], [bare], d, full), 1e-5, "bare ground under full coverage");
        Assert.Near(1, Keep([RegionOf(green)], [green], d, full), 1e-5, "full vegetation");
        Assert.Near(0.3, Keep([RegionOf(green)], [green], d, full with { Cap = 0.3f }), 1e-5, "cap");
        Assert.Near(1 - 128 / 255.0, Keep([RegionOf(half)], [half], d, full), 1e-5, "half coverage keeps half the stock");
        Assert.Near(1, Keep([RegionOf(none)], [none], d, full), 1e-6, "no coverage is stock");
        // Outside the rectangle and on another face: stock.
        Assert.Near(1, Keep([RegionOf(bare)], [bare], TexelDir(bare, 40, 8), full), 1e-6, "outside the mask");
        Vec3d other = CubeMap.FaceUvToDirection(2, 0.5, 0.5);
        Assert.Near(1, Keep([RegionOf(bare)], [bare], other, full), 1e-6, "other face");
    }

    [Test]
    public static void LayerStrengthScalesTheThinning()
    {
        var tree = new ClutterPolicy(0.55f, 0.95f, 0.30f, true);
        ClutterMask bare = Uniform(3, 10, 100000, 60000, 16, 16, 0, 255);
        ClutterMask green = Uniform(3, 10, 100000, 60000, 16, 16, 255, 255);
        Vec3d d = TexelDir(bare, 8, 8);
        ClutterRegion Weak(ClutterMask m, float st) => RegionOf(m) with { Strength = st };
        Assert.Near(0, Keep([Weak(bare, 1f)], [bare], d, tree), 1e-5, "strength 1 = the policy in full");
        Assert.Near(0.6, Keep([Weak(bare, 0.4f)], [bare], d, tree), 1e-5, "strength 0.4 on bare ground keeps 60 %");
        Assert.Near(1 - 0.4 * 0.7, Keep([Weak(green, 0.4f)], [green], d, tree), 1e-5, "strength 0.4 under the cap");
        Assert.Near(1, Keep([Weak(bare, 0f)], [bare], d, tree), 1e-6, "strength 0 is stock");
        Assert.Near(0, Keep([Weak(bare, 7f)], [bare], d, tree), 1e-5, "strength clamps to 1");
        Assert.Near(0, Keep([Weak(bare, float.NaN)], [bare], d, tree), 1e-5, "NaN strength reads as 1");
        // The directory carries the strength in texel 2r+1 .w.
        float[] t = ClutterDirectory.Build([Weak(bare, 0.4f)]);
        Assert.Near(0.4, t[7], 1e-7, "directory .w");
        Assert.Equal(1f, ClutterDirectory.Build([RegionOf(bare)])[7]);
    }

    [Test]
    public static void KeepCompositesRegionsInPriorityOrder()
    {
        var p = new ClutterPolicy(0.2f, 0.6f, 1f, true);
        // High-priority aerial: bare, 60 % coverage; under it a fully covering green regional layer.
        ClutterMask aerial = Uniform(3, 12, 400000, 240000, 8, 8, 0, 153);
        ClutterMask regional = Uniform(3, 10, 100000, 60000, 4, 4, 255, 255);
        Vec3d d = TexelDir(aerial, 4, 4);
        float k = Keep([RegionOf(aerial, 100, "aerial"), RegionOf(regional, 10, "regional")], [aerial, regional], d, p);
        Assert.Near(0.6 * 0 + 0.4 * 1, k, 1e-4, "aerial share 0, the rest from the regional layer");
    }

    [Test]
    public static void KeepBilinearIsPremultiplied()
    {
        // Two texels: dense vegetation with coverage, and nothing (coverage 0). Halfway between them the density must
        // stay that of the covered texel (premultiplied), with half the coverage.
        var data = new byte[] { 255, 255, 0, 0 };
        var m = new ClutterMask(3, 12, 400000, 240000, 2, 1, data);
        var p = new ClutterPolicy(0.2f, 0.6f, 1f, true);
        float k = Keep([RegionOf(m)], [m], TexelDir(m, 0.5, 0), p);
        Assert.Near(1.0, k, 1e-3, "0.5 coverage x density 1 + 0.5 left");
        var bare = new ClutterMask(3, 12, 400000, 240000, 2, 1, [0, 255, 0, 0]);
        float kb = Keep([RegionOf(bare)], [bare], TexelDir(bare, 0.5, 0), p);
        Assert.Near(0.5, kb, 1e-3, "0.5 coverage x density 0 + 0.5 left");
    }

    [Test]
    public static void PolicyCarriesTheVegetationCap()
    {
        var p = new ClutterPolicy(0.62f, 0.95f, 0.3f, true);
        Assert.Equal(p.Pack(), (p with { VegetationCap = 1f }).Pack(), "the default vegetation cap packs as before");
        Assert.Equal(0u, p.Pack() >> 25, "bits 25..31 are zero for the default");
        uint w = (p with { VegetationCap = 0.5f }).Pack();
        Assert.Equal(p.Pack() & 0x1FFFFFFu, w & 0x1FFFFFFu, "the stock bits are unchanged");
        Assert.Near(0.5, ClutterPolicy.Unpack(w).VegetationCap, 0.51 / 63);
        ClutterPolicy skip = ClutterPolicy.Unpack((p with { VegetationCap = -1f }).Pack());
        Assert.True(skip.SkipsVegetation);
        Assert.True(ClutterPolicy.Unpack((p with { VegetationCap = float.NaN }).Pack()).SkipsVegetation, "NaN skips");
        Assert.Near(0, ClutterPolicy.Unpack((p with { VegetationCap = 0f }).Pack()).VegetationCap, 1e-6);
        Assert.True((ClutterPolicy.Unpack((p with { VegetationCap = 0f }).Pack()).Pack() >> 26) == 63u, "cap 0 = 63 steps");
    }

    [Test]
    public static void VegetationRegionUsesItsOwnCapRampAndSkip()
    {
        // A vegetation region (the canopy window) over a regional mask: trees keep the vegetation cap under canopy,
        // grass (skip) passes it by and reads the regional mask below.
        var tree = new ClutterPolicy(0.62f, 0.95f, 0.3f, true, 1f);
        var grass = new ClutterPolicy(0.15f, 0.45f, 1f, true, -1f);
        ClutterMask forest = Uniform(3, 12, 400000, 240000, 8, 8, 255, 255);
        ClutterMask scrub = Uniform(3, 12, 400000, 240000, 8, 8, 77, 255); // density 0.3: low canopy only
        ClutterMask bare = Uniform(3, 12, 400000, 240000, 8, 8, 0, 255);
        ClutterMask regional = Uniform(3, 10, 100000, 60000, 4, 4, 0, 255);
        ClutterRegion Veg(ClutterMask m) => RegionOf(m, 50, "veg") with { Vegetation = true };
        Vec3d d = TexelDir(forest, 4, 4);
        Assert.Near(1, Keep([Veg(forest)], [forest], d, tree), 1e-5, "full canopy keeps every tree (vegetation cap 1, not 0.3)");
        Assert.Near(0, Keep([Veg(bare)], [bare], d, tree), 1e-5, "no canopy: no trees");
        double t = (77 / 255.0 - 0.15) / 0.35, ramp = t * t * (3 - 2 * t);
        Assert.Near(ramp, Keep([Veg(scrub)], [scrub], d, tree), 1e-4, "low canopy: the fixed ramp, not the ecotype's lo/hi");
        Assert.Near(0.5 * ramp, Keep([Veg(scrub)], [scrub], d, tree with { VegetationCap = 0.5f }), 1e-4, "vegetation cap");
        Assert.Near(1, Keep([Veg(bare)], [bare], d, grass), 1e-6, "grass skips the canopy map: stock");
        Assert.Near(0, Keep([Veg(bare), RegionOf(regional, 10, "regional")], [bare, regional], d, grass), 1e-5,
            "grass passes the canopy map by and reads the regional mask under it");
        Assert.Near(1, Keep([RegionOf(forest, 90, "site"), Veg(bare)], [forest, bare], d, tree with { Cap = 1f }), 1e-5,
            "a site mask above the canopy map wins");
        // The directory flags it: strength + 2.
        float[] dir = ClutterDirectory.Build([Veg(bare) with { Strength = 0.75f }]);
        Assert.Near(2.75, dir[7], 1e-6, "directory .w = strength + 2");
    }

    [Test]
    public static void AFillingPolicyPacksAndIsNeverAThinningOne()
    {
        foreach (var fill in new[] { ClutterFill.Forest, ClutterFill.Scrub })
            Assert.Equal(ClutterPolicy.Filling(fill), ClutterPolicy.Unpack(ClutterPolicy.Filling(fill).Pack()));
        for (float lo = 0; lo <= 1; lo += 0.125f)
            for (float hi = 0; hi <= 1; hi += 0.125f)
                Assert.Equal(ClutterFill.None, ClutterPolicy.Unpack(new ClutterPolicy(lo, hi, 0.5f, true).Pack()).Fill);
    }

    [Test]
    public static void TreesFillForestAndShrubsFillScrub()
    {
        static float Trees(float d) => ClutterReplay.FillRamp(ClutterFill.Forest, d);
        static float Shrubs(float d) => ClutterReplay.FillRamp(ClutterFill.Scrub, d);
        Assert.Equal(0f, Trees(0.3f));
        Assert.Equal(1f, Trees(0.9f));
        Assert.Equal(0f, Shrubs(0f));
        Assert.Equal(1f, Shrubs(0.55f));
        Assert.True(Shrubs(1f) is > 0.2f and < 0.4f, "some undergrowth in closed forest");
    }

    [Test]
    public static void FillingPlantsStandOnlyUnderTheCanopyMap()
    {
        ClutterMask canopy = Uniform(3, 12, 400000, 240000, 8, 8, 230, 255), half = Uniform(3, 12, 400000, 240000, 8, 8, 230, 128);
        ClutterRegion photo = RegionOf(canopy, 100, "photo"), veg = RegionOf(canopy, 50, "veg") with { Vegetation = true };
        Vec3d d = TexelDir(canopy, 4, 4);
        ClutterPolicy forest = ClutterPolicy.Filling(ClutterFill.Forest);
        Assert.Near(1, Keep([veg], [canopy], d, forest), 1e-5);
        Assert.Near(0, Keep([photo], [canopy], d, forest), 1e-6, "a photo mask plants nothing");
        Assert.Near(0, Keep([photo, veg], [canopy, canopy], d, forest), 1e-6, "and, without biome plants, wins where it lies over the canopy map");
        Assert.Near(0, Keep([], [], d, forest), 1e-6, "no mask, no plants");
        Assert.Near(32 / 63.0, Keep([veg], [half], d, forest), 1e-4, "half covered");
    }

    [Test]
    public static void HashIsUniformAndDecorrelated()
    {
        var bins = new int[16];
        int n = 0, below = 0;
        for (uint x = 0; x < 256; x++)
        {
            for (uint y = 0; y < 256; y++)
            {
                // GroundClutterCommon.glsl GetInstanceHashCoord: cell seed from the cell position, mixed with the sub-cell.
                uint cellX = 5000 + x / 16, cellY = 7000 + y / 16, sx = x % 16, sy = y % 16;
                uint seed = unchecked(cellX * 0x1f123bb5u ^ cellY * 0x5bd1e995u);
                uint hx = unchecked((sx * 17u + sy * 131u) ^ seed), hy = unchecked((sx * 269u + sy * 23u) ^ (seed * 0x9e3779b9u));
                float h = ClutterReplay.Hash01(hx, hy);
                Assert.True(h >= 0f && h < 1f);
                bins[(int)(h * 16)]++;
                n++;
                if (h < 0.3f) below++;
            }
        }
        // Chi-square over 16 bins (15 degrees of freedom; 99.9 % quantile ~37.7). The game's own hash coordinates are
        // structured, so allow some headroom over a perfect source.
        double e = n / 16.0, chi = bins.Sum(b => (b - e) * (b - e) / e);
        Assert.AtMost(45, chi, "chi-square of 16 bins");
        Assert.Near(0.3, below / (double)n, 0.01, "keep 0.3 keeps ~30 %");
    }
}

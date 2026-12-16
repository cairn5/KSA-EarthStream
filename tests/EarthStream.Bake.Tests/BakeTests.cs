using EarthStream.Bake.Baking;
using EarthStream.Core;

namespace EarthStream.Bake.Tests;

/// <summary>Unit tests of the page bake (section 10.4): colour, filter choice, levels, footprints, source naming, catalogue.</summary>
public static class BakeTests
{
    // Numbers from tools/baker/esbaker (colour.py, pages.py, resample.py, twin.py) on 14 Dec.

    [Test]
    public static void BakeToneMatchesColourPy()
    {
        float[] r = [0.0f, 0.005f, 0.05f, 0.12f, 0.3f, 0.6f];
        double[][] want =
        [
            [0.0, 0.0, 0.15088051557540894, 0.3826654255390167, 0.9167089462280273, 0.9999808073043823],
            [0.0, 0.0, 0.14392589032649994, 0.37625977396965027, 0.9127339720726013, 0.9999797344207764],
            [0.0, 0.0, 0.11579493433237076, 0.35054031014442444, 0.8954676389694214, 0.9999746084213257],
        ];
        var tone = ReflectanceTone.GulfLandsat202507;
        for (int ch = 0; ch < 3; ch++)
            for (int i = 0; i < r.Length; i++)
                Assert.Near(want[ch][i], tone.Apply(r[i], ch), 2e-7, $"tone ch {ch} r {r[i]}");
    }

    [Test]
    public static void BakeSrgbMatchesColourPy()
    {
        float[] c = [0.0f, 0.002f, 0.1f, 0.5f, 1.0f, 1.5f];
        double[] want = [0.0, 0.025840001180768013, 0.3491901755332947, 0.7353569269180298, 0.9999999403953552, 0.9999999403953552];
        for (int i = 0; i < c.Length; i++) Assert.Near(want[i], ColourMath.LinearToSrgb(c[i]), 1.2e-7, $"srgb {c[i]}");
        Assert.Near(0.0030352699104696512, ColourMath.Srgb8ToLinear[10], 1e-9);
        Assert.Near(0.2158605307340622, ColourMath.Srgb8ToLinear[128], 1e-8);
        Assert.Equal(1.0f, ColourMath.Srgb8ToLinear[255]);
        Assert.Equal((byte)128, ColourMath.Quantise8(128.5f / 255f), "rint rounds half to even");
        Assert.Equal((byte)255, ColourMath.Quantise8(2f));
    }

    [Test]
    public static void BakeChooseFilterMatchesResamplePy()
    {
        (double Fp, int Sub, int Mip, FilterKernel K)[] cases =
        [
            (0.5, 1, 0, FilterKernel.CatmullRom), (1.0, 1, 0, FilterKernel.CatmullRom), (1.0001, 2, 0, FilterKernel.Bilinear),
            (1.38, 2, 0, FilterKernel.Bilinear), (2.94, 3, 0, FilterKernel.Bilinear), (5.5, 4, 1, FilterKernel.Bilinear),
            (6.19, 4, 1, FilterKernel.Bilinear), (40.0, 4, 4, FilterKernel.Bilinear),
        ];
        foreach (var c in cases)
            Assert.Equal((c.Sub, c.Mip, c.K), Resampler.ChooseFilter(c.Fp, 4), $"footprint {c.Fp}");
    }

    [Test]
    public static void BakeLevelForMipUsesNominalDecimation()
    {
        // The 120 m mosaic's overviews are floor-sized (5021 -> 2510, a factor of 2.0004); GDAL's are ceil-sized.
        int[] mosaic = [5021, 2510, 1255, 627, 313, 156];
        Assert.Equal(0, Resampler.LevelForMip(5021, mosaic, 0));
        Assert.Equal(1, Resampler.LevelForMip(5021, mosaic, 1));
        Assert.Equal(5, Resampler.LevelForMip(5021, mosaic, 9));
        int[] noaa = [12000, 6000, 3000, 1500, 750, 375, 188];
        Assert.Equal(6, Resampler.LevelForMip(12000, noaa, 6));
        Assert.Equal(3, Resampler.LevelForMip(12000, noaa, 3));
        int[] gaps = [1000, 250];   // no /2 overview: mip 1 must stay on level 0
        Assert.Equal(0, Resampler.LevelForMip(1000, gaps, 1));
        Assert.Equal(1, Resampler.LevelForMip(1000, gaps, 2));
    }

    [Test]
    public static void BakeFootprintMatchesPagesPy()
    {
        (string Key, double[] B)[] cases =
        [
            ("3,12,1790,1041", [25.98064120736895, 26.008554709274154, -97.18248864290342, -97.1501737885057]),
            ("4,8,250,115", [45.960111503102304, 46.25916319537741, 5.528112969420105, 6.1266764751475495]),
            ("2,9,100,7", [-39.7755714672573, -39.58537238030439, 121.17941619618959, 121.37124460941176]),
        ];
        foreach (var (k, b) in cases)
        {
            var key = Key(k);
            var got = PageFootprint.LatLonBounds(key);
            Assert.Near(b[0], got.LatMin, 1e-11, $"{key} latMin");
            Assert.Near(b[1], got.LatMax, 1e-11, $"{key} latMax");
            Assert.Near(b[2], got.LonMin, 1e-11, $"{key} lonMin");
            Assert.Near(b[3], got.LonMax, 1e-11, $"{key} lonMax");
        }
        // A page holding the north pole spans every longitude.
        int f = CubeMap.DirectionToFaceUv(new Vec3d(0, 0, 1), out double u, out double v);
        var pole = PageFootprint.LatLonBounds(PageKey.FromFaceUv(f, u, v, 6));
        Assert.Equal(90.0, pole.LatMax);
        Assert.Equal(-180.0, pole.LonMin);
    }

    [Test]
    public static void BakeWorldCoverTileNames()
    {
        Assert.Equal("https://esa-worldcover-s2.s3.eu-central-1.amazonaws.com/rgbnir/2021/N30/ESA_WorldCover_10m_2021_v200_N30E000_S2RGBNIR.tif",
            WorldCoverSource.TileUrl(30, 0));
        Assert.Equal("https://esa-worldcover-s2.s3.eu-central-1.amazonaws.com/rgbnir/2021/S01/ESA_WorldCover_10m_2021_v200_S01W180_S2RGBNIR.tif",
            WorldCoverSource.TileUrl(-1, 180));
        var src = new WorldCoverSource();
        var names = src.RastersFor(Key("3,12,1790,1041")).Select(r => r.Name).ToList();
        Assert.Equal(2, names.Count);
        Assert.True(names[0].EndsWith("N25/ESA_WorldCover_10m_2021_v200_N25W098_S2RGBNIR.tif"));
        Assert.True(names[1].EndsWith("N26/ESA_WorldCover_10m_2021_v200_N26W098_S2RGBNIR.tif"));
        // Across the antimeridian (twin.worldcover_urls agrees: S01E179 and S01W180).
        var am = src.RastersFor(Key("1,10,507,512")).Select(r => r.Name[^30..]).ToList();
        Assert.Equal("v200_S01E179_S2RGBNIR.tif", am[0][^25..]);
        Assert.Equal("v200_S01W180_S2RGBNIR.tif", am[1][^25..]);
        Assert.Equal(0, src.RastersFor(Key("3,8,111,65")).Count, "WorldCover does not bake L8");
    }

    [Test]
    public static void BakeMosaicCells()
    {
        string Cells(string key) => string.Join(" ", new Sentinel2MosaicSource().RastersFor(Key(key)).Select(r => r.Name[Sentinel2MosaicSource.UrlRoot.Length..]));
        Assert.Equal("2020/7/12/31T 2020/7/12/32T", Cells("4,8,250,115"));
        Assert.Equal("2020/1/11/34H", Cells("0,7,109,42"));                 // Cape Town: southern period
        Assert.Equal("2020/7/12/31V 2020/7/12/32V", Cells("4,6,50,30"));    // Norway exception
        var r = new Sentinel2MosaicSource().RastersFor(Key("3,8,111,65")).Single();
        Assert.Equal("https://sentinel-s2-l2a-mosaic-120.s3.amazonaws.com/2020/7/12/14R/B04.tif", r.Files[0]);
        Assert.Equal("https://sentinel-s2-l2a-mosaic-120.s3.amazonaws.com/2020/7/12/14R/B02.tif", r.Files[2]);
    }

    [Test]
    public static void BakeCatalogueLevels()
    {
        var cat = SourceCatalogue.Default;
        Assert.Equal(null, cat.ForLevel(4));
        for (int l = 5; l <= 8; l++) Assert.Equal("s2mosaic120", cat.ForLevel(l)?.Info.Name);
        for (int l = 9; l <= 12; l++) Assert.Equal("worldcover2021", cat.ForLevel(l)?.Info.Name);
        Assert.Equal(null, cat.ForLevel(13));
        // Priority decides an overlap.
        var hi = new SingleCogSource(new SourceInfo("hi", 10, 11, 99, "", ""), new RasterRequest("x", ["x"], [0, 1, 2], SampleEncoding.Srgb8));
        var cat2 = new SourceCatalogue([.. cat.Sources, hi]);
        Assert.Equal("hi", cat2.ForLevel(10)?.Info.Name);
        Assert.Equal("worldcover2021", cat2.ForLevel(12)?.Info.Name);
    }

    [Test]
    public static void BakeMissingTilesAreNoData()
    {
        // An L12 page over the open Gulf: its tile (N25W097) does not exist, so the page is empty, not an error.
        using var baker = new PageBaker(url => throw new SourceUnavailableException(url, true, "404"));
        var res = baker.BakeAsync(PageKey.FromDirection(CubeMap.LatLonToDirection(25.5, -96.5), 12), new WorldCoverSource()).GetAwaiter().GetResult();
        Assert.False(res.HasData);
        Assert.True(res.Rasters.Count > 0 && res.Rasters.All(r => r.Missing));
    }

    [Test]
    public static void BakeTransientFailureThrows()
    {
        using var baker = new PageBaker(url => throw new SourceUnavailableException(url, false, "timeout"));
        Assert.Throws<SourceUnavailableException>(() =>
            baker.BakeAsync(new PageKey(3, 12, 1790, 1041), new WorldCoverSource()).GetAwaiter().GetResult());
    }

    [Test]
    public static void BakeFillTransparentBleedsAndFallsBack()
    {
        // 5 x 1: one valid texel at x = 0; the rest fill from it within 4 rounds.
        float[] rgb = [0.5f, 0.25f, 1f, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9];
        PageBaker.FillTransparent(rgb, [true, false, false, false, false], 5, 1);
        for (int i = 0; i < 5; i++) Assert.Equal((0.5f, 0.25f, 1f), (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]), $"texel {i}");
        // Beyond the round limit: the mean valid colour.
        float[] rgb2 = [0.2f, 0.4f, 0.6f, 9, 9, 9, 9, 9, 9];
        PageBaker.FillTransparent(rgb2, [true, false, false], 3, 1, iterations: 1);
        Assert.Equal((0.2f, 0.4f, 0.6f), (rgb2[6], rgb2[7], rgb2[8]));
    }

    internal static PageKey Key(string s)
    {
        var p = s.Split(',').Select(int.Parse).ToArray();
        return new PageKey(p[0], p[1], p[2], p[3]);
    }
}

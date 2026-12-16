using System.Security.Cryptography;
using System.Text.Json;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Tiff;
using EarthStream.Core;
using static EarthStream.Bake.Tests.LayerLiveTests;

namespace EarthStream.Bake.Tests;

/// <summary>
/// The gap aerials (docs/reviews/step2-gap-aerials.md): the WebP lossless decoder against libwebp (Pillow and GDAL),
/// NZTM2000 and the NZGD2000 deformation against PROJ, the generated catalogue at the launch sites, and LINZ (Mahia)
/// and NOAA ERI (LC-39A) pages against references sampled in Python. Fixtures: Fixtures/aerials (make_aerial_fixtures.py).
/// </summary>
public static class GapAerialTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "aerials");

    private static JsonElement Json(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, name)));
        return doc.RootElement.Clone();
    }

    private static string Sha(ReadOnlySpan<byte> b) => Convert.ToHexStringLower(SHA256.HashData(b));

    // ---- WebP -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Every Pillow-made WebP decodes to libwebp's RGBA byte for byte: lossless (transforms, palettes of 2/4/13/200
    /// colours, colour cache, odd sizes) and lossy (qualities 5-100, encoder methods 0-6, odd sizes, noise, ALPH alpha
    /// with and without alpha quantisation).
    /// </summary>
    [Test]
    public static void WebPDecodesLikeLibwebp()
    {
        int n = 0;
        foreach (var f in Json("webp.json").EnumerateObject())
        {
            int w = f.Value.GetProperty("width").GetInt32(), h = f.Value.GetProperty("height").GetInt32();
            var data = File.ReadAllBytes(Path.Combine(Dir, "webp", f.Name + ".webp"));
            var rgba = new byte[w * h * 4];
            int produced = WebP.Decode(data, rgba, w, h, 4);
            Assert.Equal(rgba.Length, produced, $"{f.Name} bytes");
            Assert.Equal(f.Value.GetProperty("sha256").GetString(), Sha(rgba), $"{f.Name} pixels");
            n++;
        }
        Console.WriteLine($"      {n} WebP images decode byte-exact");
        Assert.True(n >= 29);
    }

    [Test]
    public static void WebPRefusesGarbageAndAnimation()
    {
        var buf = new byte[16];
        Assert.Throws<InvalidDataException>(() => WebP.Decode(new byte[30], buf, 2, 2, 4));
        // A RIFF WEBP whose "VP8 " chunk has no start code, then one that claims to be an inter frame.
        var lossy = new byte[40];
        "RIFF"u8.CopyTo(lossy); BitConverter.GetBytes(32).CopyTo(lossy, 4); "WEBPVP8 "u8.CopyTo(lossy.AsSpan(8)); BitConverter.GetBytes(20).CopyTo(lossy, 16);
        Assert.Throws<InvalidDataException>(() => WebP.Decode(lossy, buf, 2, 2, 4));
        lossy[20] = 1;
        Assert.Throws<InvalidDataException>(() => WebP.Decode(lossy, buf, 2, 2, 4));
        var anim = (byte[])lossy.Clone();
        "ANIM"u8.CopyTo(anim.AsSpan(12));
        Assert.Throws<NotSupportedException>(() => WebP.Decode(anim, buf, 2, 2, 4));
        // A truncated lossless image.
        var data = File.ReadAllBytes(Path.Combine(Dir, "webp", "photo_m6.webp"));
        Assert.Throws<InvalidDataException>(() => WebP.Decode(data.AsSpan(0, data.Length / 3).ToArray(), new byte[300 * 250 * 4], 300, 250, 4));
    }

    /// <summary>GDAL COGs with WebP tiles (RGBA and RGB, 256 px blocks; lossless full resolution, lossy overviews as LINZ's are) read byte-exact at every level.</summary>
    [Test]
    public static void WebPCogLevelsAreByteExact()
    {
        foreach (var f in Json("tiffs.json").EnumerateObject())
        {
            using var src = new LocalFileRangeSource(Path.Combine(Dir, f.Name));
            var cog = CogFile.OpenAsync(src).GetAwaiter().GetResult();
            var levels = f.Value.GetProperty("levels");
            Assert.Equal(levels.GetArrayLength(), cog.Levels.Count, $"{f.Name} levels");
            Assert.Equal(TiffCompression.WebP, cog.FullResolution.Compression);
            for (int l = 0; l < cog.Levels.Count; l++)
            {
                var lv = cog.Levels[l];
                var buf = cog.ReadWindowAsync(l, 0, 0, lv.Width, lv.Height).GetAwaiter().GetResult();
                Assert.Equal(levels[l].GetProperty("sha256").GetString(), Sha(buf.Data), $"{f.Name} L{l} ({lv})");
            }
        }
    }

    // ---- NZ geodesy ----------------------------------------------------------------------------------------------

    /// <summary>NZTM2000 (EPSG:2193) forward and inverse against pyproj at 300 points over New Zealand.</summary>
    [Test]
    public static void NztmMatchesPyproj()
    {
        var crs = Crs.FromEpsg(2193);
        double worst = 0, worstBack = 0;
        foreach (var p in Json("nz_geo.json").GetProperty("nztm").EnumerateArray())
        {
            double lat = p.GetProperty("lat").GetDouble(), lon = p.GetProperty("lon").GetDouble();
            var (x, y) = crs.Forward(lat, lon);
            worst = Math.Max(worst, Math.Max(Math.Abs(x - p.GetProperty("x").GetDouble()), Math.Abs(y - p.GetProperty("y").GetDouble())));
            var (la, lo) = crs.Inverse(p.GetProperty("x").GetDouble(), p.GetProperty("y").GetDouble());
            worstBack = Math.Max(worstBack, Math.Max(Math.Abs(la - lat), Math.Abs(lo - lon)) * 111_000);
        }
        Console.WriteLine($"      NZTM forward worst {worst * 1000:F4} mm, inverse worst {worstBack * 1000:F4} mm");
        Assert.AtMost(1e-3, worst);
        Assert.AtMost(1e-3, worstBack);
    }

    /// <summary>
    /// The tabulated ITRF2014 to NZGD2000 shift against PROJ's deformation model (nz_linz_nzgd2000-20180701) at 61 points
    /// and four epochs from 2018 to 2031, through <see cref="Georef"/>; and the round trip.
    /// </summary>
    [Test]
    public static void NzgdShiftMatchesProj()
    {
        double worst = 0, mahia = 0, worstTrip = 0;
        foreach (var p in Json("nz_geo.json").GetProperty("deformation").EnumerateArray())
        {
            double lat = p.GetProperty("lat").GetDouble(), lon = p.GetProperty("lon").GetDouble(), epoch = p.GetProperty("epoch").GetDouble();
            var g = new Georef(2193, DatumShift.Itrf2014ToNzgd2000, epoch);
            var (la, lo) = g.ShiftForward(lat, lon);
            double dn = (la - p.GetProperty("lat2").GetDouble()) * 111_000, de = (lo - p.GetProperty("lon2").GetDouble()) * 111_000 * Math.Cos(lat * Math.PI / 180);
            double err = Math.Sqrt(dn * dn + de * de);
            worst = Math.Max(worst, err);
            if (Math.Abs(lat + 39.2615) < 1e-9 && epoch == 2026.0)
                mahia = Math.Sqrt(Math.Pow((p.GetProperty("lat2").GetDouble() - lat) * 111_000, 2) + Math.Pow((p.GetProperty("lon2").GetDouble() - lon) * 111_000 * Math.Cos(lat * Math.PI / 180), 2));
            var (bla, blo) = g.FromSource(g.ToSource(lat, lon).X, g.ToSource(lat, lon).Y);
            worstTrip = Math.Max(worstTrip, Math.Max(Math.Abs(bla - lat), Math.Abs(blo - lon)) * 111_000);
        }
        Console.WriteLine($"      worst |table - PROJ| {worst * 1000:F1} mm; Mahia shift at 2026.0 {mahia:F3} m; round trip {worstTrip * 1000:F4} mm");
        Assert.True(mahia > 0.4, "the Mahia shift is the ~0.49 m PROJ gives");
        Assert.AtMost(0.03, worst, "table differs from PROJ by more than 3 cm");
        Assert.AtMost(1e-3, worstTrip);
    }

    // ---- catalogue -----------------------------------------------------------------------------------------------

    private static readonly (string Site, double Lat, double Lon, string Project, string File)[] Sites =
    [
        ("LC-39A", 28.6083, -80.6041, "EriMilton20241013d", "20241013dC0803645w283645n.tif"),
        ("SLC-40", 28.5621, -80.5772, "EriMilton20241013d", "20241013dC0803515w283345n.tif"),
        ("SLC-4E", 34.6321, -120.6106, "EriCalifornia20230127a", "20230127aC1203645w343815n.tif"),
        ("Mahia LC-1", -39.2615, 177.8649, "LinzHawkesBay2025", "BJ42_5000_0510.tiff"),
        ("OLM-A", OlmLat, OlmLon, "Noaa14632", "2022_684000e_2877000n_orthomosaic.tif"),
    ];

    /// <summary>The default catalogue finds the expected tile under an L16 page at each launch site, and Starbase's is unchanged.</summary>
    [Test]
    public static void CatalogueCoversTheLaunchSites()
    {
        var cat = AerialCatalogue.CreateDefault();
        var layer = new AerialLayer(cat);
        foreach (var (site, lat, lon, project, file) in Sites)
        {
            var key = PageAt(16, lat, lon);
            Assert.True(layer.MayCover(key), $"{site}: layer covers");
            var src = (AerialProject)cat.Sources.Single(s => s.Name == project);
            var files = src.Files(PageFootprint.LatLonBounds(key));
            Console.WriteLine($"      {site}: {project} {files.Count} file(s) on {key}: {string.Join(", ", files.Select(f => f.Url[(f.Url.LastIndexOf('/') + 1)..]))}");
            Assert.True(files.Any(f => f.Url == src.Root + file), $"{site}: {file} not found");
            Assert.True(files.All(f => f.Box.LatMin <= lat + 0.01 && f.Box.LatMax >= lat - 0.01), $"{site}: file boxes near the site");
        }
        // Finest first, newer first between equals; NAIP last.
        var names = cat.Sources.Where(s => s.Kind != "tiles").Select(s => s.Name).ToList();
        Assert.Equal("LinzHawkesBay2025", names[0]);
        Assert.True(names.IndexOf("EriMilton20241013d") < names.IndexOf("EriIan20221001c"), "Milton (2024) above Ian (2022)");
        Assert.Equal("naip", names[^1]);
        // The ERI file carries no datum shift and an alpha band; LINZ the NZGD2000 shift; NOAA the NAD83 one.
        var eri = ((AerialProject)cat.Sources.Single(s => s.Name == "EriMilton20241013d")).Files(PageFootprint.LatLonBounds(PageAt(16, 28.6083, -80.6041)))[0];
        Assert.Equal(DatumShift.None, eri.Shift);
        Assert.Equal(3, eri.Bands.Alpha);
        Assert.Equal(DatumShift.Itrf2014ToNzgd2000, AerialCatalogueData.LinzHawkesBay2025.Shift);
        Assert.Equal(DatumShift.Itrf2014ToNad83_2011, AerialCatalogueData.Noaa14632.Shift);
        Assert.Equal(691, AerialCatalogueData.Noaa14632.TileCount);
    }

    [Test]
    public static void AerialProjectParsesTilesAndNames()
    {
        var p = new AerialProject("T", "test", "https://x/", "a_{x}e_{y}n{s}.tif", 6343, DatumShift.None, 2020, new DateTime(2020, 1, 1), 1, 3000, 3000, AerialBands.Rgbn, "t",
            "684000,2877000;687000,2877000,_b");
        Assert.Equal(2, p.TileCount);
        Assert.Equal("https://x/a_684000e_2877000n.tif", p.TileUrl(684000, 2877000));
        Assert.Equal("https://x/a_687000e_2877000n_b.tif", p.TileUrl(687000, 2877000, "_b"));
        var (la, lo) = new Georef(6343).FromSource(685500, 2875500);
        var files = p.Files(new LatLonBox(la - 1e-4, la + 1e-4, lo - 1e-4, lo + 1e-4));
        Assert.Equal(1, files.Count);
        Assert.Equal("https://x/a_684000e_2877000n.tif", files[0].Url);
        Assert.Throws<ArgumentException>(() => new AerialProject("E", "t", "r/", "{s}", 4326, DatumShift.None, 0, default, 1, 1, 1, AerialBands.Rgbn, "", ""));
    }

    // ---- pages against references --------------------------------------------------------------------------------

    private static (PageKey Key, AerialLayer Layer, LayerTestContext Ctx, byte[] Ref, IAerialSource Src) Case(string name, AerialProject project)
    {
        var p = Json("pages.json").GetProperty(name);
        var key = new PageKey(p.GetProperty("face").GetInt32(), p.GetProperty("level").GetInt32(), p.GetProperty("x").GetInt32(), p.GetProperty("y").GetInt32());
        string suffix = p.GetProperty("url_suffix").GetString()!, crop = Path.Combine(Dir, p.GetProperty("crop").GetString()!);
        var ctx = new LayerTestContext(url => url.EndsWith(suffix, StringComparison.Ordinal) ? new LocalFileRangeSource(crop) : throw new SourceUnavailableException(url, true, "HTTP 404 (test)"));
        var layer = new AerialLayer(new AerialCatalogue([project], []));
        return (key, layer, ctx, File.ReadAllBytes(Path.Combine(Dir, p.GetProperty("ref").GetString()!)), project);
    }

    /// <summary>
    /// Sub-texel shift of our raw page against the reference, by normalised cross-correlation of luminance over shifts of
    /// up to 3 texels, where both are opaque; and the peak correlation.
    /// </summary>
    private static (double Dx, double Dy, double R) Align(AerialLayer.RawPage raw, byte[] refPage)
    {
        const int P = PageLayout.PageSize, R = 3;
        var lin = ColourMath.Srgb8ToLinear;
        var scores = new double[2 * R + 1, 2 * R + 1];
        double best = -2; int bx = 0, by = 0;
        for (int dy = -R; dy <= R; dy++)
            for (int dx = -R; dx <= R; dx++)
            {
                double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0; int n = 0;
                for (int y = R; y < P - R; y++)
                    for (int x = R; x < P - R; x++)
                    {
                        int t = y * P + x, u = (y + dy) * P + x + dx;
                        if (raw.Coverage[t] < 0.99f || refPage[u * 4 + 3] < 255) continue;
                        double a = 0.2126 * raw.Rgb[t * 3] + 0.7152 * raw.Rgb[t * 3 + 1] + 0.0722 * raw.Rgb[t * 3 + 2];
                        double b = 0.2126 * lin[refPage[u * 4]] + 0.7152 * lin[refPage[u * 4 + 1]] + 0.0722 * lin[refPage[u * 4 + 2]];
                        sa += a; sb += b; saa += a * a; sbb += b * b; sab += a * b; n++;
                    }
                double r = n < 5000 ? double.NaN : (sab / n - sa / n * sb / n) / Math.Sqrt((saa / n - sa * sa / n / n) * (sbb / n - sb * sb / n / n));
                scores[dy + R, dx + R] = r;
                if (r > best) { best = r; bx = dx; by = dy; }
            }
        double Sub(double m, double c, double p) => (m - 2 * c + p) < 0 ? 0.5 * (m - p) / (m - 2 * c + p) : 0;
        double sx = bx, sy = by;
        if (Math.Abs(bx) < R && Math.Abs(by) < R)
        {
            sx += Sub(scores[by + R, bx + R - 1], best, scores[by + R, bx + R + 1]);
            sy += Sub(scores[by + R - 1, bx + R], best, scores[by + R + 1, bx + R]);
        }
        return (sx, sy, best);
    }

    private static void CheckAlignment(string name, AerialProject project, bool hasShift)
    {
        var (key, layer, ctx, refPage, src) = Case(name, project);
        var raw = layer.RawAsync(src, key, ctx, default).GetAwaiter().GetResult() ?? throw new AssertionException($"{name}: no raw page");
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / key.PagesPerEdge, (key.Y + 0.5) / key.PagesPerEdge);
        var (dx, dy, r) = Align(raw, refPage);
        int opaque = raw.Coverage.Count(c => c >= 0.99f);
        Console.WriteLine($"      {name}: {opaque} opaque texels, correlation {r:F3} at ({dx:F2}, {dy:F2}) texels = {Math.Sqrt(dx * dx + dy * dy) * texel:F3} m (texel {texel:F3} m); NDWI {raw.Ndwi[128 * 256 + 128]}");
        Assert.True(opaque > 30000, "the crop covers the page");
        Assert.True(r > 0.9, $"structure does not match (r = {r:F3})");
        Assert.AtMost(0.35, Math.Sqrt(dx * dx + dy * dy), "page is offset from the Python reference");
        Assert.True(raw.Ndwi.All(v => v == -1f), "no NIR: every texel is land for the ladder mask");
        if (!hasShift) return;
        // Without the datum shift the page moves by the ~0.49 m PROJ gives (1.5 L17 texels): the test can see it.
        var (k2, l2, c2, ref2, s2) = Case(name, project.WithShift(DatumShift.None));
        var raw2 = l2.RawAsync(s2, k2, c2, default).GetAwaiter().GetResult()!;
        var (ex, ey, er) = Align(raw2, ref2);
        Console.WriteLine($"      {name} without the NZGD2000 shift: ({ex:F2}, {ey:F2}) texels = {Math.Sqrt(ex * ex + ey * ey) * texel:F3} m");
        Assert.True(Math.Sqrt(ex * ex + ey * ey) * texel > 0.35, "dropping the shift should move the page by about 0.49 m");
    }

    /// <summary>
    /// LINZ at Mahia LC-1 (L17): the WebP lossless crop in NZTM2000 through the NZGD2000 deformation at 2026.0 lines up
    /// with the reference sampled by pyproj/PROJ within a third of a texel (0.1 m), and dropping the shift moves it by
    /// the 0.49 m the model gives.
    /// </summary>
    [Test]
    public static void LinzMahiaAlignsWithProjReference() => CheckAlignment("linz_mahia", AerialCatalogueData.LinzHawkesBay2025, true);

    /// <summary>NOAA ERI at LC-39A (L17): WGS 84 geographic, LZW, alpha mask; lines up with the reference within a third of a texel.</summary>
    [Test]
    public static void EriLc39aAlignsWithReference() => CheckAlignment("eri_lc39a", AerialCatalogueData.EriMilton20241013d, false);
}

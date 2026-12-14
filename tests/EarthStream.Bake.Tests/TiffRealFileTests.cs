using System.Security.Cryptography;
using System.Text.Json;
using EarthStream.Bake.Tiff;

namespace EarthStream.Bake.Tests;

/// <summary>
/// Windows of the real local source files (NOAA 14632, NAIP 2024, Copernicus DEM, USGS 3DEP 1 m) against rasterio,
/// recorded in Fixtures/real_files.json by make_fixtures.py. Files missing on this machine are skipped (the test passes).
/// </summary>
public static class TiffRealFileTests
{
    [Test]
    public static void TiffRealFilesMatchRasterio()
    {
        string json = Path.Combine(AppContext.BaseDirectory, "Fixtures", "real_files.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(json));
        int checkedFiles = 0;
        foreach (var file in doc.RootElement.EnumerateObject())
        {
            if (!File.Exists(file.Name)) continue;
            checkedFiles++;
            using var local = new LocalFileRangeSource(file.Name);
            var src = new TiffTests.CountingSource(local);
            var cog = CogFile.OpenAsync(src).GetAwaiter().GetResult();
            int openReads = src.Reads;
            var rec = file.Value;
            string name = Path.GetFileName(file.Name);
            Assert.Equal(rec.GetProperty("epsg").GetInt32(), cog.Epsg, $"{name} EPSG");
            Assert.Equal(rec.GetProperty("area_or_point").GetString() == "Point" ? GeoRasterType.PixelIsPoint : GeoRasterType.PixelIsArea,
                cog.RasterType == GeoRasterType.Unknown ? GeoRasterType.PixelIsArea : cog.RasterType, $"{name} raster type");

            var levels = rec.GetProperty("levels");
            Assert.Equal(levels.GetArrayLength(), cog.Levels.Count, $"{name} levels");
            for (int l = 0; l < cog.Levels.Count; l++)
            {
                var e = levels[l];
                Assert.Equal(e[0].GetInt32(), cog.Levels[l].Width, $"{name} L{l} width");
                Assert.Equal(e[1].GetInt32(), cog.Levels[l].Height, $"{name} L{l} height");
                var t = cog.Levels[l].Transform!.Value;
                double[] got = [t.A, t.B, t.C, t.D, t.E, t.F];
                for (int k = 0; k < 6; k++)
                    Assert.Near(e[2][k].GetDouble(), got[k], 1e-9 * Math.Max(1, Math.Abs(got[k])), $"{name} L{l} transform[{k}]");
            }

            foreach (var w in rec.GetProperty("windows").EnumerateArray())
            {
                int l = w.GetProperty("level").GetInt32(), x = w.GetProperty("x").GetInt32(), y = w.GetProperty("y").GetInt32();
                int ww = w.GetProperty("w").GetInt32(), hh = w.GetProperty("h").GetInt32();
                var buf = cog.ReadWindowAsync(l, x, y, ww, hh).GetAwaiter().GetResult();
                string sha = Convert.ToHexStringLower(SHA256.HashData(buf.Data));
                Assert.Equal(w.GetProperty("sha256").GetString(), sha, $"{name} L{l} window ({x},{y},{ww},{hh}), {cog.Levels[l]}");
            }
            Console.WriteLine($"      {name}: open {openReads} reads; {cog.FullResolution}; {src.Reads} reads, {src.Bytes / 1024} KB in all");
        }
        Console.WriteLine($"      real files checked: {checkedFiles}");
    }
}

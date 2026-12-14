namespace EarthStream.Bake.Tests;

public static class SmokeTests
{
    [Test]
    public static void LocalFileRangeSourceReadsAndClampsAtEnd()
    {
        string path = Path.Combine(Path.GetTempPath(), $"es-bake-smoke-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        try
        {
            using var src = new LocalFileRangeSource(path);
            Assert.Equal(5L, src.Length);
            Assert.Equal(4, src.ReadAsync(1, 3).Result.Span[2]);
            Assert.Equal(2, src.ReadAsync(3, 10).Result.Length);
        }
        finally { File.Delete(path); }
    }
}

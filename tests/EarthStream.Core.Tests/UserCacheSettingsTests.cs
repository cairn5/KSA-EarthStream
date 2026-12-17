namespace EarthStream.Core.Tests;

public static class UserCacheSettingsTests
{
    [Test]
    public static void ParseClampsAndIgnoresJunk()
    {
        var s = UserCacheSettings.Parse("{\"cacheMaxGB\": 5000, \"blockCacheMaxGB\": 0.01}");
        Assert.Near(200, s.CacheMaxGB!.Value, 1e-9);
        Assert.Near(0.5, s.BlockCacheMaxGB!.Value, 1e-9);
        Assert.True(UserCacheSettings.Parse("not json") == new UserCacheSettings(null, null));
        Assert.True(UserCacheSettings.Parse("{\"cacheMaxGB\": \"x\"}").CacheMaxGB is null);
        Assert.True(UserCacheSettings.Parse(null).BlockCacheMaxGB is null);
    }

    [Test]
    public static void SaveThenLoadRoundTrips()
    {
        string dir = Path.Combine(Path.GetTempPath(), "es-ucs-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, UserCacheSettings.FileName);
            Assert.True(new UserCacheSettings(37.5, 4).TrySave(path));
            var back = UserCacheSettings.Load(path);
            Assert.Near(37.5, back.CacheMaxGB!.Value, 1e-9);
            Assert.Near(4, back.BlockCacheMaxGB!.Value, 1e-9);
            Assert.True(UserCacheSettings.Load(Path.Combine(dir, "none.json")).CacheMaxGB is null);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

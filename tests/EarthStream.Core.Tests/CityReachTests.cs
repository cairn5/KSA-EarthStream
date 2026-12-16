using EarthStream.Core.Buildings;

namespace EarthStream.Core.Tests;

public static class CityReachTests
{
    [Test]
    public static void QuietPlacesSeeFartherThanCities()
    {
        Assert.True(Settle(0.004) is { LandmarkM: CityReach.LandmarkFarM, LargeM: CityReach.LargeFarM, SmallM: CityReach.SmallFarM }, "the country: all the way");
        CityReach city = Settle(0.10);
        for (int i = 0; i < 2; i++) Assert.True((i == 0 ? city : new CityReach()) is var r && r.SmallM < r.LargeM && r.LargeM < r.LandmarkM, "the larger, the farther");
        Assert.True(city.LandmarkM is > CityReach.LandmarkNearM and < CityReach.LandmarkFarM, "a city: part of the way");
        Assert.True(Settle(0.30).LandmarkM == CityReach.LandmarkNearM, "too dense: the near distances");

        // It comes to rest, and stays there.
        double at = city.Factor;
        for (int i = 0; i < 100; i++) city.Step(Fill(city, 0.10), true);
        Assert.Equal(at, city.Factor, "no swinging to and fro");

        // Not while something is still on its way.
        var waiting = new CityReach();
        waiting.Step(0.1, settled: false);
        Assert.Equal(0.0, waiting.Factor, "waits for what is wanted already");
    }

    private static CityReach Settle(double density)
    {
        var reach = new CityReach();
        for (int i = 0; i < 400; i++) reach.Step(Fill(reach, density), true);
        return reach;
    }

    private static double Fill(CityReach r, double density) =>
        density * (Math.Pow(r.LandmarkM / 8000, 2) + Math.Pow(r.LargeM / 4000, 2) + 2 * Math.Pow(r.SmallM / 2000, 2));
}

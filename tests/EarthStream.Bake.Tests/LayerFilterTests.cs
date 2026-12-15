using EarthStream.Bake.Baking;

namespace EarthStream.Bake.Tests;

/// <summary>The on-demand overview rule (<see cref="Resampler.ChooseFilterCoarse"/>; its twin is twin.choose_filter_coarse).</summary>
public static class LayerFilterTests
{
    [Test]
    public static void LayerCoarseFilterPicksTheCoarsestOverviewNotFinerThanTheTexel()
    {
        foreach (var (fp, sub, mip) in new[] { (1.5, 2, 0), (2.0, 1, 1), (2.6, 2, 1), (4.0, 1, 2), (5.2, 2, 2), (7.9, 2, 2), (88.0, 2, 6), (64.0, 1, 6) })
            Assert.Equal((sub, mip, FilterKernel.Bilinear), Resampler.ChooseFilterCoarse(fp, 4), $"footprint {fp}");
        Assert.Equal((1, 0, FilterKernel.CatmullRom), Resampler.ChooseFilterCoarse(0.7, 4));
        // Sub-sample spacing never exceeds one pixel of the chosen level, and the level pixel never exceeds the texel.
        for (double fp = 1.01; fp < 300; fp *= 1.07)
        {
            var (s, m, _) = Resampler.ChooseFilterCoarse(fp, 4);
            Assert.True(fp / s <= Math.Pow(2, m) + 1e-9 && Math.Pow(2, m) <= fp + 1e-9, $"footprint {fp}: sub {s}, mip {m}");
        }
    }
}

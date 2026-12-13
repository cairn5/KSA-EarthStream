using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

public class PoseMathTests
{
    [Theory]
    // terrain 65 m above mean radius, ocean at 0: 30 m AGL is 95 m above the datum
    [InlineData(AltitudeReference.Terrain, 30, 65, 0, 95)]
    // terrain below the ocean surface: measure from the water, not the sea floor
    [InlineData(AltitudeReference.Terrain, 30, -20, 0, 30)]
    // non-zero ocean level: the result is relative to it, as CameraPose adds it back
    [InlineData(AltitudeReference.Terrain, 100, 50, 10, 140)]
    [InlineData(AltitudeReference.Datum, 1500, 65, 0, 1500)]
    public void DatumAltitude(AltitudeReference reference, double alt, double terrain, double ocean, double expected)
        => Assert.Equal(expected, PoseMath.DatumAltitude(reference, alt, terrain, ocean), 9);

    [Theory]
    [InlineData(-90, -89.9)]
    [InlineData(90, 89.9)]
    [InlineData(-35, -35)]
    public void SafePitchAvoidsTheDegenerateLookAt(double pitch, double expected)
        => Assert.Equal(expected, PoseMath.SafePitch(pitch), 12);

    [Fact]
    public void ShotFileNamesSortInPoseOrder()
    {
        Assert.Equal("01-olm-a-1500m-nadir.png", PoseMath.ShotFileName(0, "olm-a-1500m-nadir"));
        Assert.Equal("12-x.png", PoseMath.ShotFileName(11, "x"));
    }

    [Theory]
    [InlineData("", 120, "warm=120")]
    [InlineData("hud", 0, "hud,warm=0")]
    [InlineData("UI, hud ui", 30, "ui,hud,warm=30")]
    public void ScreenshotFlagsAreCommaJoinedWithExplicitWarmUp(string flags, int warm, string expected)
        => Assert.Equal(expected, PoseMath.BuildScreenshotFlags(flags, warm));

    [Fact]
    public void UnknownScreenshotFlagIsRejected()
        => Assert.Throws<ScenarioException>(() => PoseMath.BuildScreenshotFlags("warm=5", 10));

    [Fact]
    public void ScreenshotCommandMatchesTheConsoleSyntax()
        => Assert.Equal("screenshot 2 hud,warm=60", PoseMath.ScreenshotCommand(2, "hud,warm=60"));

    [Theory]
    [InlineData("starbase-checker", true)]
    [InlineData("pose_01", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("../escape", false)]
    [InlineData("a/b", false)]
    public void SafeNames(string name, bool expected) => Assert.Equal(expected, PoseMath.IsSafeName(name));
}

using EarthStream.Driver.Core;

namespace EarthStream.Driver.Tests;

public class SunMathTests
{
    private const double Deg = Math.PI / 180.0;

    /// <summary>
    /// A site at latitude <paramref name="latDeg"/> with local hour angle <paramref name="hourDeg"/>
    /// of a sun at declination <paramref name="decDeg"/>, in a frame with the pole on +Z.
    /// <paramref name="mirror"/> flips Y, turning the frame left-handed.
    /// </summary>
    internal static SunGeometry Site(double latDeg, double decDeg, double hourDeg, double siteRotDeg = 37.0, bool mirror = false)
    {
        double lat = latDeg * Deg, dec = decDeg * Deg;
        double theta = siteRotDeg * Deg;        // site meridian angle
        double alpha = theta - hourDeg * Deg;   // sun right ascension: H = theta - alpha
        var up = new Vec3(Math.Cos(lat) * Math.Cos(theta), Math.Cos(lat) * Math.Sin(theta), Math.Sin(lat));
        var east = new Vec3(-Math.Sin(theta), Math.Cos(theta), 0);
        var sun = new Vec3(Math.Cos(dec) * Math.Cos(alpha), Math.Cos(dec) * Math.Sin(alpha), Math.Sin(dec));
        var pole = new Vec3(0, 0, 1);
        if (mirror)
        {
            up = up with { Y = -up.Y };
            east = east with { Y = -east.Y };
            sun = sun with { Y = -sun.Y };
        }
        return new SunGeometry(up, east, pole, sun);
    }

    private static double ExpectedElevation(double latDeg, double decDeg, double hourDeg)
        => Math.Asin(Math.Sin(latDeg * Deg) * Math.Sin(decDeg * Deg)
                     + Math.Cos(latDeg * Deg) * Math.Cos(decDeg * Deg) * Math.Cos(hourDeg * Deg)) / Deg;

    private static SunTarget Target(double elevation, SunPhase phase, double tolerance = 0.5)
        => new(elevation, phase, 0, 0, tolerance, 86400.0, 3);

    [Theory]
    [InlineData(26.0, -23.0, -100.0)]
    [InlineData(26.0, -23.0, 0.0)]
    [InlineData(26.0, 10.0, 75.0)]
    [InlineData(-40.0, 15.0, 170.0)]
    public void HourAngleAndElevationMatchTheTextbook(double lat, double dec, double hour)
    {
        SunGeometry g = Site(lat, dec, hour);
        Assert.Equal(hour, SunMath.HourAngleRad(g) / Deg, 9);
        Assert.Equal(ExpectedElevation(lat, dec, hour), SunMath.ElevationDeg(g), 9);
        Assert.Equal(lat, SunMath.LatitudeRad(g) / Deg, 9);
        Assert.Equal(dec, SunMath.DeclinationRad(g) / Deg, 9);
    }

    [Fact]
    public void HourAngleDoesNotDependOnFrameHandedness()
    {
        SunGeometry right = Site(26, -23, -60);
        SunGeometry left = Site(26, -23, -60, mirror: true);
        Assert.Equal(SunMath.HourAngleRad(right), SunMath.HourAngleRad(left), 12);
    }

    [Theory]
    [InlineData(SunPhase.Morning, -150.0)]
    [InlineData(SunPhase.Morning, 120.0)]
    [InlineData(SunPhase.Afternoon, -30.0)]
    [InlineData(SunPhase.Afternoon, 100.0)]
    public void WaitingThePlannedTimeLandsOnTheTarget(SunPhase phase, double startHour)
    {
        const double lat = 25.9967, dec = 10.0, target = 45.0;
        SunGeometry g = Site(lat, dec, startHour);

        SunWarpPlan plan = SunMath.PlanWarp(g, Target(target, phase));

        Assert.True(plan.Reachable);
        Assert.False(plan.Reached);
        Assert.InRange(plan.WaitSeconds, 0.0, 86400.0);
        double endHour = startHour + plan.WaitSeconds / 86400.0 * 360.0;
        SunGeometry after = Site(lat, dec, endHour);
        Assert.Equal(target, SunMath.ElevationDeg(after), 6);
        double h = SunMath.HourAngleRad(after);
        Assert.True(phase == SunPhase.Morning ? h < 0 : h > 0);
    }

    [Fact]
    public void AlreadyAtTargetNeedsNoWarp()
    {
        const double lat = 26, dec = 10;
        // Find the morning hour angle of 45 deg and sit right on it.
        double cosH = (Math.Sin(45 * Deg) - Math.Sin(lat * Deg) * Math.Sin(dec * Deg)) / (Math.Cos(lat * Deg) * Math.Cos(dec * Deg));
        double hour = -Math.Acos(cosH) / Deg;

        SunWarpPlan plan = SunMath.PlanWarp(Site(lat, dec, hour), Target(45, SunPhase.Morning));

        Assert.True(plan.Reached);
        Assert.Equal(0.0, plan.WaitSeconds);
    }

    [Fact]
    public void RightElevationWrongPhaseStillWarps()
    {
        const double lat = 26, dec = 10;
        double cosH = (Math.Sin(45 * Deg) - Math.Sin(lat * Deg) * Math.Sin(dec * Deg)) / (Math.Cos(lat * Deg) * Math.Cos(dec * Deg));
        double afternoonHour = Math.Acos(cosH) / Deg;

        SunWarpPlan plan = SunMath.PlanWarp(Site(lat, dec, afternoonHour), Target(45, SunPhase.Morning));

        Assert.False(plan.Reached);
        // From the afternoon crossing to the next morning crossing: 360 - 2 * H of hour angle.
        Assert.Equal((360 - 2 * afternoonHour) / 360 * 86400, plan.WaitSeconds, 3);
    }

    private static double CrossingHourDeg(double lat, double dec, double elevation)
        => Math.Acos((Math.Sin(elevation * Deg) - Math.Sin(lat * Deg) * Math.Sin(dec * Deg))
                     / (Math.Cos(lat * Deg) * Math.Cos(dec * Deg))) / Deg;

    [Fact]
    public void SmallOvershootIsAcceptedInsteadOfWaitingADay()
    {
        const double lat = 26, dec = 10;
        double targetHour = -CrossingHourDeg(lat, dec, 45);

        // One degree of hour angle past 45 deg is about one degree of elevation: keep it.
        SunWarpPlan small = SunMath.PlanWarp(Site(lat, dec, targetHour + 1), Target(45, SunPhase.Morning, tolerance: 0.1));
        // Five degrees of hour angle (20 min) is almost five degrees of elevation: too far off.
        SunWarpPlan large = SunMath.PlanWarp(Site(lat, dec, targetHour + 5), Target(45, SunPhase.Morning, tolerance: 0.1));

        Assert.Equal(SunPlanKind.OvershootAccepted, small.Kind);
        Assert.True(small.Reached);
        Assert.Equal(SunPlanKind.WarpToTarget, large.Kind);
        Assert.True(large.WaitSeconds > 0.9 * 86400);
        Assert.Contains("next crossing", large.Note);
    }

    [Fact]
    public void OvershootIsJudgedByElevationNotByTime()
    {
        // The old rule accepted anything within an hour of the crossing: 45 deg could come out near 57.
        const double lat = 26, dec = 10;
        double targetHour = -CrossingHourDeg(lat, dec, 45);
        SunGeometry late = Site(lat, dec, targetHour + 14);
        Assert.True(SunMath.ElevationDeg(late) > 55);

        SunWarpPlan plan = SunMath.PlanWarp(late, Target(45, SunPhase.Morning));

        Assert.False(plan.Reached);
        Assert.Equal(SunPlanKind.WarpToTarget, plan.Kind);
    }

    [Fact]
    public void OvershootNearNoonIsAcceptedWhenTheLightBarelyChanged()
    {
        // Starbase in December peaks near 41 deg; 40 deg was crossed about 40 min before noon, but at
        // 8 min before noon the sun is still within a degree of it.
        const double lat = 26, dec = -23;
        SunWarpPlan plan = SunMath.PlanWarp(Site(lat, dec, -2), Target(40, SunPhase.Morning, tolerance: 0.5));

        Assert.Equal(SunPlanKind.OvershootAccepted, plan.Kind);
        Assert.InRange(plan.CurrentElevationDeg - 40, 0.5, 2.0);
    }

    [Fact]
    public void PlanReportsTheDaysElevationRange()
    {
        SunWarpPlan plan = SunMath.PlanWarp(Site(26, -23, -90), Target(35, SunPhase.Morning));
        Assert.Equal(41.0, plan.DayMaxDeg, 9);
        Assert.Equal(-87.0, plan.DayMinDeg, 9);
        Assert.Null(plan.FallbackName);
    }

    [Fact]
    public void DecemberTargetsOfThirtyToThirtyFiveDegreesNeedNoFallback()
    {
        // Solstice declination at Starbase (26.0 N) and Houston (29.8 N).
        foreach ((double lat, double target) in new[] { (25.9967, 35.0), (29.7604, 30.0) })
        {
            SunWarpPlan plan = SunMath.PlanWarp(Site(lat, -23.44, -120), Target(target, SunPhase.Morning));
            Assert.Equal(SunPlanKind.WarpToTarget, plan.Kind);
            Assert.False(plan.UsesFallback);
        }
    }

    [Fact]
    public void KeepTimeLeavesAnUnreachableTargetAlone()
    {
        var target = Target(45, SunPhase.Morning) with { IfUnreachable = SunFallback.Keep };
        SunWarpPlan plan = SunMath.PlanWarp(Site(26, -23, -90), target);

        Assert.Equal(SunPlanKind.KeepTime, plan.Kind);
        Assert.False(plan.Reachable);
        Assert.True(plan.UsesFallback);
        Assert.Equal(0.0, plan.WaitSeconds);
        Assert.Contains("keep", plan.Note);
    }

    [Fact]
    public void TooHighTargetFallsBackToLocalNoon()
    {
        // Starbase in December: the sun peaks near 41 deg, so 45 deg means "as high as it gets".
        const double lat = 26, dec = -23;
        SunWarpPlan plan = SunMath.PlanWarp(Site(lat, dec, -90), Target(45, SunPhase.Morning));

        Assert.True(plan.Reachable);
        Assert.True(plan.UsesFallback);
        Assert.Equal(SunPlanKind.WarpToFallback, plan.Kind);
        Assert.Equal("local noon", plan.FallbackName);
        Assert.Contains("local noon", plan.Note);
        Assert.Equal(90.0 / 360.0 * 86400.0, plan.WaitSeconds, 6);
        SunWarpPlan atNoon = SunMath.PlanWarp(Site(lat, dec, 0.2), Target(45, SunPhase.Morning));
        Assert.True(atNoon.Reached);
        Assert.Equal(SunPlanKind.AtFallback, atNoon.Kind);
    }

    [Fact]
    public void TooLowTargetFallsBackToLocalMidnight()
    {
        // Midsummer at 70 N: the sun never sets far enough for -10 deg.
        SunWarpPlan plan = SunMath.PlanWarp(Site(70, 23, 90), Target(-10, SunPhase.Afternoon));

        Assert.True(plan.UsesFallback);
        Assert.Contains("local midnight", plan.Note);
        Assert.Equal(0.25 * 86400.0, plan.WaitSeconds, 6);
    }

    [Fact]
    public void SiteAtThePoleCannotWarp()
    {
        SunWarpPlan plan = SunMath.PlanWarp(Site(90, 10, 0), Target(5, SunPhase.Morning));
        Assert.False(plan.Reachable);
    }
}

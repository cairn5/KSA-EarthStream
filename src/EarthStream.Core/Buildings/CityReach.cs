namespace EarthStream.Core.Buildings;

/// <summary>
/// How far city buildings are drawn: as far as their memory and draw slots allow. Quiet places see much further than a dense
/// city in the same space. The towers go out first, they are what shows from afar.
/// </summary>
public sealed class CityReach
{
    public const double LandmarkNearM = 8000, LandmarkFarM = 20000, LargeNearM = 4000, LargeFarM = 8000, SmallNearM = 2000, SmallFarM = 3000;

    /// <summary>Grows below <see cref="RoomyAt"/> of the space, shrinks above <see cref="TightAt"/>; in between it stands still.</summary>
    public const double RoomyAt = 0.75, TightAt = 0.92, GrowStep = 0.02, ShrinkStep = 0.04;

    /// <summary>0 = the near distances, 1 = the far ones.</summary>
    public double Factor { get; private set; }

    public double LandmarkM => LandmarkNearM + (LandmarkFarM - LandmarkNearM) * Math.Min(1, Factor / 0.6);
    public double LargeM => LargeNearM + (LargeFarM - LargeNearM) * Math.Max(0, (Factor - 0.4) / 0.6);
    public double SmallM => SmallNearM + (SmallFarM - SmallNearM) * Math.Max(0, (Factor - 0.4) / 0.6);

    /// <param name="fill">The fuller of memory and slots, 0..1.</param>
    /// <param name="settled">Everything wanted so far is there: only then is it known what it takes, and only then does it grow.</param>
    public void Step(double fill, bool settled)
    {
        if (fill > TightAt) Factor = Math.Max(0, Factor - ShrinkStep);
        else if (settled && fill < RoomyAt) Factor = Math.Min(1, Factor + GrowStep);
    }
}

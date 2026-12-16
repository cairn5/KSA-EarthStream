namespace EarthStream.Core.Heights;

/// <summary>
/// "Land is not sea" (design 09 §5.5): the one test the three ocean patches share, and the Floating exception of O1.
/// </summary>
public static class DryLandRule
{
    public const double FullCoverage = 0.999, DryMarginM = 0.10;

    /// <summary>
    /// Dry land: the field answered, coverage is 0.999 or more, and the layer height is above ocean level + 0.10 m.
    /// The comparison is made in float, the precision the height comes in, so a stored +0.10 m is not dry at ocean
    /// level 0. NaN anywhere is not dry.
    /// </summary>
    public static bool IsDryLand(bool sampled, float coverage, float heightM, double oceanLevelM) =>
        sampled && coverage >= FullCoverage && heightM > (float)(oceanLevelM + DryMarginM);

    /// <summary>Zero the ocean radius only for a craft that is not already Floating (on rails in the ocean).</summary>
    public static bool ShouldZeroOcean(bool dryLand, bool floating) => dryLand && !floating;
}

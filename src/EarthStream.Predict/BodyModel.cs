namespace EarthStream.Predict;

/// <summary>Terrain height in metres above mean radius for a unit CCF direction. Must be safe to call off the main thread.</summary>
public delegate double TerrainHeightFunc(Vec3d unitDirectionCcf);

/// <summary>
/// The parent body, copied out of the game in the snapshot. Gravity is point-mass only, which is what KSA vehicle
/// physics uses (no J2, no third bodies). The atmosphere co-rotates with the body and has no wind, so in the
/// body-fixed (CCF) frame the air-relative velocity is simply the CCF velocity.
/// </summary>
/// <param name="Mu">Gravitational parameter, m^3/s^2.</param>
/// <param name="MeanRadius">Mean radius, m. Altitudes are measured above it.</param>
/// <param name="AngularVelocity">Body rotation vector in CCF, rad/s (for Earth about +Z).</param>
/// <param name="SeaLevel">Ocean surface height above mean radius, or null when the body has no ocean.</param>
/// <param name="Atmosphere">Air table, or null for an airless body.</param>
/// <param name="TerrainHeight">Terrain height lookup, or null to treat the body as a smooth sphere.</param>
/// <param name="MaxTerrainHeight">
/// Highest terrain anywhere on the body, m. Above it (plus <see cref="PredictorOptions.TerrainMargin"/>) no terrain
/// lookups are made and the path is assumed clear, so this must be a conservative upper bound. The game only exposes
/// an approximation (<c>MaxTerrainHeightApprox</c>, KSAsource.cs:15529): pass that plus a safety margin (say 10% and
/// at least 1 km), never the bare approximate value.
/// </param>
public sealed record BodyModel(
    double Mu,
    double MeanRadius,
    Vec3d AngularVelocity,
    double? SeaLevel = null,
    AtmosphereTable? Atmosphere = null,
    TerrainHeightFunc? TerrainHeight = null,
    double MaxTerrainHeight = 0)
{
    /// <summary>
    /// Height of the surface a falling vehicle stops on: terrain, or the sea surface where terrain is below it.
    /// A NaN or infinite terrain height (a lookup that failed) falls back to sea level or the mean sphere.
    /// </summary>
    public double SurfaceHeight(Vec3d unitDirectionCcf)
    {
        double h = TerrainHeight?.Invoke(unitDirectionCcf) ?? double.NegativeInfinity;
        if (!double.IsFinite(h))
            h = SeaLevel ?? 0;
        else if (SeaLevel is double sea && h < sea)
            h = sea;
        return h;
    }

    /// <summary>The highest surface height possible, used to skip terrain lookups when well above it.</summary>
    public double SurfaceCeiling => Math.Max(TerrainHeight != null ? MaxTerrainHeight : 0, SeaLevel ?? 0);
}

/// <summary>Vehicle state at the snapshot: absolute time (s), CCF position (m) and velocity (m/s), mass (kg).</summary>
public readonly record struct VehicleState(double Time, Vec3d Position, Vec3d Velocity, double Mass);

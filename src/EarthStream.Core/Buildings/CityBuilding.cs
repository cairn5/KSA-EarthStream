namespace EarthStream.Core.Buildings;

/// <summary>How a wall looks: a band of the city texture (tools/buildings/make_city_atlas.py, in this order).</summary>
public enum WallStyle { PlasterLight, PlasterWarm, Brick, Concrete, Glass, Metal, House }

/// <summary>A mapped building: outline first, then holes, as latitude and longitude; height over its ground.</summary>
public sealed record CityBuilding(string Id, IReadOnlyList<LatLon>[] Rings, double HeightM, WallStyle Wall, bool Gable)
{
    /// <summary>Footprint area, m².</summary>
    public required double AreaM2 { get; init; }

    /// <summary>Middle of the footprint's box.</summary>
    public required LatLon Centre { get; init; }

    /// <summary>Drawn from far off (design 11 §3).</summary>
    public bool Large => AreaM2 >= 400 || HeightM >= 20;
}

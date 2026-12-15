namespace EarthStream.Bake;

/// <summary>
/// Version numbers of baked things that follow the code that makes them: the build writes down a fingerprint of every
/// source file here and in Core (comments and spacing left out, EarthStream.Bake.csproj), and a bake's version is made
/// from those of the files that decide its result. Change one, and what is in players' caches is baked again by itself.
/// </summary>
public static partial class Recipe
{
    private static readonly string[] Page = ["Bake/Bake/", "Bake/Geo/", "Bake/Tiff/", "Core/CubeMap", "Core/PageGeometry", "Core/PageKey", "Core/PageLayout", "Core/Packs/PackFormat"];
    private static readonly string[] Map = ["Bake/Maps/MapTiles", "Bake/Maps/PmTiles", "Bake/Maps/VectorTile"];
    private static readonly string[] Ground = ["Bake/Layers/Ladder", "Bake/Layers/StockSea", "Bake/Layers/WaterRule"];

    internal static readonly int Sentinel2 = Of([.. Page, .. Ground, "Bake/Layers/Sentinel2Layer", "Bake/Layers/EarthIndex"]);
    internal static readonly int Aerial = Of([.. Page, .. Ground, "Bake/Layers/Sentinel2Layer", "Bake/Layers/EarthIndex", "Bake/Layers/Aerial"]);
    internal static readonly int Roads = Of([.. Page, .. Map, "Bake/Layers/RoadLayer"]);
    internal static readonly int StreetLights = Of([.. Page, .. Map, "Bake/Layers/RoadLayer", "Bake/Layers/StreetLightLayer"]);
    internal static readonly int TownLights = Of([.. Page, .. Map, "Bake/Layers/StreetLightLayer", "Bake/Layers/TownLightLayer"]);
    internal static readonly int Vegetation = Of([.. Page, .. Ground, "Bake/Layers/VegetationLayer", "Bake/Layers/Canopy"]);
    internal static readonly int Heights = Of([.. Page, "Bake/Heights/", "Core/Heights/DryLandRule", "Core/Heights/HeightCodec", "Core/Heights/HeightSampling"]);
    internal static readonly int Cities = Of([.. Map, "Bake/Maps/CityTiles", "Bake/Maps/CityFile", "Core/Buildings/Polygons", "Core/Buildings/CityBuilding", "Core/CubeMap"]);

    /// <summary>The version of something with settings of its own: <paramref name="variant"/> tells those apart.</summary>
    internal static int Version(int recipe, int variant) => Mix(recipe, (ulong)(uint)variant);

    /// <summary>One number for every file whose path starts with one of <paramref name="starts"/>.</summary>
    /// <exception cref="ArgumentException">A start that no file has: the file was renamed, and this list was not.</exception>
    internal static int Of(params string[] starts)
    {
        foreach (string s in starts)
            if (!Printed.All.Any(f => f.Path.StartsWith(s, StringComparison.Ordinal))) throw new ArgumentException($"no source file starts with '{s}'", nameof(starts));
        int all = 17;
        foreach (var f in Printed.All.Where(f => starts.Any(s => f.Path.StartsWith(s, StringComparison.Ordinal))).OrderBy(f => f.Path, StringComparer.Ordinal)) all = Mix(all, f.Print);
        return all;
    }

    /// <summary>Never negative: versions are part of file names.</summary>
    private static int Mix(int a, ulong b)
    {
        ulong h = unchecked(((ulong)(uint)a ^ b) * 0x9E3779B97F4A7C15ul);
        return (int)((h ^ (h >> 32)) & 0x7FFFFFFF);
    }
}

namespace EarthStream.Bake;

/// <summary>
/// Version numbers of baked things that follow the code that makes them: the build writes down a fingerprint of every
/// source file here and in Core (comments and spacing left out, EarthStream.Bake.csproj), and a bake's version is made
/// from those of the files that decide its result. Change one, and what is in players' caches is baked again by itself.
/// </summary>
public static partial class Recipe
{
    /// <summary>
    /// Code that was shown to bake the very same bytes as earlier code keeps the earlier number, so that nobody's cache is
    /// emptied for nothing. Only after comparing pages of both builds; any further change of the files gives a new number.
    /// <para>16 Dec: the stock height map read by pointer, no work beyond the photos' latitudes (30 pages of the three layers,
    /// 5 to 70 degrees north and south, identical).</para>
    /// <para>16 Dec: photos of five European countries, where there were none (24 pages of six places in the US and New Zealand identical).</para>
    /// <para>16 Dec: borrowed work arrays (<see cref="Scratch"/>) and map tiles in flat arrays (66 pages of eight layers, 5 of them without data, and
    /// 20 city tiles of five cities identical; the US lidar heights, off by default, could not be fetched that day).</para>
    /// <para>16 Dec: the US lidar has a number of its own, apart from the 30 m heights (8 pages of those, L5 to L11, identical).</para>
    /// <para>16 Dec: coarse pages far north, which failed before: GLO-30 reads only the tile's part of a page, the water rule takes wide pages in
    /// quarters (118 height pages and 60 of Sentinel-2, aerials and plants, 55 S to 80 N, identical). Compared again when it was merged with the lidar's own number: 164 pages, 25 of them lidar, identical;
    /// two in northern Norway and Svalbard that failed before are made.</para>
    /// <para>16 Dec: the datum shift without arrays (4 million shifts there and back, bit for bit) and more city tiles kept in memory
    /// (184 pages of the two imagery layers, plants, heights and lidar, and 16 city tiles of four cities, identical; roads and lamps use no datum shift).</para>
    /// </summary>
    private static readonly Dictionary<int, int> SameAs = new()
    {
        [1819016859] = 1005369299, [323175961] = 248882271, [2088263705] = 1576895132, [255161814] = 248882271,
        [2029899093] = 1005369299, [1901472980] = 248882271, [511361323] = 505411730, [1431767771] = 1586751499,
        [1976114700] = 145632535, [1193487731] = 1576895132, [1861680787] = 1214208608, [1534892293] = 1479347873, [470243513] = 1214208608,
        [1348538863] = 1005369299, [444876022] = 248882271, [1068413572] = 1576895132, [571579132] = 1214208608,
        [626529052] = 1885387536, [124942242] = 1214208608, [797543087] = 210108781,
        [907854037] = 1005369299, [1997728273] = 248882271, [613082676] = 505411730, [363017250] = 1586751499,
        [1336358651] = 145632535, [1477131400] = 1885387536, [1383158930] = 1214208608, [1118514894] = 210108781,
        [1624444342] = 1479347873,
    };

    private static readonly string[] Page = ["Bake/Bake/", "Bake/Geo/", "Bake/Tiff/", "Core/CubeMap", "Core/PageGeometry", "Core/PageKey", "Core/PageLayout", "Core/Packs/PackFormat"];
    private static readonly string[] Map = ["Bake/Maps/MapTiles", "Bake/Maps/PmTiles", "Bake/Maps/VectorTile"];
    private static readonly string[] Ground = ["Bake/Layers/Ladder", "Bake/Layers/StockSea", "Bake/Layers/WaterRule"];

    internal static readonly int Sentinel2 = Of([.. Page, .. Ground, "Bake/Layers/Sentinel2Layer", "Bake/Layers/EarthIndex"]);
    internal static readonly int Aerial = Of([.. Page, .. Ground, "Bake/Layers/Sentinel2Layer", "Bake/Layers/EarthIndex", "Bake/Layers/Aerial", "Bake/Jpeg/"]);
    internal static readonly int Roads = Of([.. Page, .. Map, "Bake/Layers/RoadLayer"]);
    internal static readonly int StreetLights = Of([.. Page, .. Map, "Bake/Layers/RoadLayer", "Bake/Layers/StreetLightLayer"]);
    internal static readonly int TownLights = Of([.. Page, .. Map, "Bake/Layers/StreetLightLayer", "Bake/Layers/TownLightLayer"]);
    internal static readonly int Vegetation = Of([.. Page, .. Ground, "Bake/Layers/VegetationLayer", "Bake/Layers/Canopy"]);
    private static readonly string[] Height = [.. Page, "Bake/Heights/BareGround", "Bake/Heights/Glo30", "Core/Heights/DryLandRule", "Core/Heights/HeightCodec", "Core/Heights/HeightSampling"];
    internal static readonly int Heights = Of(Height);
    internal static readonly int Lidar = Of([.. Height, .. Ground, "Bake/Heights/"]);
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
        return SameAs.GetValueOrDefault(all, all);
    }

    /// <summary>Never negative: versions are part of file names.</summary>
    private static int Mix(int a, ulong b)
    {
        ulong h = unchecked(((ulong)(uint)a ^ b) * 0x9E3779B97F4A7C15ul);
        return (int)((h ^ (h >> 32)) & 0x7FFFFFFF);
    }
}

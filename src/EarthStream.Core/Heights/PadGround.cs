namespace EarthStream.Core.Heights;

/// <summary>One of the game's launch pads: where, how far its footprint reaches, and the level of the ground it stands on (null = not known).</summary>
public readonly record struct PadGround(Vec3d Dir, double RadiusM, double? LevelM)
{
    /// <summary>Beyond the footprint: level for this far, then back to the real ground over <see cref="BlendM"/>.</summary>
    public const double MarginM = 4, BlendM = 60;

    // The game's own pads, on the stock prefab. The game puts a pad at the ground height under its middle, so on a slope one side
    // floats and the other is buried: the ground under it is made level instead. LC-39A has the bare-earth survey and Starbase
    // its own baked ground, so they are not here. Levels are KSA metres (EGM2008 + 0, as GLO-30): the median of GLO-30 over
    // the footprint and its margin, to the half metre, so the least ground moves; Vandenberg's is from the 1 m lidar.
    internal static readonly (string Name, double Lat, double Lon, double LevelM)[] Known =
    [
        ("VSFB LC-4", 34.632054, -120.610651, 152.5),     // lidar; GLO-30 median 151.0, middle 151.4
        ("Baikonur Site 1", 45.920278, 63.342222, 107.0),  // GLO-30 median 106.8; the flame pit (77.6) is filled, the rim (117.5) cut
        ("GSC ELA-4", 5.264710, -52.792203, 8.0),          // GLO-30 median 8.1, 2.9 to 17.7
        ("Mahia LC-1A", -39.261576, 177.865153, 92.5),    // GLO-30 median 92.6 on the ridge, 52.6 to 98.0
    ];

    public static PadGround At(Vec3d dir, double radiusM)
    {
        foreach (var (_, lat, lon, level) in Known)
            if (Vec3d.AngleBetween(CubeMap.LatLonToDirection(lat, lon), dir) * CubeMap.EarthRadiusMeters < 30) return new(dir, radiusM, level);
        return new(dir, radiusM, null);
    }

    public static readonly Vec3d CapeDirection = CubeMap.LatLonToDirection(28.60829876577433, -80.60412690984597);

    /// <summary>
    /// Levels a page under the pads, so that a pad is neither buried nor in the air. Where the level is not known a lidar page says nothing
    /// there (coverage 0): the pad stays on the 30 m ground. The base ground (<paramref name="levelledOnly"/>) is left as it is there.
    /// The same for every page, level and layer, so nothing moves as finer ones come.
    /// </summary>
    public static void Apply(IReadOnlyList<PadGround> pads, PageKey key, byte[] rgba, bool levelledOnly = false)
    {
        const double R = CubeMap.EarthRadiusMeters;
        double n = key.PagesPerEdge, page = 1 / n;
        var centre = CubeMap.FaceUvToDirection(key.Face, (key.X + 0.5) * page, (key.Y + 0.5) * page);
        foreach (PadGround pad in pads)
        {
            if ((pad.Dir - CapeDirection).Length * R < 30 || (levelledOnly && pad.LevelM == null)) continue;
            double flat = pad.RadiusM + MarginM;
            // A page is at most 2 R / n across; its gutters reach a little farther.
            if (Vec3d.AngleBetween(centre, pad.Dir) * R > flat + BlendM + 1.6 * R / n) continue;
            for (int y = 0; y < PageLayout.PageSize; y++)
                for (int x = 0; x < PageLayout.PageSize; x++)
                {
                    double u = (key.X + (x - PageLayout.Gutter + 0.5) / PageLayout.PayloadSize) * page, v = (key.Y + (y - PageLayout.Gutter + 0.5) / PageLayout.PayloadSize) * page;
                    double d = (CubeMap.FaceUvToDirection(key.Face, u, v) - pad.Dir).Length * R;
                    if (d >= flat + BlendM) continue;
                    double t = Math.Clamp((d - flat) / BlendM, 0, 1), own = 1 - t * t * (3 - 2 * t);
                    var texel = rgba.AsSpan((y * PageLayout.PageSize + x) * 4, 4);
                    uint code = HeightCodec.Read(texel);
                    double height = HeightCodec.DecodeHeight(code), cover = HeightCodec.DecodeCoverage(code);
                    HeightCodec.Write(texel, pad.LevelM is { } level
                        ? HeightCodec.Encode(cover > 0 ? height + (level - height) * own : level, Math.Max(cover, own))
                        : HeightCodec.Encode(height, cover * (1 - own)));
                }
        }
    }
}

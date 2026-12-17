namespace EarthStream.Core.Heights;

/// <summary>One of the game's launch pads: where, how far its footprint reaches, and the level of the ground it stands on (null = not known).</summary>
public readonly record struct PadGround(Vec3d Dir, double RadiusM, double? LevelM)
{
    /// <summary>Beyond the footprint: level for this far, then back to the real ground over <see cref="BlendM"/>.</summary>
    public const double MarginM = 4, BlendM = 60;

    /// <summary>
    /// The level of the real pad, KSA metres: three quarters up the lidar's heights within 40 m of the middle. The game sets its pad on
    /// the ground of one point, which at LC-39A is the bottom of the flame trench, 11 m under the pad's top.
    /// </summary>
    private static readonly (double Lat, double Lon, double LevelM)[] Known =
    [
        (28.608299, -80.604127, 14.1),  // LC-39A
        (34.632054, -120.610651, 152.5), // Vandenberg LC-4
    ];

    public static PadGround At(Vec3d dir, double radiusM)
    {
        foreach (var (lat, lon, level) in Known)
            if (Vec3d.AngleBetween(CubeMap.LatLonToDirection(lat, lon), dir) * CubeMap.EarthRadiusMeters < 30) return new(dir, radiusM, level);
        return new(dir, radiusM, null);
    }

    public static readonly Vec3d CapeDirection = CubeMap.LatLonToDirection(28.60829876577433, -80.60412690984597);

    /// <summary>A small local fallback between GLO and 3DEP. A full lidar page replaces it, including the slopes.</summary>
    public static DynamicHeightLayer CapeMound(int priority)
    {
        const int level = 13;
        var pad = At(CapeDirection, 108.3);
        var centre = PageKey.FromDirection(pad.Dir, level);
        var pages = new Dictionary<PageKey, byte[]>();
        // At the Cape an L13 page is over 700 m wide. Include adjacent pages for the apron and gutters.
        for (int y = centre.Y - 1; y <= centre.Y + 1; y++)
            for (int x = centre.X - 1; x <= centre.X + 1; x++)
            {
                var key = new PageKey(centre.Face, level, x, y);
                var data = new byte[PageLayout.PageBytes];
                uint transparent = HeightCodec.Encode(pad.LevelM!.Value, 0);
                for (int i = 0; i < data.Length; i += 4)
                    HeightCodec.Write(data.AsSpan(i, 4), transparent);
                Apply([pad], key, data);
                for (int i = 0; i < data.Length; i += 4)
                    if (HeightCodec.Read(data.AsSpan(i, 4)) != transparent)
                    {
                        pages.Add(key, data);
                        break;
                    }
            }
        var layer = new DynamicHeightLayer("lc39a_mound", level, level, priority, key => pages.GetValueOrDefault(key));
        layer.Publish(pages.Keys);
        return layer;
    }

    /// <summary>
    /// Levels a lidar page under the pads, so that a pad is neither buried nor in the air. Where the level is not known the page says nothing
    /// there (coverage 0): the pad stays on the 30 m ground. The same for every page and level, so nothing moves as finer ones come.
    /// </summary>
    public static void Apply(IReadOnlyList<PadGround> pads, PageKey key, byte[] rgba)
    {
        const double R = CubeMap.EarthRadiusMeters;
        double n = key.PagesPerEdge, page = 1 / n;
        var centre = CubeMap.FaceUvToDirection(key.Face, (key.X + 0.5) * page, (key.Y + 0.5) * page);
        foreach (PadGround pad in pads)
        {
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

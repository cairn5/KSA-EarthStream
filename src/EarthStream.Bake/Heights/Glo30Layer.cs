using System.Runtime.CompilerServices;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Layers;
using EarthStream.Core;

namespace EarthStream.Bake.Heights;

/// <summary>Per-texel coverage factor of a height page (256 x 256, in [0, 1]); null when it is 0 everywhere.</summary>
public interface IHeightCoverageRule
{
    /// <summary>Bumped when the rule changes (part of the layer's bake version).</summary>
    int Version { get; }

    Task<float[]?> PageFactorAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct);
}

/// <summary>
/// The default rule: the on-demand imagery's water rule (section 10.7b) and its photo weight. Land and water near land 1,
/// open water fading to 0 by 3 km offshore where stock draws sea, so the stock sea bed shows in open water and KSA's
/// ocean covers the coast as it does now; with the stock map (rule version 2) water over stock land (lakes, the strip
/// between the real and the stock coast) keeps coverage 1, so its carved water and the imagery's water land together.
/// </summary>
public sealed class WaterCoverageRule : IHeightCoverageRule
{
    private readonly WaterRule _water = new() { ChunkCacheBytes = 48L * 1024 * 1024 };

    public int Version => _water.RuleVersion;

    public Task<float[]?> PageFactorAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct) =>
        _water.PageFactorAsync(key, open, ct);
}

/// <summary>Coverage 1 wherever there is data (tests, and a layer with no sea fade).</summary>
public sealed class FullCoverageRule : IHeightCoverageRule
{
    public int Version => 0;

    public Task<float[]?> PageFactorAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct) =>
        Task.FromResult<float[]?>(Ones);

    private static readonly float[] Ones = Enumerable.Repeat(1f, PageLayout.PageSize * PageLayout.PageSize).ToArray();
}

/// <summary>
/// Elevation on demand (design 10 §1 "Elevation", build section 10.8): Copernicus DEM GLO-30 baked into height pages
/// (h22c10) at L5..L11, for the streamed height layer. See <see cref="Glo30PageBaker"/> for the bake. Its pages are not
/// imagery: the mod registers this layer with the heights, never in the albedo stack.
/// </summary>
public sealed class Glo30Layer : IOnDemandLayer
{
    public const string LayerName = "ondemand_glo30";
    public const string Group = "elevation";

    /// <summary>Under the hand-baked Starbase heights (100): those win inside their coverage, GLO-30 fills their feather.</summary>
    public const int DefaultPriority = 50;

    /// <summary>L11 is about 26 m at a face centre, GLO-30's own 30 m; finer levels would only interpolate.</summary>
    public const int DefaultMinLevel = 5, DefaultMaxLevel = 11;

    /// <summary>The bare ground (<see cref="BareGround"/>) where it is known, GLO-30 for the rest; false = GLO-30 alone.</summary>
    public bool BareEarth { get; init; } = true;

    /// <summary>Coarser pages (200 m texels and up) come from GLO-30 all the same: trees do not show there, and it is far quicker to fetch.</summary>
    public const int BareFromLevel = 9;
    private readonly BareGround _ground = new();

    /// <summary>
    /// Keep the sea bed under water where the game's own is shallow: stock adds bumps to its height map that stand out of
    /// shallow sea as painted land (the Cape, the Needles, 16 Dec).
    /// </summary>
    public bool SeaBed { get; init; } = true;

    /// <summary>Stock ground this deep cannot reach the surface: from here the stock bed takes over, fully at the second depth.</summary>
    public const double BumpDepthM = 80, DeepM = 160;

    /// <summary>The stock map's height at every texel, or null when all of it is deep, or there is no stock map or no photo this far north or south.</summary>
    private static float[]? ShallowBed(PageKey key)
    {
        if (WaterRule.DefaultStock is not { } stock || !WaterRule.Reaches(PageFootprint.LatLonBounds(key))) return null;
        var (lat, lon) = GroundFields.LatLon(key, 1);
        var bed = new float[lat.Length];
        bool any = false;
        for (int i = 0; i < bed.Length; i++)
        {
            bed[i] = stock.HeightAt(lat[i], lon[i]);
            any |= bed[i] > -DeepM;
        }
        return any ? bed : null;
    }

    private static bool HasGaps(float[] acc)
    {
        for (int t = 2; t < acc.Length; t += 3)
            if (acc[t] < 0.9999f) return true;
        return false;
    }

    private int OwnVersion => (BareEarth ? 3 : 1) + (SeaBed && WaterRule.DefaultStock != null ? 4 : 0);

    /// <summary>Both height layers, for <see cref="Cache.OnDemandCacheOptions.OtherLayers"/>.</summary>
    public static IReadOnlyList<Cache.CacheLayer> CacheLayers => [new(LayerName, Group, Recipe.Heights), new(Usgs3depLayer.LayerName, Group, Recipe.Heights)];

    private readonly IHeightCoverageRule _rule;
    private readonly ConditionalWeakTable<IBakeContext, Glo30PageBaker> _bakers = new();

    public Glo30Layer(IHeightCoverageRule? rule = null) => _rule = rule ?? new WaterCoverageRule();

    public string Name => LayerName;
    public string CacheGroup => Group;
    public int MinLevel => DefaultMinLevel;
    public int MaxLevel => DefaultMaxLevel;
    public int Priority => DefaultPriority;

    /// <summary>The attribution the Copernicus DEM licence asks for.</summary>
    public string Attribution =>
        "GEDTM30 by OpenGeoHub (CC BY 4.0). Copernicus DEM GLO-30: © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under COPERNICUS by the European Union and ESA; all rights reserved";

    public int BakeVersion => Recipe.Version(Recipe.Heights, OwnVersion * 100 + _rule.Version);
    public int CodeVersion => Recipe.Heights;

    public bool MayCover(PageKey key) => key.Level >= MinLevel && key.Level <= MaxLevel;

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key) || Glo30PageBaker.TilesFor(key).Count > Glo30PageBaker.MaxTilesPerPage) return null; // by a pole: not "no tile, so sea"
        var factor = await _rule.PageFactorAsync(key, context.Open, ct);
        float[]? bed = SeaBed ? ShallowBed(key) : null;
        if (factor == null && bed == null) return null;   // open, deep sea everywhere: stock ground and KSA's ocean, nothing fetched
        var baker = _bakers.GetValue(context, c => new Glo30PageBaker(c.Open));
        float[]? acc = BareEarth && key.Level >= BareFromLevel ? await _ground.AccumulateAsync(key, context.Open, ct) : null;
        if (acc == null) acc = await baker.AccumulateAsync(key, ct);
        else if (HasGaps(acc) && await baker.AccumulateAsync(key, ct) is { } seen)
        {
            // The sea, and what lies past the model's end: as the radar saw it.
            for (int t = 0; t < acc.Length; t += 3)
            {
                float rest = 1 - acc[t + 2];
                if (rest <= 1e-4f) continue;
                for (int c = 0; c < 3; c++) acc[t + c] += seen[t + c] * rest;
            }
        }
        if (bed != null)
        {
            factor ??= new float[bed.Length];
            if (acc == null)
            {
                acc = new float[bed.Length * 3]; // no tile: sea everywhere
                for (int t = 0; t < bed.Length; t++) acc[t * 3 + 2] = 1f;
            }
        }
        if (acc == null) return null;
        var rgba = Glo30PageBaker.Encode(acc, factor, bed);
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }
}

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

    private const int OwnVersion = 1;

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
        "Copernicus DEM GLO-30: © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under COPERNICUS by the European Union and ESA; all rights reserved";

    public int BakeVersion => Recipe.Version(Recipe.Heights, OwnVersion * 100 + _rule.Version);
    public int CodeVersion => Recipe.Heights;

    public bool MayCover(PageKey key) => key.Level >= MinLevel && key.Level <= MaxLevel;

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key)) return null;
        var factor = await _rule.PageFactorAsync(key, context.Open, ct);
        if (factor == null) return null;   // open sea everywhere: stock ground and KSA's ocean, nothing fetched
        var baker = _bakers.GetValue(context, c => new Glo30PageBaker(c.Open));
        var acc = await baker.AccumulateAsync(key, ct);
        if (acc == null) return null;
        var rgba = Glo30PageBaker.Encode(acc, factor);
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }
}

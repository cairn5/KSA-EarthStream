using System.Runtime.CompilerServices;
using EarthStream.Bake.Baking;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Sentinel-2 for everyone (design 10 §1, section 10.7b): L5..L8 from the Sentinel-2 L2A 120 m mosaic, L9..L12 from
/// ESA WorldCover 2021's RGBNIR composite (the mosaic was tried at L9 to save bytes and looked clearly worse: soft,
/// another season's colour, and straight-edged artefacts on Lake Geneva), with
/// <list type="bullet">
/// <item>one global tone fitted for Sentinel-2 (<see cref="ReflectanceTone.Sentinel2"/>), and for the mosaic the same
/// tone after a per-band gain that brings it to WorldCover (<see cref="ReflectanceTone.Sentinel2Mosaic"/>);</item>
/// <item>the water rule (<see cref="WaterRule"/>): land and near-shore water opaque, open water fading to transparent
/// a few km offshore where stock draws sea, the same at every level; where stock has land instead (inland lakes, the
/// strip between the real and stock coasts) the photo stays and a plain water colour fills under it. Pages that are
/// open stock sea everywhere are "no data" without fetching any imagery, pages that are only fill read none.</item>
/// </list>
/// No ladder colour matching between the two Sentinel-2 rungs yet (design §1b's 500 m rung): the switch at L8/L9 is
/// only the global gain.
/// </summary>
public sealed class Sentinel2Layer : IOnDemandLayer
{
    /// <summary>The layer with the default 10 m source (WorldCover 2021).</summary>
    public const string LayerName = "ondemand_s2";

    /// <summary>The layer with Earth Index V7 at L9..L12 (section 10.9): its own cache folder, so the two never mix.</summary>
    public const string EarthIndexLayerName = "ondemand_s2ei";

    private readonly SourceCatalogue _catalogue;
    private readonly ConditionalWeakTable<IBakeContext, PageBaker> _bakers = new();

    public Sentinel2Layer(SourceCatalogue? catalogue = null) : this(S2Source.WorldCover, catalogue) { }

    /// <param name="source">Which 10 m source bakes L9..L12; the 120 m mosaic, the tone and the water rule are the same.</param>
    /// <param name="catalogue">Override of the source catalogue (tests); null = the one for <paramref name="source"/>.</param>
    public Sentinel2Layer(S2Source source, SourceCatalogue? catalogue = null)
    {
        Source10m = source;
        _catalogue = catalogue ?? (source == S2Source.EarthIndex ? CatalogueWithEarthIndex(8) : DefaultCatalogue);
    }

    /// <summary>The 10 m source of this layer.</summary>
    public S2Source Source10m { get; }

    /// <summary>The mosaic and WorldCover with the Sentinel-2 tones.</summary>
    public static SourceCatalogue DefaultCatalogue { get; } = Catalogue(8);

    /// <summary>The mosaic up to <paramref name="mosaicMaxLevel"/>, WorldCover above it, both with the Sentinel-2 tones.</summary>
    public static SourceCatalogue Catalogue(int mosaicMaxLevel) => new([
        new Sentinel2MosaicSource(Sentinel2MosaicSource.DefaultInfo with { Tone = ReflectanceTone.Sentinel2Mosaic, MaxLevel = mosaicMaxLevel }),
        new WorldCoverSource(WorldCoverSource.DefaultInfo with { Tone = ReflectanceTone.Sentinel2, MinLevel = mosaicMaxLevel + 1 }),
    ]);

    /// <summary>The mosaic up to <paramref name="mosaicMaxLevel"/> (as <see cref="Catalogue"/>), Earth Index V7 above it.</summary>
    public static SourceCatalogue CatalogueWithEarthIndex(int mosaicMaxLevel, EarthIndexCatalogue? tiles = null) => new([
        new Sentinel2MosaicSource(Sentinel2MosaicSource.DefaultInfo with { Tone = ReflectanceTone.Sentinel2Mosaic, MaxLevel = mosaicMaxLevel }),
        new EarthIndexSource(EarthIndexSource.DefaultInfo with { Tone = ReflectanceTone.EarthIndexV7, MinLevel = mosaicMaxLevel + 1 }, tiles),
    ]);

    public WaterRule Water { get; init; } = new();

    public string Name => Source10m == S2Source.EarthIndex ? EarthIndexLayerName : LayerName;
    public string CacheGroup => "worldcover";
    public int MinLevel => 5;
    public int MaxLevel => 12;
    public int Priority => 50;

    /// <summary>
    /// 1: section 10.4 (Landsat tone, no water). 2: Sentinel-2 tone, mosaic gain, water rule v1.
    /// 3: the coarse overview rule (<see cref="Resampler.ChooseFilterCoarse"/>).
    /// 5: water rule version 3 (stock land and depth: the photo kept where stock has land, a water fill where stock
    /// would show its own ground); with no stock map the rule is version 1 and the pages are version 3's. (4 was an
    /// interim test build.) The Earth Index layer has its own name (cache folder) and counts from 1 (3 with the stock map).
    /// </summary>
    public int BakeVersion => Recipe.Version(Recipe.Sentinel2, (Source10m == S2Source.EarthIndex ? 1 : 3) + (Water.RuleVersion == WaterRule.StockVersion ? 2 : 0));
    public int CodeVersion => Recipe.Sentinel2;

    public string Attribution => Source10m == S2Source.EarthIndex
        ? "Contains modified Copernicus Sentinel data (2020, 2025-2026): Sentinel-2 L2A 120 m mosaic (Sentinel Hub, CC-BY 4.0); Earth Index Imagery V7 by Earth Genome (CC-BY 4.0); ESA WorldCover 2021 10 m land cover map (ESA WorldCover consortium, CC-BY 4.0)"
        : "Contains modified Copernicus Sentinel data (2020, 2021): Sentinel-2 L2A 120 m mosaic (Sentinel Hub, CC-BY 4.0); ESA WorldCover 2021 S2 RGBNIR composite and 10 m land cover map (ESA WorldCover consortium, CC-BY 4.0)";

    public bool MayCover(PageKey key) => key.Level >= MinLevel && key.Level <= MaxLevel && _catalogue.ForLevel(key.Level) != null && InReach(key);

    /// <summary>
    /// Not wholly beyond the photos' latitudes (<see cref="WaterRule.Reaches"/>). Asked thousands of times a frame, so from
    /// the page's centre and half its diagonal, without trigonometry per corner.
    /// </summary>
    private static bool InReach(PageKey key)
    {
        if (key.Face < 4) return true; // the side faces end at 45 degrees
        double n = key.PagesPerEdge;
        double z = CubeMap.FaceUvToDirection(key.Face, (key.X + 0.5) / n, (key.Y + 0.5) / n).Z;
        double lat = Math.Asin(Math.Clamp(z, -1, 1)) * 180 / Math.PI, half = 90 / n; // a page is at most 2/n radians wide: 81/n degrees to its corner
        return lat + half > WaterRule.SouthLimit && lat - half < WaterRule.NorthLimit;
    }

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        var source = _catalogue.ForLevel(key.Level);
        if (source == null || key.Level < MinLevel || key.Level > MaxLevel) return null;
        var (factor, fill) = await Water.PageFieldsAsync(key, context.Open, ct);
        if (factor == null && fill == null) return null; // open water everywhere: the stock map and KSA's ocean show
        if (factor == null) return Finish(key, PageBaker.Encode(null, source.Info.Tone, null, fill, WaterRule.FillReflectance)); // fill only: no imagery read
        var baker = _bakers.GetValue(context, c => new PageBaker(c.Open));
        float[]? acc;
        if (source is EarthIndexSource ei)
        {
            // Overlapping tiles are weighted per texel, not averaged (EarthIndexBlend).
            var parts = await baker.ResampleEachAsync(key, ei, ct);
            var byUrl = ei.Catalogue.TilesFor(PageFootprint.LatLonBounds(key)).ToDictionary(t => t.Url, StringComparer.Ordinal);
            acc = EarthIndexBlend.Combine(key, parts, byUrl);
        }
        else
        {
            (acc, _) = await baker.ResampleAsync(key, source, ct);
        }
        return Finish(key, PageBaker.Encode(acc, source.Info.Tone, factor, fill, WaterRule.FillReflectance));
    }

    private static BakedPage? Finish(PageKey key, byte[]? rgba)
    {
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }
}

/// <summary>The 10 m Sentinel-2 source of the on-demand layer (mod.toml <c>s2Source</c>).</summary>
public enum S2Source
{
    /// <summary>ESA WorldCover 2021 S2 RGBNIR composite (default).</summary>
    WorldCover,

    /// <summary>Earth Genome's Earth Index Imagery V7, Aug 2025 to Aug 2026 (section 10.9).</summary>
    EarthIndex,
}

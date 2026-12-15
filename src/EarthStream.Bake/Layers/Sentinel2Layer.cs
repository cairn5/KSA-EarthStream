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
/// a few km offshore, the same at every level. Pages that are open water everywhere are "no data" without fetching
/// any imagery.</item>
/// </list>
/// No ladder colour matching between the two Sentinel-2 rungs yet (design §1b's 500 m rung): the switch at L8/L9 is
/// only the global gain.
/// </summary>
public sealed class Sentinel2Layer : IOnDemandLayer
{
    public const string LayerName = "ondemand_s2";

    private readonly SourceCatalogue _catalogue;
    private readonly ConditionalWeakTable<IBakeContext, PageBaker> _bakers = new();

    public Sentinel2Layer(SourceCatalogue? catalogue = null) => _catalogue = catalogue ?? DefaultCatalogue;

    /// <summary>The mosaic and WorldCover with the Sentinel-2 tones.</summary>
    public static SourceCatalogue DefaultCatalogue { get; } = Catalogue(8);

    /// <summary>The mosaic up to <paramref name="mosaicMaxLevel"/>, WorldCover above it, both with the Sentinel-2 tones.</summary>
    public static SourceCatalogue Catalogue(int mosaicMaxLevel) => new([
        new Sentinel2MosaicSource(Sentinel2MosaicSource.DefaultInfo with { Tone = ReflectanceTone.Sentinel2Mosaic, MaxLevel = mosaicMaxLevel }),
        new WorldCoverSource(WorldCoverSource.DefaultInfo with { Tone = ReflectanceTone.Sentinel2, MinLevel = mosaicMaxLevel + 1 }),
    ]);

    public WaterRule Water { get; } = new();

    public string Name => LayerName;
    public string CacheGroup => "worldcover";
    public int MinLevel => 5;
    public int MaxLevel => 12;
    public int Priority => 50;

    /// <summary>
    /// 1: section 10.4 (Landsat tone, no water). 2: Sentinel-2 tone, mosaic gain, water rule v1.
    /// 3: the coarse overview rule (<see cref="Resampler.ChooseFilterCoarse"/>).
    /// </summary>
    public int BakeVersion => 3;

    public string Attribution =>
        "Contains modified Copernicus Sentinel data (2020, 2021): Sentinel-2 L2A 120 m mosaic (Sentinel Hub, CC-BY 4.0); ESA WorldCover 2021 S2 RGBNIR composite and 10 m land cover map (ESA WorldCover consortium, CC-BY 4.0)";

    public bool MayCover(PageKey key) => key.Level >= MinLevel && key.Level <= MaxLevel && _catalogue.ForLevel(key.Level) != null;

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        var source = _catalogue.ForLevel(key.Level);
        if (source == null || key.Level < MinLevel || key.Level > MaxLevel) return null;
        var factor = await Water.PageFactorAsync(key, context.Open, ct).ConfigureAwait(false);
        if (factor == null) return null; // open water everywhere: the stock map and KSA's ocean show
        var baker = _bakers.GetValue(context, c => new PageBaker(c.Open));
        var (acc, _) = await baker.ResampleAsync(key, source, ct).ConfigureAwait(false);
        if (acc == null) return null;
        var rgba = PageBaker.Encode(acc, source.Info.Tone, factor);
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }
}

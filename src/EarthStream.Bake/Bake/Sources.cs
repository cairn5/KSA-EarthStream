using EarthStream.Bake.Geo;
using EarthStream.Core;

namespace EarthStream.Bake.Baking;

/// <summary>How a source's samples become linear light.</summary>
public enum SampleEncoding
{
    /// <summary>Integer surface reflectance: value x <see cref="RasterRequest.Scale"/> is linear reflectance. Toned later.</summary>
    Reflectance,

    /// <summary>8-bit sRGB-encoded colour (aerials): decoded with the sRGB curve; no tone.</summary>
    Srgb8,
}

/// <summary>
/// One raster grid a page reads: one multi-band file, or several single-band files on the same grid (the 120 m mosaic
/// has one file per band). Channel c (red, green, blue) is band <c>Bands[c]</c> (0-based) of <c>Files[c]</c> when there
/// are several files, else of <c>Files[0]</c>.
/// </summary>
/// <param name="Name">Identity for logs and results (a URL, or the URL prefix of a band-per-file grid).</param>
/// <param name="Files">URLs or paths, resolved by the baker's opener.</param>
/// <param name="Bands">0-based band index per output channel (3 entries).</param>
/// <param name="Encoding">How samples become linear values.</param>
/// <param name="Scale">Reflectance per count for <see cref="SampleEncoding.Reflectance"/>.</param>
public sealed record RasterRequest(string Name, IReadOnlyList<string> Files, IReadOnlyList<int> Bands, SampleEncoding Encoding, double Scale = 1e-4)
{
    /// <summary>Sample value that marks "no data" in any channel (alpha 0). Null: the file's own GDAL_NODATA, if any.</summary>
    public double? NoData { get; init; }

    /// <summary>When true, the file's GDAL_NODATA is ignored and every pixel inside the raster is data.</summary>
    public bool IgnoreFileNoData { get; init; }

    /// <summary>
    /// When true, a pixel is nodata only if every channel equals the nodata value (aerial fill is black in all bands;
    /// a single 0 channel is a dark shadow, not a hole). Default: any channel.
    /// </summary>
    public bool NoDataAllChannels { get; init; }

    /// <summary>CRS of the raster. Null: the file's own EPSG code.</summary>
    public int? Epsg { get; init; }

    /// <summary>
    /// 0-based band holding an alpha mask (NOAA ERI, LINZ): a pixel is data when it is above 0 there, whatever
    /// <see cref="NoData"/> says. Single-file rasters only. Null: no alpha band.
    /// </summary>
    public int? AlphaBand { get; init; }

    /// <summary>Datum shift from page lat/lon (WGS84) to the raster's datum: NAD83 or NZGD2000 sources.</summary>
    public DatumShift Shift { get; init; } = DatumShift.None;

    /// <summary>Decimal year of the imagery, for a time-dependent <see cref="Shift"/>.</summary>
    public double? Epoch { get; init; }
}

/// <summary>Catalogue record of one imagery source (design 10 §1b "Finding sources").</summary>
/// <param name="Name">Short id, e.g. "worldcover2021".</param>
/// <param name="MinLevel">Coarsest page level baked from this source.</param>
/// <param name="MaxLevel">Finest page level baked from this source.</param>
/// <param name="Priority">Higher wins when several sources cover a level.</param>
/// <param name="Attribution">Credit line shown to the player.</param>
/// <param name="Licence">Licence of the source data.</param>
public sealed record SourceInfo(string Name, int MinLevel, int MaxLevel, int Priority, string Attribution, string Licence)
{
    /// <summary>Tone for reflectance sources; null for sources that are already display colour (sRGB aerials).</summary>
    public ReflectanceTone? Tone { get; init; }

    /// <summary>Most sub-samples per texel axis when downsampling (resample.py's max_sub).</summary>
    public int MaxSub { get; init; } = 4;

    public bool CoversLevel(int level) => level >= MinLevel && level <= MaxLevel;
}

/// <summary>An imagery source: which rasters a page needs. Implementations are immutable and thread-safe.</summary>
public interface IImagerySource
{
    SourceInfo Info { get; }

    /// <summary>
    /// The rasters that may cover the page (gutter included). A file that turns out not to exist (404) is no data
    /// there (open sea for the 1° tiles), and one that does not reach the page simply contributes nothing.
    /// Empty when the level is outside <see cref="SourceInfo.MinLevel"/>..<see cref="SourceInfo.MaxLevel"/>.
    /// </summary>
    IReadOnlyList<RasterRequest> RastersFor(PageKey key);
}

/// <summary>
/// ESA WorldCover 2021 Sentinel-2 RGBNIR composite (design 10 §1): 1° x 1° tiles named by their south-west corner, in
/// folders by latitude, EPSG:4326, uint16 B04, B03, B02, B08 pixel-interleaved, nodata 0, band scale 0.0001
/// (reflectance x 10000; read from the files' metadata, 14 Dec). Missing tiles (404) are ocean.
/// </summary>
public sealed class WorldCoverSource : IImagerySource
{
    public const string UrlRoot = "https://esa-worldcover-s2.s3.eu-central-1.amazonaws.com/rgbnir/2021/";

    public static SourceInfo DefaultInfo { get; } = new("worldcover2021", 9, 12, 20,
        "ESA WorldCover project 2021 / Contains modified Copernicus Sentinel data (2021) processed by ESA WorldCover consortium",
        "CC-BY-4.0") { Tone = ReflectanceTone.GulfLandsat202507 };

    public WorldCoverSource(SourceInfo? info = null) => Info = info ?? DefaultInfo;

    public SourceInfo Info { get; }

    /// <summary>URL of the tile whose south-west corner is (lat, lon), whole degrees; lon is wrapped to [-180, 180).</summary>
    public static string TileUrl(int lat, int lon)
    {
        lon = ((lon + 180) % 360 + 360) % 360 - 180;
        string ns = lat >= 0 ? "N" : "S", ew = lon >= 0 ? "E" : "W";
        string la = $"{ns}{Math.Abs(lat):00}";
        return $"{UrlRoot}{la}/ESA_WorldCover_10m_2021_v200_{la}{ew}{Math.Abs(lon):000}_S2RGBNIR.tif";
    }

    public IReadOnlyList<RasterRequest> RastersFor(PageKey key)
    {
        if (!Info.CoversLevel(key.Level)) return [];
        var b = PageFootprint.LatLonBounds(key);
        var list = new List<RasterRequest>();
        for (int la = (int)Math.Floor(b.LatMin); la <= (int)Math.Floor(b.LatMax); la++)
        {
            if (la < -90 || la > 89) continue;
            for (int lo = (int)Math.Floor(b.LonMin); lo <= (int)Math.Floor(b.LonMax); lo++)
            {
                string url = TileUrl(la, lo);
                list.Add(new RasterRequest(url, [url], [0, 1, 2], SampleEncoding.Reflectance, 1e-4) { Epsg = 4326 });
            }
        }
        return list;
    }
}

/// <summary>
/// Sentinel-2 L2A 120 m mosaic on AWS (design 10 §1): one COG per UTM zone, MGRS latitude band and spectral band,
/// <c>&lt;root&gt;/&lt;period&gt;/&lt;zone:00&gt;&lt;band&gt;/B04.tif</c>, UTM on WGS84 (EPSG from each file), uint16, nodata 0,
/// reflectance x 10000: not stated in the files' metadata or the bucket's readme.html; it is the Sentinel-2 L2A
/// convention for 2020 data (before the 2022 offset) and the values agree in magnitude with WorldCover's (at Starbase
/// the mosaic is about 1.5x brighter, July 2020 against a 2021 median). Northern bands (N..X) from the period starting
/// 2020-07-12, southern (C..M) from 2020-01-11: both periods listed live on 14 Dec, 648 zone-band folders each, both
/// hemispheres, no X band (nothing above 72 N). A page across a zone or band edge reads several
/// grids, each in its own projection; where they overlap the coverage-weighted mean blends them.
/// </summary>
public sealed class Sentinel2MosaicSource : IImagerySource
{
    public const string UrlRoot = "https://sentinel-s2-l2a-mosaic-120.s3.amazonaws.com/";
    public const string NorthPeriod = "2020/7/12";
    public const string SouthPeriod = "2020/1/11";
    /// <summary>MGRS latitude bands, 8° each from 80 S; X is 72..84 N.</summary>
    public const string Bands = "CDEFGHJKLMNPQRSTUVWX";

    public static SourceInfo DefaultInfo { get; } = new("s2mosaic120", 5, 8, 10,
        "Sentinel-2 L2A 120m Mosaic by Sinergise / Sentinel Hub, contains modified Copernicus Sentinel data 2020",
        "CC-BY-4.0") { Tone = ReflectanceTone.GulfLandsat202507 };

    public Sentinel2MosaicSource(SourceInfo? info = null) => Info = info ?? DefaultInfo;

    public SourceInfo Info { get; }

    public static int BandIndex(double lat) => Math.Clamp((int)Math.Floor((lat + 80.0) / 8.0), 0, Bands.Length - 1);

    /// <summary>The grid cells (period, "14R") under a lat/lon box, including the Norway (32V) and Svalbard (X) zone exceptions.</summary>
    public static IReadOnlyList<(string Period, string Cell)> Cells(double latMin, double latMax, double lonMin, double lonMax)
    {
        var cells = new List<(string, string)>();
        for (int bi = BandIndex(Math.Max(latMin, -80.0)); bi <= BandIndex(Math.Min(latMax, 84.0)); bi++)
        {
            char band = Bands[bi];
            var zones = new SortedSet<int>();
            for (int k = (int)Math.Floor((lonMin + 180.0) / 6.0); k <= (int)Math.Floor((lonMax + 180.0) / 6.0); k++)
                zones.Add(((k % 60) + 60) % 60 + 1);
            if (band == 'V' && lonMax >= 0.0 && lonMin < 12.0) { zones.Add(31); zones.Add(32); }
            if (band == 'X' && lonMax >= 0.0 && lonMin < 42.0) { zones.Add(31); zones.Add(33); zones.Add(35); zones.Add(37); }
            string period = band >= 'N' ? NorthPeriod : SouthPeriod;
            foreach (int z in zones) cells.Add((period, $"{z:00}{band}"));
        }
        return cells;
    }

    public static IReadOnlyList<string> BandUrls(string period, string cell) =>
        [$"{UrlRoot}{period}/{cell}/B04.tif", $"{UrlRoot}{period}/{cell}/B03.tif", $"{UrlRoot}{period}/{cell}/B02.tif"];

    public IReadOnlyList<RasterRequest> RastersFor(PageKey key)
    {
        if (!Info.CoversLevel(key.Level)) return [];
        var b = PageFootprint.LatLonBounds(key);
        return Cells(b.LatMin, b.LatMax, b.LonMin, b.LonMax)
            .Select(c => new RasterRequest($"{UrlRoot}{c.Period}/{c.Cell}", BandUrls(c.Period, c.Cell), [0, 0, 0], SampleEncoding.Reflectance, 1e-4))
            .ToList();
    }
}

/// <summary>
/// One COG (local path or URL) with an explicit CRS and datum shift: NOAA and NAIP aerials later (design 10 §1b), and
/// tests. Every page in the level range gets the raster; pages it does not reach come out empty.
/// </summary>
public sealed class SingleCogSource(SourceInfo info, RasterRequest raster) : IImagerySource
{
    public SourceInfo Info { get; } = info;
    public RasterRequest Raster { get; } = raster;

    public IReadOnlyList<RasterRequest> RastersFor(PageKey key) => Info.CoversLevel(key.Level) ? [Raster] : [];
}

/// <summary>
/// The source catalogue: which source bakes which level (design 10 §1b, "The ladder of detail"). Data-driven: a list
/// of sources, each with its level range and priority.
/// </summary>
public sealed class SourceCatalogue(IReadOnlyList<IImagerySource> sources)
{
    public IReadOnlyList<IImagerySource> Sources { get; } = sources;

    /// <summary>L5..L8 from the 120 m mosaic, L9..L12 from WorldCover.</summary>
    public static SourceCatalogue Default { get; } = new([new Sentinel2MosaicSource(), new WorldCoverSource()]);

    /// <summary>The highest-priority source whose level range holds <paramref name="level"/>, or null.</summary>
    public IImagerySource? ForLevel(int level)
    {
        // Asked for every page the camera wants, many times a second: no query objects.
        IImagerySource? best = null;
        for (int i = 0; i < Sources.Count; i++)
            if (Sources[i].Info.CoversLevel(level) && (best == null || Sources[i].Info.Priority > best.Info.Priority)) best = Sources[i];
        return best;
    }
}

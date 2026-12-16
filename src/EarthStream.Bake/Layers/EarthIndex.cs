using System.Collections.Frozen;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Sentinel-2 MGRS tile ids (the 100 km squares of the Military Grid Reference System, as the Sentinel-2 tiling grid
/// names them), decoded to their UTM square. Only what the Earth Index layer needs: id to (zone, hemisphere, square
/// corner); no lat/lon to MGRS conversion.
/// </summary>
public static class Mgrs
{
    /// <summary>Latitude bands, 8 degrees each from 80 S (X is 72..84 N).</summary>
    public const string BandLetters = "CDEFGHJKLMNPQRSTUVWX";

    private static readonly string[] ColumnSets = ["ABCDEFGH", "JKLMNPQR", "STUVWXYZ"];
    private const string RowLetters = "ABCDEFGHJKLMNPQRSTUV";

    /// <summary>A decoded 100 km square: UTM zone, hemisphere, and the square's south-west corner (northing with the
    /// southern false northing of 10,000 km in the south).</summary>
    public readonly record struct Square(int Zone, bool South, int Easting, int Northing)
    {
        /// <summary>EPSG code of the WGS 84 UTM zone.</summary>
        public int Epsg => (South ? 32700 : 32600) + Zone;
    }

    /// <summary>Decodes a five-character id such as "14RPP". Throws on a malformed id.</summary>
    public static Square Decode(string id)
    {
        if (id.Length != 5 || !char.IsDigit(id[0]) || !char.IsDigit(id[1]))
            throw new FormatException($"not an MGRS tile id: '{id}'");
        int zone = (id[0] - '0') * 10 + (id[1] - '0');
        int bi = BandLetters.IndexOf(id[2]);
        int ci = ColumnSets[(zone - 1) % 3].IndexOf(id[3]);
        int ri = RowLetters.IndexOf(id[4]);
        if (zone is < 1 or > 60 || bi < 0 || ci < 0 || ri < 0)
            throw new FormatException($"not an MGRS tile id: '{id}'");
        int easting = (ci + 1) * 100_000;
        int r = ((ri - (zone % 2 == 0 ? 5 : 0)) % 20 + 20) % 20;
        bool south = bi < BandLetters.IndexOf('N');
        // The northing repeats every 2,000 km; the band (8 degrees, under 900 km) picks the cycle: the one whose square
        // centre is nearest the band's centre on the central meridian.
        double centreLat = bi == BandLetters.Length - 1 ? 78.0 : -76.0 + 8.0 * bi;
        double nc = Crs.FromEpsg((south ? 32700 : 32600) + zone).Forward(centreLat, UtmCrs.CentralMeridian(zone)).Y;
        double k = Math.Round((nc - 50_000.0 - r * 100_000.0) / 2_000_000.0);
        int northing = (int)(r * 100_000 + k * 2_000_000);
        return new Square(zone, south, easting, northing);
    }

    /// <summary>
    /// The longitude range of a zone (degrees), with the Norway (31V, 32V) and Svalbard (X band) exceptions, for the
    /// band of <paramref name="bandLetter"/>.
    /// </summary>
    public static (double West, double East) ZoneLongitudes(int zone, char bandLetter)
    {
        if (bandLetter == 'V' && zone == 31) return (0, 3);
        if (bandLetter == 'V' && zone == 32) return (3, 12);
        if (bandLetter == 'X')
        {
            switch (zone)
            {
                case 31: return (0, 9);
                case 33: return (9, 21);
                case 35: return (21, 33);
                case 37: return (33, 42);
            }
        }
        double w = -180.0 + 6.0 * (zone - 1);
        return (w, w + 6.0);
    }
}

/// <summary>One Earth Index tile: its id, square, and TCI URL.</summary>
public sealed record EarthIndexTile(string Id, Mgrs.Square Square, string Url)
{
    /// <summary>Nominal extent in its UTM zone (metres): Sentinel-2 tiles start at the square's west edge and its north
    /// edge and run 109.8 km east and south (checked on 25 tiles: within 40 m).</summary>
    public (double EMin, double EMax, double NMin, double NMax) Box =>
        (Square.Easting, Square.Easting + EarthIndexCatalogue.TileMetres, Square.Northing + 100_000.0 - EarthIndexCatalogue.TileMetres, Square.Northing + 100_000.0);
}

/// <summary>
/// The Earth Index Imagery V7 tiles (design 10 §1, section 10.9): the compiled list of every MGRS tile folder on
/// source.coop (<c>tools/baker/earthindex_catalogue.py</c>), indexed by UTM zone and square, so the tiles under a page
/// are found with no network and a page never asks for a tile that does not exist.
/// </summary>
public sealed class EarthIndexCatalogue
{
    public const string UrlRoot = "https://data.source.coop/earthgenome/earthindeximagery-v7/";

    /// <summary>Sentinel-2 tile size: 10,980 pixels of 10 m.</summary>
    public const double TileMetres = 109_800.0;

    private readonly FrozenDictionary<(int Zone, bool South, int E, int N), EarthIndexTile[]> _bySquare;

    public EarthIndexCatalogue(IEnumerable<string> ids, string period)
    {
        var map = new Dictionary<(int, bool, int, int), List<EarthIndexTile>>();
        int count = 0;
        foreach (string id in ids)
        {
            var sq = Mgrs.Decode(id);
            var tile = new EarthIndexTile(id, sq, $"{UrlRoot}{id}_{period}/TCI.tif");
            var key = (sq.Zone, sq.South, sq.Easting / 100_000, (int)Math.Floor(sq.Northing / 100_000.0));
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(tile);
            count++;
        }
        Count = count;
        _bySquare = map.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToArray());
    }

    /// <summary>The V7 list compiled into the mod (17,849 tiles, 2025-08-16 to 2026-08-16).</summary>
    public static EarthIndexCatalogue Default => _default.Value;

    private static readonly Lazy<EarthIndexCatalogue> _default = new(() =>
    {
        string s = EarthIndexCatalogueData.Tiles;
        var ids = new string[s.Length / 5];
        for (int i = 0; i < ids.Length; i++) ids[i] = s.Substring(i * 5, 5);
        return new EarthIndexCatalogue(ids, EarthIndexCatalogueData.Period);
    });

    public int Count { get; }

    /// <summary>True if the tile exists in the list.</summary>
    public bool Contains(string id)
    {
        var sq = Mgrs.Decode(id);
        return _bySquare.TryGetValue((sq.Zone, sq.South, sq.Easting / 100_000, (int)Math.Floor(sq.Northing / 100_000.0)), out var t)
            && t.Any(x => x.Id == id);
    }

    /// <summary>
    /// The tiles whose nominal extent (plus 500 m) meets the lat/lon box, in the zones of the box and one either side.
    /// The box is sampled on a 9 x 9 grid of its edges and inside, projected into each zone. Sorted by id.
    /// </summary>
    public IReadOnlyList<EarthIndexTile> TilesFor(LatLonBox b)
    {
        if (b.LatMax < -80.0 || b.LatMin > 84.0) return [];
        double latMin = Math.Max(b.LatMin, -80.0), latMax = Math.Min(b.LatMax, 84.0);
        // Pages of the levels this source serves are a few km wide; a box wider than a zone is not one of them.
        if (b.LonMax - b.LonMin > 6.0) return [];
        int zw = ZoneOf(b.LonMin), ze = ZoneOf(b.LonMax);
        var zones = new SortedSet<int>();
        int span = ((ze - zw) % 60 + 60) % 60;
        for (int k = -1; k <= span + 1; k++)
            zones.Add(((zw - 1 + k) % 60 + 60) % 60 + 1);
        const int n = 9;
        const double margin = 500.0;
        var found = new Dictionary<string, EarthIndexTile>();
        foreach (int zone in zones)
        {
            foreach (bool south in new[] { false, true })
            {
                if (!south && latMax < -1.0) continue;
                if (south && latMin > 1.0) continue;
                var crs = Crs.FromEpsg((south ? 32700 : 32600) + zone);
                double eMin = double.MaxValue, eMax = double.MinValue, nMin = double.MaxValue, nMax = double.MinValue;
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        double lat = latMin + (latMax - latMin) * j / (n - 1);
                        double lon = b.LonMin + (b.LonMax - b.LonMin) * i / (n - 1);
                        var (x, y) = crs.Forward(lat, lon);
                        eMin = Math.Min(eMin, x); eMax = Math.Max(eMax, x);
                        nMin = Math.Min(nMin, y); nMax = Math.Max(nMax, y);
                    }
                if (!double.IsFinite(eMin) || !double.IsFinite(nMin)) continue;
                eMin -= margin; eMax += margin; nMin -= margin; nMax += margin;
                for (int ec = (int)Math.Floor((eMin - TileMetres) / 100_000.0); ec <= (int)Math.Floor(eMax / 100_000.0); ec++)
                {
                    if (ec < 0 || ec > 9) continue;
                    for (int nc = (int)Math.Floor(nMin / 100_000.0) - 1; nc <= (int)Math.Floor((nMax + TileMetres - 100_000.0) / 100_000.0) + 1; nc++)
                    {
                        if (!_bySquare.TryGetValue((zone, south, ec, nc), out var tiles)) continue;
                        foreach (var t in tiles)
                        {
                            var (te0, te1, tn0, tn1) = t.Box;
                            if (te1 < eMin || te0 > eMax || tn1 < nMin || tn0 > nMax) continue;
                            found.TryAdd(t.Id, t);
                        }
                    }
                }
            }
        }
        return found.Values.OrderBy(t => t.Id, StringComparer.Ordinal).ToList();
    }

    private static int ZoneOf(double lon)
    {
        double l = PageFootprint.Wrap180(lon);
        return Math.Clamp((int)Math.Floor((l + 180.0) / 6.0) + 1, 1, 60);
    }
}

/// <summary>
/// Earth Index Imagery V7 (Earth Genome, CC-BY 4.0; design 10 §1, section 10.9) as a Sentinel-2 10 m source: a
/// cloud-masked medoid composite of Sentinel-2 L2A Collection 1 scenes, 16 August 2025 to 16 August 2026, one COG per
/// MGRS tile (10,980 px of 10 m, UTM on WGS 84, 512 px blocks, DEFLATE, overviews /2 /4 /8).
/// <para><b>TCI is linear, not sRGB.</b> Checked on 14RPP against the same tile's B04/B03/B02 (uint16 with the L2A
/// offset of +1000): TCI = clamp((DN - 1000) / 3000 x 255), i.e. reflectance / 0.3 x 255 (binned means 46.8, 89.1,
/// 131.0, 173.6 at reflectance 0.055, 0.105, 0.155, 0.205 against 46.8, 89.3, 131.8, 174.3 predicted). So the samples
/// are read as reflectance with a scale of 0.3 / 255 and get the same Sentinel-2 tone as WorldCover (and a per-band
/// gain fitted by <c>tools/baker/eitone.py</c>). Reflectance above 0.3 is clipped in the file (bright sand, snow, roofs).</para>
/// <para>Nodata is 0 in all three channels.</para>
/// </summary>
public sealed class EarthIndexSource(SourceInfo? info = null, EarthIndexCatalogue? catalogue = null) : IImagerySource
{
    /// <summary>Reflectance per TCI count (reflectance 0.3 = 255).</summary>
    public const double TciScale = 0.3 / 255.0;

    public static SourceInfo DefaultInfo { get; } = new("earthindex_v7", 9, 12, 20,
        "Earth Index Imagery V7 (Earth Genome, CC-BY 4.0), derived from Copernicus Sentinel-2 data (2025-2026)",
        "CC-BY-4.0") { Tone = ReflectanceTone.Sentinel2 };

    public SourceInfo Info { get; } = info ?? DefaultInfo;

    public EarthIndexCatalogue Catalogue { get; } = catalogue ?? EarthIndexCatalogue.Default;

    public IReadOnlyList<RasterRequest> RastersFor(PageKey key)
    {
        if (!Info.CoversLevel(key.Level)) return [];
        return Catalogue.TilesFor(PageFootprint.LatLonBounds(key)).Select(Request).ToList();
    }

    public static RasterRequest Request(EarthIndexTile t) =>
        new(t.Url, [t.Url], [0, 1, 2], SampleEncoding.Reflectance, TciScale)
        {
            Epsg = t.Square.Epsg, NoData = 0, IgnoreFileNoData = true, NoDataAllChannels = true,
        };
}

/// <summary>
/// How overlapping Earth Index tiles are combined (section 10.9). Each tile is its own medoid composite, so where tiles
/// overlap their pixels differ (14RPP against 14RPQ in their 9.8 km overlap: mean |difference| 18 of 255, 0.5 % equal;
/// against 14RNP: 21 of 255, red means 108 and 139). A plain mean (PageBaker's rule) would put a step at both edges
/// of every overlap; picking one tile a step in the middle. Instead every tile gets a per-texel weight that depends
/// only on ground position, so pages baked apart meet without seams:
/// <list type="bullet">
/// <item><b>edge ramp</b>: smoothstep from 0 at the tile's edge to 1 at <see cref="EdgeRampM"/> inside, so two tiles of
/// one zone cross-fade across their 9.8 km overlap;</item>
/// <item><b>home zone</b>: 1 inside the tile's UTM zone, falling to 0 over <see cref="ZoneRampM"/> outside it, so
/// across a zone boundary (where tiles of the two zones overlap by tens of km) each side shows its own zone's tile,
/// cross-faded over about 10 km at the boundary.</item>
/// </list>
/// Weights have a floor of 1e-3, so a tile alone still shows wherever it has data. Colour is the weighted mean of the
/// tiles' straight colour (weights times their coverage), alpha the largest coverage.
/// </summary>
public static class EarthIndexBlend
{
    public const double EdgeRampM = 9500.0;
    public const double ZoneRampM = 5000.0;
    private const float Floor = 1e-3f;

    /// <summary>Combines the tiles of a page into one premultiplied sum for PageBaker.Encode; null when none has data.</summary>
    public static float[]? Combine(PageKey key, IReadOnlyList<RasterResample> tiles, IReadOnlyDictionary<string, EarthIndexTile> byUrl)
    {
        const int size = PageLayout.PageSize, n = size * size;
        var live = tiles.Where(t => t.Image != null && t.Mapping != null).ToList();
        if (live.Count == 0) return null;
        if (live.Count == 1) return live[0].Image;
        var (lat, lon) = GroundFields.LatLon(key, 1);
        var (i0, f) = PageMapping.SampleIndex(1);
        var wsum = new float[n * 4];   // Σ w P (rgb), Σ w a
        var amax = new float[n];
        foreach (var t in live)
        {
            var img = t.Image!;
            var m = t.Mapping!;
            byUrl.TryGetValue(t.Request.Name, out var tile);
            (double W, double E)? zoneLon = tile == null ? null : Mgrs.ZoneLongitudes(tile.Square.Zone, tile.Id[2]);
            double pixelM = tile == null ? 10.0 : EarthIndexCatalogue.TileMetres / Math.Max(t.Width, 1);
            for (int ty = 0; ty < size; ty++)
            {
                for (int tx = 0; tx < size; tx++)
                {
                    int ti = ty * size + tx;
                    float a = img[ti * 4 + 3];
                    if (a <= 0f) continue;
                    double col = RasterMapping.Interpolate(m.Col, i0[ty], f[ty], i0[tx], f[tx]);
                    double row = RasterMapping.Interpolate(m.Row, i0[ty], f[ty], i0[tx], f[tx]);
                    double dEdge = Math.Min(Math.Min(col, t.Width - col), Math.Min(row, t.Height - row)) * pixelM;
                    float w = Math.Max(Floor, GroundFields.Smoothstep(0.0, EdgeRampM, dEdge));
                    if (zoneLon is { } zl)
                    {
                        double lo = lon[ti];
                        double c = 0.5 * (zl.W + zl.E);
                        lo = PageFootprint.Wrap180(lo - c) + c;
                        double outDeg = Math.Max(0.0, Math.Max(zl.W - lo, lo - zl.E));
                        double outM = outDeg * GroundFields.MetresPerDegree * Math.Cos(lat[ti] * Math.PI / 180.0);
                        w *= Math.Max(Floor, 1f - GroundFields.Smoothstep(0.0, ZoneRampM, outM));
                    }
                    for (int c = 0; c < 4; c++) wsum[ti * 4 + c] += w * img[ti * 4 + c];
                    amax[ti] = Math.Max(amax[ti], a);
                }
            }
        }
        var outp = new float[n * 4];
        for (int ti = 0; ti < n; ti++)
        {
            float wa = wsum[ti * 4 + 3];
            if (wa <= 0f) continue;
            float alpha = Math.Min(amax[ti], 1f);
            for (int c = 0; c < 3; c++) outp[ti * 4 + c] = wsum[ti * 4 + c] / wa * alpha;
            outp[ti * 4 + 3] = alpha;
        }
        return outp;
    }
}

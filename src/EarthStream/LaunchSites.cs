using EarthStream.Core.Buildings;
using EarthStream.Core.Sites;

namespace EarthStream;

/// <summary>The pads and floodlights of the launch sites (the mod's Sites folder, then the data root), read once. Any thread.</summary>
internal static class LaunchSites
{
    private static Lazy<IReadOnlyList<SitePads>> _sites = new(() => []);

    public static void Configure(IReadOnlyList<string> siteRoots)
    {
        _sites = new(() => SitePads.Find(siteRoots, m => Log.Warning("Launch site pads left out: " + m)));
        _pieces = new(() => Pieces(_sites.Value));
    }

    public static IEnumerable<EarthStream.Core.Props.Landmark> WaterTowers => _sites.Value.SelectMany(s => s.WaterTowers);
    public static IEnumerable<SiteLight> Lights => _sites.Value.SelectMany(s => s.Lights);
    public static IEnumerable<SitePad> Pads => _sites.Value.SelectMany(s => s.Pads);
    public static IEnumerable<EarthStream.Core.Props.CarPark> Parks => _sites.Value.SelectMany(s => s.Parks);
    public static IEnumerable<EarthStream.Core.Props.PlacedProp> Props => _sites.Value.SelectMany(s => s.Props);

    /// <summary>The fences in pieces of at most 30 m, each drawn with the block its middle lies in.</summary>
    public static IReadOnlyList<IReadOnlyList<LatLon>> FencePieces => _pieces.Value;

    private static Lazy<IReadOnlyList<IReadOnlyList<LatLon>>> _pieces = new(() => []);

    private static IReadOnlyList<IReadOnlyList<LatLon>> Pieces(IReadOnlyList<SitePads> sites)
    {
        var pieces = new List<IReadOnlyList<LatLon>>();
        foreach (var line in sites.SelectMany(s => s.Fences))
            for (int i = 0; i + 1 < line.Count; i++)
            {
                LatLon a = line[i], b = line[i + 1];
                double east = (b.Lon - a.Lon) * 111_320 * Math.Cos(a.Lat * Math.PI / 180), north = (b.Lat - a.Lat) * 111_320;
                int n = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(east * east + north * north) / 30));
                for (int k = 0; k < n; k++)
                    pieces.Add([new LatLon(a.Lat + (b.Lat - a.Lat) * k / n, a.Lon + (b.Lon - a.Lon) * k / n),
                                new LatLon(a.Lat + (b.Lat - a.Lat) * (k + 1) / n, a.Lon + (b.Lon - a.Lon) * (k + 1) / n)]);
            }
        return pieces;
    }
}

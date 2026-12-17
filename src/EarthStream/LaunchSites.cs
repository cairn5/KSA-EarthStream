using EarthStream.Core.Sites;

namespace EarthStream;

/// <summary>The pads and floodlights of the launch sites under the data root, read once. Any thread.</summary>
internal static class LaunchSites
{
    private static Lazy<IReadOnlyList<SitePads>> _sites = new(() => []);

    public static void Configure(string dataRoot) => _sites = new(() => SitePads.Find(dataRoot, m => Log.Warning("Launch site pads left out: " + m)));

    public static IEnumerable<SiteLight> Lights => _sites.Value.SelectMany(s => s.Lights);
    public static IEnumerable<SitePad> Pads => _sites.Value.SelectMany(s => s.Pads);
}

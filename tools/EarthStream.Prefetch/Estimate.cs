using System.Globalization;
using System.Text;

namespace EarthStream.Prefetch;

/// <summary>
/// Byte estimates for a plan. Network figures are the measured MB fetched per page from the review notes (design 10
/// section 4 "Overview choice" and docs/reviews/step2-code-review.md "Performance pass"; Geneva 3 x 3 pages, each range
/// counted once). Over a whole area the figure is an upper bound: WorldCover blocks (1024 px) and water chunks (1 degree) are
/// shared by neighbouring pages. Disk figures are mean page file sizes seen in the game's cache (S2 L5 117 KB, L8 175 KB,
/// L9 140 KB, L10 190 KB).
/// </summary>
public static class Estimate
{
    /// <summary>Sentinel-2 MB fetched per page by level.</summary>
    public static double S2NetworkMb(int level) => level switch
    {
        <= 5 => 2.1,
        6 or 7 => 0.6,
        8 => 0.54,
        9 => 1.45,
        10 => 1.43,
        11 => 0.92,
        _ => 1.22,
    };

    /// <summary>Aerial MB fetched per page: not measured (no cold aerial run was timed); this is a placeholder of the same order as Sentinel-2 L11-L12.</summary>
    public const double AerialNetworkMbUnmeasured = 1.0;

    public const double S2DiskKb = 150;
    public const double AerialDiskKbUnmeasured = 200;

    /// <summary>
    /// Canopy (vegetation) MB per L13 page: the canopy files are stored a row per strip, so a page reads its ~1000
    /// full-width rows (about 2 KB each, compressed); pages side by side in one tile share them (the range cache).
    /// Measured 15 Dec: 14 pages round LC-39A fetched 14.0 MB, 21 round SLC-4E 14.7 MB; 35 pages took 0.34 MB on disk.
    /// </summary>
    public const double VegetationNetworkMb = 1.0;

    public const double VegetationDiskKb = 12;

    public static double NetworkMb(string layerName, int level) => layerName switch
    {
        "ondemand_aerial" => AerialNetworkMbUnmeasured,
        "ondemand_vegetation" => VegetationNetworkMb,
        _ => S2NetworkMb(level),
    };

    public static double DiskBytes(string layerName) => layerName switch
    {
        "ondemand_aerial" => AerialDiskKbUnmeasured,
        "ondemand_vegetation" => VegetationDiskKb,
        _ => S2DiskKb,
    } * 1024;

    /// <summary>Per-level counts and estimates, plus a total; also the warning text when the pages would not fit the cap.</summary>
    public static string Report(IReadOnlyList<PlanLayer> layers, IReadOnlyList<PlanEntry> plan, Func<PlanEntry, bool>? alreadyCached,
        long capBytes, long currentBytes, out bool exceedsCap, out double totalNetworkMb, out double totalDiskMb)
    {
        var sb = new StringBuilder();
        var ci = CultureInfo.InvariantCulture;
        totalNetworkMb = 0;
        double diskBytes = 0;
        sb.AppendLine("layer              level     pages   cached   to bake   est. fetch MB   est. disk MB");
        foreach (var g in plan.GroupBy(e => (e.Layer, e.Key.Level)).OrderBy(g => g.Key.Level).ThenBy(g => g.Key.Layer))
        {
            string name = layers[g.Key.Layer].Name;
            int pages = g.Count();
            int cached = alreadyCached == null ? 0 : g.Count(alreadyCached);
            int todo = pages - cached;
            double net = todo * NetworkMb(name, g.Key.Level);
            double disk = todo * DiskBytes(name);
            totalNetworkMb += net;
            diskBytes += disk;
            sb.AppendLine(string.Create(ci, $"{name,-18} L{g.Key.Level,-4} {pages,9} {cached,8} {todo,9} {net,15:F1} {disk / 1048576.0,14:F1}"));
        }
        int total = plan.Count;
        int totalCached = alreadyCached == null ? 0 : plan.Count(alreadyCached);
        totalDiskMb = diskBytes / 1048576.0;
        sb.AppendLine(string.Create(ci, $"{"total",-18} {"",-5} {total,9} {totalCached,8} {total - totalCached,9} {totalNetworkMb,15:F1} {totalDiskMb,14:F1}"));
        exceedsCap = currentBytes + diskBytes > capBytes;
        if (exceedsCap)
        {
            sb.AppendLine(string.Create(ci, $"WARNING: about {totalDiskMb:F0} MB of new pages on top of {currentBytes / 1048576.0:F0} MB already cached exceeds the cache cap of {capBytes / 1048576.0:F0} MB."));
            sb.AppendLine("The cache evicts its least recently used pages when full, so the run stops when the cap is reached; raise cacheMaxGB (mod.toml or --cache-max-gb) or shrink the request.");
        }
        return sb.ToString();
    }
}

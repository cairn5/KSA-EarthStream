using System.Globalization;
using System.Text;

namespace EarthStream.Prefetch;

/// <summary>Pages and bytes of one layer at one level, as found on disk.</summary>
public sealed record LevelStat(string Layer, int Level, int Pages, int NoData, long Bytes);

/// <summary>
/// Reads a cache folder without taking its lock (status and dry-run must work while the game runs): a walk of
/// <c>&lt;root&gt;\pages\&lt;layer&gt;\f&lt;face&gt;\L&lt;level&gt;\...</c> and of <c>&lt;root&gt;\net\&lt;group&gt;</c>.
/// </summary>
public static class CacheInspector
{
    public static List<LevelStat> Scan(string root)
    {
        var result = new List<LevelStat>();
        string pages = Path.Combine(root, "pages");
        if (!Directory.Exists(pages)) return result;
        foreach (string layerDir in Directory.EnumerateDirectories(pages))
        {
            string layer = Path.GetFileName(layerDir);
            var perLevel = new SortedDictionary<int, (int Pages, int NoData, long Bytes)>();
            foreach (string faceDir in Directory.EnumerateDirectories(layerDir, "f*"))
                foreach (string levelDir in Directory.EnumerateDirectories(faceDir, "L*"))
                {
                    if (!int.TryParse(Path.GetFileName(levelDir).AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int level)) continue;
                    perLevel.TryGetValue(level, out var acc);
                    foreach (var f in new DirectoryInfo(levelDir).EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        if (f.Extension.Equals(".espg", StringComparison.OrdinalIgnoreCase)) { acc.Pages++; acc.Bytes += f.Length; }
                        else if (f.Extension.Equals(".nodata", StringComparison.OrdinalIgnoreCase)) { acc.NoData++; acc.Bytes += f.Length; }
                    }
                    perLevel[level] = acc;
                }
            foreach (var (level, a) in perLevel) result.Add(new LevelStat(layer, level, a.Pages, a.NoData, a.Bytes));
        }
        return result;
    }

    /// <summary>Bytes of fetched blocks and headers per group (<c>net\&lt;group&gt;</c>).</summary>
    public static Dictionary<string, long> NetBytes(string root)
    {
        var result = new Dictionary<string, long>();
        string net = Path.Combine(root, "net");
        if (!Directory.Exists(net)) return result;
        foreach (string dir in Directory.EnumerateDirectories(net))
            result[Path.GetFileName(dir)] = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        return result;
    }

    /// <summary>True if another process holds the cache lock now. Opens the lock file with shared access, so it never takes the lock.</summary>
    public static bool IsLocked(string root)
    {
        string path = Path.Combine(root, "cache.lock");
        if (!File.Exists(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    public static string FormatStatus(string root, List<LevelStat> stats, Dictionary<string, long> net, bool locked, double capGb)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"cache root: {root}{(locked ? "  (in use by another EarthStream process right now)" : "")}");
        if (stats.Count == 0) sb.AppendLine("no pages cached");
        string? last = null;
        foreach (var s in stats)
        {
            if (s.Layer != last)
            {
                var l = stats.Where(x => x.Layer == s.Layer).ToList();
                sb.AppendLine(string.Create(ci, $"{s.Layer}: {l.Sum(x => x.Pages)} pages, {l.Sum(x => x.NoData)} no-data markers, {l.Sum(x => x.Bytes) / 1048576.0:F1} MB"));
                last = s.Layer;
            }
            sb.AppendLine(string.Create(ci, $"  L{s.Level,-3} {s.Pages,9} pages {s.NoData,8} no-data {s.Bytes / 1048576.0,10:F1} MB"));
        }
        long total = stats.Sum(x => x.Bytes);
        sb.AppendLine(string.Create(ci, $"pages total {total / 1048576.0:F1} MB of the {capGb:0.##} GB cap ({total / (capGb * 1073741824.0) * 100:F1} %)"));
        foreach (var (group, bytes) in net.OrderBy(kv => kv.Key))
            sb.AppendLine(string.Create(ci, $"fetched blocks and headers, {group}: {bytes / 1048576.0:F1} MB"));
        return sb.ToString();
    }
}

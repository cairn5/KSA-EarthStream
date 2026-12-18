using EarthStream.Core.Clutter;

namespace EarthStream.Core.Sites;

/// <summary>
/// Plants measured round a launch site (tools/buildings/sitegen/plants.py), laid over the streamed tree map before the game sees it.
/// R of the mask is the tree map's own density; G is an instruction.
/// </summary>
public static class SitePlants
{
    /// <summary>G: the streamed map stays.</summary>
    public const byte Leave = 0;
    /// <summary>G: ground that stays clear, whatever the streamed map has.</summary>
    public const byte Clear = 252;
    /// <summary>G: this density, with the streamed map's kind of open ground.</summary>
    public const byte Grow = 255;

    /// <summary>Every plant mask under the data root. One that cannot be read is reported and left out.</summary>
    public static IReadOnlyList<ClutterMask> Find(string dataRoot, Action<string>? warn = null) => Find([dataRoot], warn);

    /// <summary>Every plant mask under the roots, earlier roots first (<see cref="ModPaths.SiteRoots"/>).</summary>
    public static IReadOnlyList<ClutterMask> Find(IEnumerable<string> roots, Action<string>? warn = null)
    {
        var masks = new List<ClutterMask>();
        foreach (string path in ModPaths.SiteFiles(roots, SitePlate.PlantsFileName))
        {
            try
            {
                masks.Add(ClutterMask.Read(path));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                warn?.Invoke($"{path}: {ex.Message}");
            }
        }
        return masks;
    }

    /// <summary>
    /// Lays a site over a window on the same grid. A window texel with no coverage is a page that is not there yet or has no data:
    /// it stays as it is, except where the site knows better and <paramref name="known"/> says the page has arrived.
    /// </summary>
    /// <returns>The window texels changed.</returns>
    public static int Lay(ClutterMask window, ClutterMask site, Func<int, int, bool> known)
    {
        if (window.Face != site.Face || window.Level != site.Level) return 0;
        int x0 = Math.Max(window.X0, site.X0), x1 = Math.Min(window.X0 + window.Width, site.X0 + site.Width);
        int y0 = Math.Max(window.Y0, site.Y0), y1 = Math.Min(window.Y0 + window.Height, site.Y0 + site.Height);
        int changed = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int s = ((y - site.Y0) * site.Width + x - site.X0) * ClutterMask.Channels;
                byte what = site.Data[s + 1];
                if (what == Leave || !known(x / PageLayout.PayloadSize, y / PageLayout.PayloadSize)) continue;
                int w = ((y - window.Y0) * window.Width + x - window.X0) * ClutterMask.Channels;
                int kind = what == Clear ? 0 : window.Data[w + 1] & 3;
                window.Data[w] = what == Clear ? (byte)0 : site.Data[s];
                window.Data[w + 1] = ClutterRegion.PackCoverage(1f, kind);
                changed++;
            }
        return changed;
    }
}

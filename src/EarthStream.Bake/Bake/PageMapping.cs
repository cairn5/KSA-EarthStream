using EarthStream.Core;

namespace EarthStream.Bake.Baking;

/// <summary>Lat/lon box of a page, gutter included (degrees). Longitude is unwrapped round the page centre, so it may leave [-180, 180].</summary>
public readonly record struct LatLonBox(double LatMin, double LatMax, double LonMin, double LonMax);

/// <summary>Page footprint on the ground: a port of <c>pages.page_latlon_bounds</c> (gutter = true, 17 points per edge, 5 % pad).</summary>
public static class PageFootprint
{
    public static LatLonBox LatLonBounds(PageKey key, int edgePoints = 17)
    {
        double g = (double)PageLayout.Gutter / PageLayout.PayloadSize;
        double n = key.PagesPerEdge;
        var (clat, clon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, (key.X + 0.5) / n, (key.Y + 0.5) / n));
        double latMin = double.MaxValue, latMax = double.MinValue, lonMin = double.MaxValue, lonMax = double.MinValue;
        for (int e = 0; e < 4; e++)
        {
            for (int i = 0; i < edgePoints; i++)
            {
                double t = -g + (1 + 2 * g) * i / (edgePoints - 1);
                double eu = e switch { 0 or 1 => t, 2 => -g, _ => 1 + g };
                double ev = e switch { 0 => -g, 1 => 1 + g, _ => t };
                var (lat, lon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, (key.X + eu) / n, (key.Y + ev) / n));
                lon = Wrap180(lon - clon) + clon;
                latMin = Math.Min(latMin, lat); latMax = Math.Max(latMax, lat);
                lonMin = Math.Min(lonMin, lon); lonMax = Math.Max(lonMax, lon);
            }
        }
        // A page holding a pole needs every longitude.
        for (int sign = 1; sign >= -1; sign -= 2)
        {
            int pf = CubeMap.DirectionToFaceUv(new Vec3d(0, 0, sign), out double pu, out double pv);
            if (pf == key.Face && key.X - g <= pu * n && pu * n <= key.X + 1 + g && key.Y - g <= pv * n && pv * n <= key.Y + 1 + g)
                return sign > 0 ? new LatLonBox(latMin, 90.0, -180.0, 180.0) : new LatLonBox(-90.0, latMax, -180.0, 180.0);
        }
        double plat = 0.05 * (latMax - latMin) + 1e-9, plon = 0.05 * (lonMax - lonMin) + 1e-9;
        return new LatLonBox(latMin - plat, latMax + plat, lonMin - plon, lonMax + plon);
    }

    /// <summary>Python's <c>(x + 180) % 360 - 180</c>: into [-180, 180).</summary>
    internal static double Wrap180(double x) => x + 180.0 - 360.0 * Math.Floor((x + 180.0) / 360.0) - 180.0;
}

/// <summary>
/// Page texel grid to source pixels, a port of <c>resample.PageMapping</c>: lat/lon exactly on a control grid every
/// 4 texels at the texel corners (image coordinates -0.5, 3.5, ..., 255.5; 65 x 65 points), each through the source's
/// projection; positions in between are bilinear in the control grid.
/// </summary>
public sealed class PageMapping
{
    public const int Stride = 4;
    public const int Points = PageLayout.PageSize / Stride + 1; // 65

    private PageMapping(PageKey key, double[] lat, double[] lon)
    {
        Key = key;
        Lat = lat;
        Lon = lon;
    }

    public PageKey Key { get; }
    /// <summary>Control-point latitude, [j * 65 + i]: j along v (image rows), i along u (image columns).</summary>
    public double[] Lat { get; }
    public double[] Lon { get; }

    /// <summary>Image coordinate of control index i (texel centres at integers).</summary>
    public static double ControlCoordinate(int i) => i * Stride - 0.5;

    /// <summary>The control grid of a page: u = x/2^L + (k + 0.5 - 8) / (240 * 2^L), as resample._image_coords_to_latlon.</summary>
    public static PageMapping ForPage(PageKey key)
    {
        double n = key.PagesPerEdge;
        double scale = 1.0 / (PageLayout.PayloadSize * n);
        var t = new double[Points];
        var s = new double[Points];
        for (int i = 0; i < Points; i++)
        {
            double k = ControlCoordinate(i);
            t[i] = key.X / n + (k + 0.5 - PageLayout.Gutter) * scale;
            s[i] = key.Y / n + (k + 0.5 - PageLayout.Gutter) * scale;
        }
        var lat = new double[Points * Points];
        var lon = new double[Points * Points];
        for (int j = 0; j < Points; j++)
            for (int i = 0; i < Points; i++)
            {
                var (la, lo) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, t[i], s[j]));
                lat[j * Points + i] = la;
                lon[j * Points + i] = lo;
            }
        return new PageMapping(key, lat, lon);
    }

    /// <summary>
    /// Fractional control index and its integer part for each of the <c>256 * sub</c> sample positions along one axis
    /// (<c>PageMapping.sample_points</c>): position (p + 0.5)/sub - 0.5, index clamped to 0..63.
    /// </summary>
    public static (int[] I0, double[] F) SampleIndex(int sub)
    {
        int n = PageLayout.PageSize * sub;
        var i0 = new int[n];
        var f = new double[n];
        double k0 = ControlCoordinate(0);
        for (int p = 0; p < n; p++)
        {
            double pos = (p + 0.5) / sub - 0.5;
            double g = (pos - k0) / Stride;
            int ii = Math.Clamp((int)Math.Floor(g), 0, Points - 2);
            i0[p] = ii;
            f[p] = g - ii;
        }
        return (i0, f);
    }
}

/// <summary>Source mip-0 pixel coordinates of a page's control grid for one raster (centres at i + 0.5).</summary>
public sealed class RasterMapping
{
    public RasterMapping(double[] col, double[] row)
    {
        Col = col;
        Row = row;
    }

    /// <summary>[j * 65 + i] as <see cref="PageMapping.Lat"/>.</summary>
    public double[] Col { get; }
    public double[] Row { get; }

    /// <summary>Largest source mip-0 pixels spanned by one output texel along either page axis (PageMapping.footprint).</summary>
    public double Footprint()
    {
        const int n = PageMapping.Points;
        double best = 0;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                int a = j * n + i;
                if (i + 1 < n) best = Math.Max(best, Hypot((Col[a + 1] - Col[a]) / PageMapping.Stride, (Row[a + 1] - Row[a]) / PageMapping.Stride));
                if (j + 1 < n) best = Math.Max(best, Hypot((Col[a + n] - Col[a]) / PageMapping.Stride, (Row[a + n] - Row[a]) / PageMapping.Stride));
            }
        return best;
    }

    private static double Hypot(double x, double y) => Math.Sqrt(x * x + y * y);

    /// <summary>Bilinear in the control grid, with numpy's operation order: (a00(1-fx) + a01 fx)(1-fy) + (a10(1-fx) + a11 fx) fy.</summary>
    public static double Interpolate(double[] a, int iy, double fy, int ix, double fx)
    {
        const int n = PageMapping.Points;
        double a00 = a[iy * n + ix], a01 = a[iy * n + ix + 1], a10 = a[(iy + 1) * n + ix], a11 = a[(iy + 1) * n + ix + 1];
        return (a00 * (1 - fx) + a01 * fx) * (1 - fy) + (a10 * (1 - fx) + a11 * fx) * fy;
    }
}

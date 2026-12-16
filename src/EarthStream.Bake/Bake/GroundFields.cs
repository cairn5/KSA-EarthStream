using EarthStream.Core;

namespace EarthStream.Bake.Baking;

/// <summary>
/// Helpers for alpha and colour factors that are functions of ground position (design 10 §1b, research 04 B1): exact
/// Euclidean distance transforms in ground metres, masked Gaussian low-passes, smoothsteps, and the face position of a
/// page's texels. Everything here is deterministic in its inputs, so a field computed for one page and for its
/// neighbour (or its parent) agrees wherever both windows hold the data the field depends on.
/// </summary>
public static class GroundFields
{
    /// <summary>Metres per degree of latitude on the sphere the distances use (mean Earth radius 6371 km).</summary>
    public const double MetresPerDegree = 6_371_000.0 * Math.PI / 180.0;

    /// <summary>Cubic smoothstep: 0 at <paramref name="e0"/>, 1 at <paramref name="e1"/> (either order).</summary>
    public static float Smoothstep(double e0, double e1, double x)
    {
        double t = Math.Clamp((x - e0) / (e1 - e0), 0.0, 1.0);
        return (float)(t * t * (3.0 - 2.0 * t));
    }

    /// <summary>
    /// Ground distance in metres from each cell centre to the nearest <paramref name="target"/> cell centre (0 on target
    /// cells; <see cref="float.PositiveInfinity"/> when there is none in the grid). Exact for the metric
    /// sqrt((dx_row' * di)^2 + (dy * dj)^2), where dx_row' is the east-west spacing of the target cell's own row
    /// (Felzenszwalb and Huttenlocher's separable transform: rows first, then columns over the row results).
    /// </summary>
    /// <param name="target">Row-major, <paramref name="width"/> x <paramref name="height"/>.</param>
    /// <param name="dyMetres">North-south cell spacing.</param>
    /// <param name="dxMetresPerRow">East-west cell spacing per row (a lat/lon grid narrows towards the poles).</param>
    /// <param name="scratch">Where the result comes from when given; else it is a new array.</param>
    public static float[] DistanceTo(bool[] target, int width, int height, double dyMetres, double[] dxMetresPerRow, Scratch? scratch = null)
    {
        if (target.Length < width * height || dxMetresPerRow.Length != height) throw new ArgumentException("grid sizes disagree");
        int n = Math.Max(width, height);
        var f = new double[n];
        var d = new double[n];
        var v = new int[n];
        var z = new double[n + 1];
        using var own = new Scratch();
        var rows = own.Doubles(width * height);
        for (int r = 0; r < height; r++)
        {
            for (int c = 0; c < width; c++) f[c] = target[r * width + c] ? 0.0 : double.PositiveInfinity;
            Transform1D(f, width, dxMetresPerRow[r], d, v, z);
            Array.Copy(d, 0, rows, r * width, width);
        }
        var outp = scratch?.Floats(width * height) ?? new float[width * height];
        for (int c = 0; c < width; c++)
        {
            for (int r = 0; r < height; r++) f[r] = rows[r * width + c];
            Transform1D(f, height, dyMetres, d, v, z);
            for (int r = 0; r < height; r++) outp[r * width + c] = (float)Math.Sqrt(d[r]);
        }
        return outp;
    }

    /// <summary>1D squared distance transform of sampled f at spacing s: d[q] = min_p ((q - p) s)^2 + f[p]. Infinite samples are skipped.</summary>
    private static void Transform1D(double[] f, int n, double s, double[] d, int[] v, double[] z)
    {
        double s2 = s * s;
        int k = -1;
        for (int q = 0; q < n; q++)
        {
            if (double.IsPositiveInfinity(f[q])) continue;
            while (k >= 0)
            {
                int p = v[k];
                double x = ((f[q] + s2 * q * q) - (f[p] + s2 * p * p)) / (2.0 * s2 * (q - p));
                if (x <= z[k]) { k--; continue; }
                k++;
                v[k] = q;
                z[k] = x;
                z[k + 1] = double.PositiveInfinity;
                goto next;
            }
            k = 0;
            v[0] = q;
            z[0] = double.NegativeInfinity;
            z[1] = double.PositiveInfinity;
        next:;
        }
        if (k < 0)
        {
            Array.Fill(d, double.PositiveInfinity, 0, n);
            return;
        }
        k = 0;
        for (int q = 0; q < n; q++)
        {
            while (z[k + 1] < q) k++;
            double dq = (q - v[k]) * s;
            d[q] = dq * dq + f[v[k]];
        }
    }

    /// <summary>Separable Gaussian of standard deviation <paramref name="sigmaCells"/>, truncated at <paramref name="radius"/> cells, zero outside the grid.</summary>
    public static float[] Gaussian(float[] a, int width, int height, double sigmaCells, int radius)
    {
        var k = new float[2 * radius + 1];
        double sum = 0;
        for (int i = -radius; i <= radius; i++) { k[i + radius] = (float)Math.Exp(-0.5 * i * i / (sigmaCells * sigmaCells)); sum += k[i + radius]; }
        for (int i = 0; i < k.Length; i++) k[i] = (float)(k[i] / sum);
        using var own = new Scratch();
        var tmp = own.Floats(a.Length);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                float acc = 0;
                for (int i = -radius; i <= radius; i++)
                {
                    int xx = x + i;
                    if ((uint)xx < (uint)width) acc += a[y * width + xx] * k[i + radius];
                }
                tmp[y * width + x] = acc;
            }
        var outp = new float[a.Length];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                float acc = 0;
                for (int i = -radius; i <= radius; i++)
                {
                    int yy = y + i;
                    if ((uint)yy < (uint)height) acc += tmp[yy * width + x] * k[i + radius];
                }
                outp[y * width + x] = acc;
            }
        return outp;
    }

    /// <summary>Bilinear sample of a row-major grid at continuous cell coordinates (cell centres at integers); clamped to the edge.</summary>
    public static float Bilinear(float[] a, int width, int height, double x, double y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = Math.Min((int)Math.Floor(x), Math.Max(width - 2, 0)), y0 = Math.Min((int)Math.Floor(y), Math.Max(height - 2, 0));
        int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        float fx = (float)(x - x0), fy = (float)(y - y0);
        float top = a[y0 * width + x0] * (1 - fx) + a[y0 * width + x1] * fx;
        float bot = a[y1 * width + x0] * (1 - fx) + a[y1 * width + x1] * fx;
        return top * (1 - fy) + bot * fy;
    }

    /// <summary>
    /// Face u (or v) of each sub-sample along one axis of a page: <c>sub</c> points per texel, evenly inside it, gutter
    /// included (PageLayout.TexelCentre for sub = 1).
    /// </summary>
    public static double[] AxisPositions(int level, int pageIndex, int sub)
    {
        int n = PageLayout.PageSize * sub;
        var outp = new double[n];
        double scale = Math.Pow(2.0, -level);
        for (int p = 0; p < n; p++)
        {
            double k = (p + 0.5) / sub - PageLayout.Gutter;
            outp[p] = (pageIndex + k / PageLayout.PayloadSize) * scale;
        }
        return outp;
    }

    /// <summary>Lat/lon of each sub-sample of a page (row-major, (256 sub)^2), longitude unwrapped round the page centre.</summary>
    public static (double[] Lat, double[] Lon) LatLon(PageKey key, int sub, Scratch? scratch = null)
    {
        var us = AxisPositions(key.Level, key.X, sub);
        var vs = AxisPositions(key.Level, key.Y, sub);
        int n = us.Length;
        var lat = scratch?.Doubles(n * n) ?? new double[n * n];
        var lon = scratch?.Doubles(n * n) ?? new double[n * n];
        double ppe = key.PagesPerEdge;
        var (_, clon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, (key.X + 0.5) / ppe, (key.Y + 0.5) / ppe));
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                var (la, lo) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, us[i], vs[j]));
                lat[j * n + i] = la;
                lon[j * n + i] = PageFootprint.Wrap180(lo - clon) + clon;
            }
        return (lat, lon);
    }

    /// <summary>Box mean of (256 sub)^2 sub-samples down to 256^2 texels.</summary>
    public static float[] BoxDown(float[] a, int sub)
    {
        const int size = PageLayout.PageSize;
        if (sub == 1) return a;
        int n = size * sub;
        var outp = new float[size * size];
        float inv = 1f / (sub * sub);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float s = 0;
                for (int j = 0; j < sub; j++)
                    for (int i = 0; i < sub; i++) s += a[(y * sub + j) * n + x * sub + i];
                outp[y * size + x] = s * inv;
            }
        return outp;
    }
}

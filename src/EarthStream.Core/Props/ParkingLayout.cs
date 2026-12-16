using EarthStream.Core.Buildings;

namespace EarthStream.Core.Props;

/// <summary>
/// Parked cars on a mapped car park: rows along its longest side, two to a lane as they are painted, some bays empty. The
/// same car park is always filled the same way.
/// </summary>
public static class ParkingLayout
{
    public const double BayWidthM = 2.6, BayDepthM = 5.0, LaneM = 6.5, KerbM = 0.4;
    public const int MostCars = 400;

    /// <summary>The paint of parked cars, as roof colour cells.</summary>
    public static IReadOnlyList<int> Paints => Paint;

    /// <summary>Car colours as roof colour cells, the common ones more often: white, greys, black, blue, red, brown.</summary>
    private static readonly int[] Paint = [31, 31, 30, 30, 7, 6, 5, 4, 2, 1, 0, 0, 24, 24, 29, 18];

    /// <param name="rings">Outline first, then holes; metres east and north.</param>
    /// <param name="seed">From the car park's id.</param>
    /// <param name="full">Share of the bays taken.</param>
    /// <param name="blocked">Places to keep clear (buildings): true = no car with a corner here.</param>
    /// <param name="most">Stops after this many.</param>
    public static List<Prop> Fill(IReadOnlyList<(double X, double Y)[]> rings, uint seed, double full = 0.45, Func<double, double, bool>? blocked = null, int most = MostCars)
    {
        var cars = new List<Prop>();
        if (rings.Count == 0 || rings[0].Length < 3) return cars;
        var outline = rings[0];
        double longest = 0, along = 0;
        for (int i = 0; i < outline.Length; i++)
        {
            var (p, q) = (outline[i], outline[(i + 1) % outline.Length]);
            double length = Math.Sqrt((q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y));
            if (length > longest) (longest, along) = (length, Math.Atan2(q.Y - p.Y, q.X - p.X));
        }
        double c = Math.Cos(along), s = Math.Sin(along);
        double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
        foreach (var (x, y) in outline)
        {
            double a = x * c + y * s, b = y * c - x * s;
            (x0, x1, y0, y1) = (Math.Min(x0, a), Math.Max(x1, a), Math.Min(y0, b), Math.Max(y1, b));
        }
        int bays = (int)Math.Min(2000, (x1 - x0 - 2 * KerbM) / BayWidthM);
        double pair = 2 * BayDepthM + LaneM;
        int rows = (int)Math.Min(2000, 2 * Math.Ceiling((y1 - y0) / pair));
        for (int row = 0; row < rows; row++)
        {
            // A lane between two rows that face it, then the next pair back to back with this one.
            double middle = y0 + KerbM + row / 2 * pair + (row % 2 == 0 ? BayDepthM / 2 : BayDepthM * 1.5 + LaneM);
            for (int bay = 0; bay < bays; bay++)
            {
                uint h = Hash(seed, row, bay);
                if ((h & 0xFFFF) / 65536.0 >= full) continue;
                double at = x0 + KerbM + (bay + 0.5) * BayWidthM;
                if (!Free(at, middle)) continue;
                if (cars.Count >= most) return cars;
                // Nose in or out, never quite straight.
                double turn = ((h >> 16 & 1) == 0 ? Math.PI / 2 : -Math.PI / 2) + ((h >> 17 & 15) / 15.0 - 0.5) * 0.06;
                var kind = (h >> 21 & 15) == 0 ? PropKind.Van : PropKind.Car;
                cars.Add(new Prop(kind, at * c - middle * s, at * s + middle * c, along + turn, kind == PropKind.Van ? 31 : Paint[h >> 25 & 15]));
            }
        }
        return cars;

        bool Free(double a, double b)
        {
            const double halfW = BayWidthM / 2, halfD = BayDepthM / 2;
            for (int i = 0; i < 5; i++)
            {
                var (da, db) = i == 4 ? (0, 0) : ((i & 1) == 0 ? -halfW : halfW, (i & 2) == 0 ? -halfD : halfD);
                double x = (a + da) * c - (b + db) * s, y = (a + da) * s + (b + db) * c;
                if (!Inside(rings, x, y) || blocked?.Invoke(x, y) == true) return false;
            }
            return true;
        }
    }

    /// <summary>In the outline and in none of the holes.</summary>
    internal static bool Inside(IReadOnlyList<(double X, double Y)[]> rings, double x, double y)
    {
        // Asked for every cell of a car park: no enumerator, which would be an object each time.
        bool inside = false;
        for (int k = 0; k < rings.Count; k++) inside ^= Crossed(rings[k], x, y);
        return inside;
    }

    /// <summary>Within one ring.</summary>
    internal static bool Crossed((double X, double Y)[] r, double x, double y)
    {
        bool inside = false;
        for (int i = 0, j = r.Length - 1; i < r.Length; j = i++)
            if ((r[i].Y > y) != (r[j].Y > y) && x < (r[j].X - r[i].X) * (y - r[i].Y) / (r[j].Y - r[i].Y) + r[i].X) inside = !inside;
        return inside;
    }

    private static uint Hash(uint seed, int row, int bay)
    {
        uint h = unchecked(seed ^ ((uint)row * 73856093u) ^ ((uint)bay * 19349663u));
        h ^= h >> 16;
        h *= 0x7feb352du;
        h ^= h >> 15;
        h *= 0x846ca68bu;
        return h ^ h >> 16;
    }
}

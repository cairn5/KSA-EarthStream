using System.Buffers;
using EarthStream.Core.Buildings;

namespace EarthStream.Core.Props;

/// <summary>
/// Finds the parked cars of a car park in its ground photo, so that each model stands on the flat car it replaces and an
/// empty car park stays empty. A car is a patch of car size that differs from the asphalt and has an open end.
/// </summary>
/// <remarks>Good for texels of about a metre or finer. A small shadow, or the corner of a wide one, can pass for a dark car; trees and roofs mostly do not.</remarks>
public static class PhotoCars
{
    /// <summary>sRGB steps a place must differ from the asphalt to count at all, and a car on average over its length beyond that.</summary>
    private const int Ignore = 14, Stands = 14;
    private const int Most = 45;
    private const double StepM = 0.6;
    private const int Turns = 18, MostCells = 900_000;
    /// <summary>Cells of 30 m, in which the usual way to stand is taken.</summary>
    private const int TownCells = 50;

    /// <param name="rings">Outline first, then holes; metres east and north.</param>
    /// <param name="photo">sRGB colour at a place; null = the photo does not show it.</param>
    /// <returns>Null when there is no photo of (nearly) all of it.</returns>
    public static List<Prop>? Find(IReadOnlyList<(double X, double Y)[]> rings, Func<double, double, (int R, int G, int B)?> photo, Func<double, double, bool>? blocked = null, uint seed = 0)
    {
        if (rings.Count == 0 || rings[0].Length < 3) return [];
        double x0 = rings[0].Min(p => p.X), x1 = rings[0].Max(p => p.X), y0 = rings[0].Min(p => p.Y), y1 = rings[0].Max(p => p.Y);
        int w = (int)((x1 - x0) / StepM) + 1, h = (int)((y1 - y0) / StepM) + 1;
        if ((long)w * h > MostCells || w < 3 || h < 3) return null;

        // Megabytes for a large car park: borrowed, since the game stands still while the collector clears them away.
        int cells = w * h;
        var seen = ArrayPool<(int R, int G, int B)>.Shared.Rent(cells);
        var inside = ArrayPool<bool>.Shared.Rent(cells);
        var differs = ArrayPool<float>.Shared.Rent(cells);
        var leaves = ArrayPool<float>.Shared.Rent(cells); // 1 = trees and grass
        try
        {
            Array.Clear(seen, 0, cells);
            Array.Clear(inside, 0, cells);
            Array.Clear(differs, 0, cells);
            Array.Clear(leaves, 0, cells);
            return Find(rings, photo, blocked, seed, x0, y0, w, h, seen, inside, differs, leaves);
        }
        finally
        {
            ArrayPool<(int R, int G, int B)>.Shared.Return(seen);
            ArrayPool<bool>.Shared.Return(inside);
            ArrayPool<float>.Shared.Return(differs);
            ArrayPool<float>.Shared.Return(leaves);
        }
    }

    [ThreadStatic] private static List<(float Score, int Cell, int Turn)>? _found;

    private static List<Prop>? Find(IReadOnlyList<(double X, double Y)[]> rings, Func<double, double, (int R, int G, int B)?> photo, Func<double, double, bool>? blocked, uint seed,
        double x0, double y0, int w, int h, (int R, int G, int B)[] seen, bool[] inside, float[] differs, float[] leaves)
    {
        int cells = w * h;
        int asked = 0, shown = 0;
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                double x = x0 + (i + 0.5) * StepM, y = y0 + (j + 0.5) * StepM;
                if (!ParkingLayout.Inside(rings, x, y)) continue;
                asked++;
                if (photo(x, y) is not { } c) continue;
                shown++;
                seen[j * w + i] = c;
                inside[j * w + i] = blocked?.Invoke(x, y) != true;
            }
        if (shown < 20 || shown < asked * 0.95) return null;
        var asphalt = (R: Usual(c => c.R), G: Usual(c => c.G), B: Usual(c => c.B));

        // How much each place stands out. Outside counts as asphalt: no car reaches over the kerb.
        double plain = Green(asphalt);
        for (int k = 0; k < cells; k++)
        {
            if (!inside[k]) continue;
            var (r, g, b) = seen[k];
            // Also a crown in the shade, which is dark and no longer very green.
            if ((Green(seen[k]) > plain + 0.035 && g >= r) || (g < 100 && g >= r + 5 && g >= b - 2))
            {
                leaves[k] = 1;
                continue;
            }
            int d = Math.Max(Math.Abs(r - asphalt.R), Math.Max(Math.Abs(g - asphalt.G), Math.Abs(b - asphalt.B)));
            // A car's shadow lies beside it and is darker than the asphalt too: less weight, so that the car itself wins.
            if (r + g + b < asphalt.R + asphalt.G + asphalt.B) d /= 2;
            differs[k] = Math.Clamp(d - Ignore, 0, Most);
        }

        // Every place and way a car could stand, best first; each taken one keeps its neighbours off.
        var found = _found ??= [];
        found.Clear();
        var ways = new Way[Turns];
        for (int t = 0; t < Turns; t++) ways[t] = new Way(t * Math.PI / Turns);
        int across = w / TownCells + 1, down = h / TownCells + 1;
        var common = new double[across * down, Turns];
        for (int k = 0; k < cells; k++)
        {
            if (differs[k] <= 0) continue;
            int i = k % w, j = k / w, at = -1;
            float best = 0;
            for (int t = 0; t < Turns; t++)
            {
                float body = Mean(ways[t].Body, i, j);
                if (body < Stands) continue;
                float front = Mean(ways[t].Front, i, j), back = Mean(ways[t].Back, i, j), shut = 0.45f * body;
                // Open before it, and behind it open too or behind the next car: else it is a shadow, a roof or a lorry.
                bool car = (front < shut && (back < shut || Mean(ways[t].FarBack, i, j) < shut)) || (back < shut && Mean(ways[t].FarFront, i, j) < shut);
                if (!car || Mean(ways[t].Around, i, j, leaves) > 0.25f) continue;
                float score = body - 0.25f * (front + back) - 0.3f * Mean(ways[t].Sides, i, j);
                if (score <= Stands * 0.5f) continue;
                found.Add((score, k, t));
                if (score > best) (best, at) = (score, t);
            }
            if (at >= 0) common[j / TownCells * across + i / TownCells, at] += best * best;
        }
        // Cars near each other mostly stand one way, or two: in a full row that settles what a single car does not show.
        var usual = new bool[across * down, Turns];
        for (int c = 0; c < across * down; c++)
        {
            var sum = new double[Turns];
            for (int v = Math.Max(0, c / across - 1); v <= Math.Min(down - 1, c / across + 1); v++)
                for (int u = Math.Max(0, c % across - 1); u <= Math.Min(across - 1, c % across + 1); u++)
                    for (int t = 0; t < Turns; t++)
                        for (int o = -1; o <= 1; o++) sum[t] += common[v * across + u, (t + o + Turns) % Turns] * (o == 0 ? 1 : 0.6);
            int first = Array.IndexOf(sum, sum.Max()), second = -1;
            for (int t = 0; t < Turns; t++)
                if (Apart(t, first) > 3 && sum[t] > 0.6 * sum[first] && (second < 0 || sum[t] > sum[second])) second = t;
            for (int t = 0; t < Turns; t++) usual[c, t] = Apart(t, first) <= 1 || (second >= 0 && Apart(t, second) <= 1);
        }
        found.RemoveAll(f => !usual[f.Cell / w / TownCells * across + f.Cell % w / TownCells, f.Turn]);
        found.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Cell.CompareTo(b.Cell));

        var cars = new List<Prop>();
        var near = new Dictionary<(int, int), List<Prop>>();
        const double cellM = 5;
        foreach (var (_, k, t) in found)
        {
            double x = x0 + (k % w + 0.5) * StepM, y = y0 + (k / w + 0.5) * StepM, heading = t * Math.PI / Turns;
            var (gx, gy) = ((int)Math.Floor(x / cellM), (int)Math.Floor(y / cellM));
            bool free = true;
            for (int dy = -1; dy <= 1 && free; dy++)
                for (int dx = -1; dx <= 1 && free; dx++)
                    if (near.TryGetValue((gx + dx, gy + dy), out var others)) free = !AnyTouches(others, x, y, heading);
            if (!free) continue;
            uint roll = unchecked((seed ^ (uint)k) * 2654435761u) >> 16;
            int paint = Paint(k, ways[t]);
            // Which end is the front does not show.
            var car = new Prop(paint >= 30 && roll % 8 == 0 ? PropKind.Van : PropKind.Car, x, y, heading + (roll % 2) * Math.PI, paint);
            cars.Add(car);
            if (!near.TryGetValue((gx, gy), out var here)) near[(gx, gy)] = here = [];
            here.Add(car);
        }
        return cars;

        static int Apart(int a, int b) => Math.Min((a - b + Turns) % Turns, (b - a + Turns) % Turns);

        int Usual(Func<(int R, int G, int B), int> channel)
        {
            // The commonest shade, not the middle one: a full car park is more cars than asphalt.
            var count = new int[256];
            for (int k = 0; k < cells; k++)
                if (inside[k]) count[Math.Clamp(channel(seen[k]), 0, 255)]++;
            int best = 0, most = -1;
            for (int v = 6; v < 250; v++)
            {
                int sum = 0;
                for (int o = -6; o <= 6; o++) sum += count[v + o];
                if (sum > most) (best, most) = (v, sum);
            }
            return best;
        }

        static double Green((int R, int G, int B) c) => (2.0 * c.G - c.R - c.B) / Math.Max(1, c.R + c.G + c.B);

        float Mean((int X, int Y)[] places, int i, int j, float[]? of = null)
        {
            of ??= differs;
            float sum = 0;
            foreach (var (dx, dy) in places)
            {
                int x = i + dx, y = j + dy;
                if (x >= 0 && y >= 0 && x < w && y < h) sum += of[y * w + x];
            }
            return sum / places.Length;
        }

        int Paint(int cell, Way way)
        {
            // The lightest third of what is not asphalt: the rest is windows and the shadow beside it.
            var part = way.Body.Select(p => (X: cell % w + p.X, Y: cell / w + p.Y)).Where(p => p.X >= 0 && p.Y >= 0 && p.X < w && p.Y < h && differs[p.Y * w + p.X] > 0)
                .Select(p => p.Y * w + p.X).OrderByDescending(k => Math.Max(seen[k].R, Math.Max(seen[k].G, seen[k].B))).ToArray();
            part = part[..((part.Length + 2) / 3)];
            double r = part.Average(k => seen[k].R), g = part.Average(k => seen[k].G), b = part.Average(k => seen[k].B);
            return ParkingLayout.Paints.MinBy(c =>
            {
                var q = CityGrid.Roofs[c];
                return (q.R - r) * (q.R - r) + (q.G - g) * (q.G - g) + (q.B - b) * (q.B - b);
            });
        }
    }

    private static bool AnyTouches(List<Prop> others, double x, double y, double heading)
    {
        foreach (Prop o in others)
            if (Touch(o, x, y, heading)) return true;
        return false;
    }

    /// <summary>Whether a car at this place would stand in <paramref name="o"/>: boxes of 4.5 by 2.1 m, with a little room.</summary>
    private static bool Touch(Prop o, double x, double y, double heading)
    {
        const double halfL = 2.25, halfW = 1.05;
        double dx = x - o.East, dy = y - o.North;
        // Apart when they are apart along an axis of one of them.
        double c = Math.Abs(Math.Cos(heading - o.Heading)), s = Math.Abs(Math.Sin(heading - o.Heading));
        double longer = halfL + c * halfL + s * halfW, wider = halfW + s * halfL + c * halfW;
        return Over(o.Heading) && Over(heading);

        bool Over(double way) => Math.Abs(dx * Math.Cos(way) + dy * Math.Sin(way)) < longer && Math.Abs(dy * Math.Cos(way) - dx * Math.Sin(way)) < wider;
    }

    /// <summary>The cells of a car that points one way, and those before, behind and beside it.</summary>
    private sealed class Way(double heading)
    {
        public readonly (int X, int Y)[] Body = Cells(heading, [-1.8, -1.2, -0.6, 0, 0.6, 1.2, 1.8], [-0.6, 0, 0.6]);
        public readonly (int X, int Y)[] Front = Cells(heading, [2.9, 3.5], [-0.6, 0, 0.6]);
        public readonly (int X, int Y)[] Back = Cells(heading, [-2.9, -3.5], [-0.6, 0, 0.6]);
        public readonly (int X, int Y)[] Sides = Cells(heading, [-1.2, 0, 1.2], [-1.3, 1.3]);

        public readonly (int X, int Y)[] FarFront = Cells(heading, [8.4, 9.0, 9.6], [-2.4, -1.2, 0, 1.2, 2.4]);
        public readonly (int X, int Y)[] FarBack = Cells(heading, [-8.4, -9.0, -9.6], [-2.4, -1.2, 0, 1.2, 2.4]);
        public readonly (int X, int Y)[] Around = Cells(heading, [-4.2, -3, -1.5, 0, 1.5, 3, 4.2], [-3, -1.5, 0, 1.5, 3]);

        private static (int, int)[] Cells(double heading, double[] along, double[] across)
        {
            double c = Math.Cos(heading), s = Math.Sin(heading);
            return [.. along.SelectMany(a => across.Select(b => ((int)Math.Round((a * c - b * s) / StepM), (int)Math.Round((a * s + b * c) / StepM))))];
        }
    }
}

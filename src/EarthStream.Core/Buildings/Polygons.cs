namespace EarthStream.Core.Buildings;

/// <summary>Flat polygons with holes, in metres or tile units: what the footprints of design 11 §3 need.</summary>
public static class Polygons
{
    /// <summary>The signed area, positive when the ring runs anticlockwise (x right, y up).</summary>
    public static double SignedArea(IReadOnlyList<(double X, double Y)> ring)
    {
        double a = 0;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++) a += ring[j].X * ring[i].Y - ring[i].X * ring[j].Y;
        return a / 2;
    }

    /// <summary>Drops repeated points and corners that move the outline by less than <paramref name="tolerance"/>.</summary>
    public static (double X, double Y)[] Simplify(IReadOnlyList<(double X, double Y)> ring, double tolerance)
    {
        var p = new List<(double X, double Y)>(ring);
        for (bool again = true; again && p.Count > 3;)
        {
            again = false;
            for (int i = 0; i < p.Count && p.Count > 3; i++)
            {
                var (ax, ay) = p[(i + p.Count - 1) % p.Count];
                var (bx, by) = p[i];
                var (cx, cy) = p[(i + 1) % p.Count];
                double dx = cx - ax, dy = cy - ay, length = Math.Sqrt(dx * dx + dy * dy);
                double off = length < 1e-9 ? Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)) : Math.Abs((bx - ax) * dy - (by - ay) * dx) / length;
                if (off >= tolerance) continue;
                p.RemoveAt(i--);
                again = true;
            }
        }
        return [.. p];
    }

    /// <summary>The part of a ring inside a square (Sutherland-Hodgman); fewer than three points = nothing.</summary>
    public static (double X, double Y)[] Clip(IReadOnlyList<(double X, double Y)> ring, double lo, double hi)
    {
        var p = new List<(double X, double Y)>(ring);
        for (int side = 0; side < 4 && p.Count > 0; side++)
        {
            double Inside((double X, double Y) q) => side switch { 0 => q.X - lo, 1 => hi - q.X, 2 => q.Y - lo, _ => hi - q.Y };
            var next = new List<(double X, double Y)>();
            for (int i = 0; i < p.Count; i++)
            {
                var a = p[(i + p.Count - 1) % p.Count];
                var b = p[i];
                double da = Inside(a), db = Inside(b);
                if (da >= 0 != db >= 0)
                {
                    double t = da / (da - db);
                    next.Add((a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
                }
                if (db >= 0) next.Add(b);
            }
            p = next;
        }
        return [.. p];
    }

    /// <summary>
    /// Triangles of a polygon with holes by ear clipping, as indices into the rings laid end to end, anticlockwise.
    /// Rings may run either way. A damaged outline gives what could be cut, never an exception or an endless loop.
    /// </summary>
    public static List<int> Triangulate(IReadOnlyList<(double X, double Y)[]> rings)
    {
        var points = new List<(double X, double Y)>();
        var starts = new List<int>();
        foreach (var r in rings) { starts.Add(points.Count); points.AddRange(r); }
        var triangles = new List<int>();
        if (rings.Count == 0 || rings[0].Length < 3) return triangles;

        List<int> Order(int ring, bool anticlockwise)
        {
            var o = Enumerable.Range(starts[ring], rings[ring].Length).ToList();
            if (SignedArea(rings[ring]) > 0 != anticlockwise) o.Reverse();
            return o;
        }
        var outline = Order(0, true);
        // Each hole is joined to the outline by a cut from its rightmost point, the rightmost hole first.
        foreach (int h in Enumerable.Range(1, rings.Count - 1).Where(r => rings[r].Length >= 3).OrderByDescending(r => rings[r].Max(q => q.X)))
        {
            var hole = Order(h, false);
            int from = 0;
            for (int i = 1; i < hole.Count; i++) if (points[hole[i]].X > points[hole[from]].X) from = i;
            var m = points[hole[from]];
            int to = -1;
            double nearest = double.MaxValue;
            for (int i = 0; i < outline.Count; i++)
            {
                var q = points[outline[i]];
                double d = (q.X - m.X) * (q.X - m.X) + (q.Y - m.Y) * (q.Y - m.Y);
                if (d >= nearest || !Clear(m, q)) continue;
                (nearest, to) = (d, i);
            }
            if (to < 0) continue; // outside the outline: no hole
            var cut = new List<int>(hole.Count + 2);
            for (int i = 0; i <= hole.Count; i++) cut.Add(hole[(from + i) % hole.Count]);
            cut.Add(outline[to]);
            outline.InsertRange(to + 1, cut);

            bool Clear((double X, double Y) a, (double X, double Y) b)
            {
                foreach (var ring in new[] { outline, hole })
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var p = points[ring[i]];
                        if (Cross(a, b, p, points[ring[(i + 1) % ring.Count]])) return false;
                        // Through a corner: it may run inside the hole from there.
                        if (p != a && p != b && Math.Abs(Turn(a, b, p)) < 1e-9 && (p.X - a.X) * (p.X - b.X) + (p.Y - a.Y) * (p.Y - b.Y) < 0) return false;
                    }
                return true;
            }
        }

        for (int guard = outline.Count * outline.Count; outline.Count > 3 && guard > 0;)
        {
            bool cut = false;
            for (int i = 0; i < outline.Count && outline.Count > 3; i++, guard--)
            {
                int ia = outline[(i + outline.Count - 1) % outline.Count], ib = outline[i], ic = outline[(i + 1) % outline.Count];
                double turn = Turn(points[ia], points[ib], points[ic]);
                if (turn < 0) continue;
                if (turn > 0)
                {
                    bool ear = true;
                    foreach (int q in outline)
                    {
                        var p = points[q];
                        if (p == points[ia] || p == points[ib] || p == points[ic]) continue;
                        if (Turn(points[ia], points[ib], p) < 0 || Turn(points[ib], points[ic], p) < 0 || Turn(points[ic], points[ia], p) < 0) continue;
                        ear = false;
                        break;
                    }
                    if (!ear) continue;
                    triangles.AddRange([ia, ib, ic]);
                }
                outline.RemoveAt(i--);
                cut = true;
            }
            if (!cut) break;
        }
        if (outline.Count == 3 && Turn(points[outline[0]], points[outline[1]], points[outline[2]]) > 0) triangles.AddRange(outline);
        return triangles;
    }

    private static double Turn((double X, double Y) a, (double X, double Y) b, (double X, double Y) c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    /// <summary>Whether two segments cross inside both (touching ends do not count).</summary>
    private static bool Cross((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d) =>
        Turn(a, b, c) * Turn(a, b, d) < 0 && Turn(c, d, a) * Turn(c, d, b) < 0;
}

using EarthStream.Core;

namespace EarthStream.Prefetch;

/// <summary>
/// A circle (one point) or a corridor (a polyline of great-circle legs) of angular half-width <see cref="RadiusRad"/> on the
/// unit sphere: the set of directions within that angle of a point or of any leg. The test against a page is exact in the
/// sphere's own geometry: a page is the convex spherical quadrilateral between four great-circle arcs (lines of constant
/// u or v on the cube face are great circles), and it meets the corridor when some leg comes within the radius of it.
/// </summary>
internal sealed class Corridor
{
    private readonly Vec3d[] _p;
    private readonly double[] _cum; // angle along the route at each point

    public Corridor(IReadOnlyList<(double Lat, double Lon)> points, double radiusKm)
    {
        if (points.Count == 0) throw new ArgumentException("no points", nameof(points));
        _p = points.Select(p => CubeMap.LatLonToDirection(p.Lat, p.Lon)).ToArray();
        _cum = new double[_p.Length];
        for (int i = 1; i < _p.Length; i++) _cum[i] = _cum[i - 1] + Vec3d.AngleBetween(_p[i - 1], _p[i]);
        RadiusRad = radiusKm * 1000.0 / CubeMap.EarthRadiusMeters;
    }

    public double RadiusRad { get; }

    /// <summary>Points along the great-circle route, at most <paramref name="stepKm"/> apart, ends included.</summary>
    public static IEnumerable<(double Lat, double Lon)> Dense(IReadOnlyList<(double Lat, double Lon)> points, double stepKm)
    {
        yield return points[0];
        for (int i = 1; i < points.Count; i++)
        {
            Vec3d a = CubeMap.LatLonToDirection(points[i - 1].Lat, points[i - 1].Lon), b = CubeMap.LatLonToDirection(points[i].Lat, points[i].Lon);
            double angle = Vec3d.AngleBetween(a, b);
            int steps = (int)Math.Ceiling(angle * CubeMap.EarthRadiusMeters / 1000 / stepKm);
            for (int k = 1; k < steps; k++)
            {
                double t = (double)k / steps, s = Math.Sin(angle);
                Vec3d d = (a * (Math.Sin((1 - t) * angle) / s) + b * (Math.Sin(t * angle) / s)).Normalized();
                yield return (Math.Asin(Math.Clamp(d.Z, -1, 1)) * 180 / Math.PI, Math.Atan2(d.Y, d.X) * 180 / Math.PI);
            }
            yield return points[i];
        }
    }

    /// <summary>Number of legs (a single point counts as one degenerate leg).</summary>
    public int LegCount => Math.Max(1, _p.Length - 1);

    /// <summary>Route length in km (0 for a single point).</summary>
    public double LengthKm => _cum[^1] * CubeMap.EarthRadiusMeters / 1000.0;

    private (Vec3d A, Vec3d B) Leg(int i) => _p.Length == 1 ? (_p[0], _p[0]) : (_p[i], _p[i + 1]);

    /// <summary>The legs (indices into 0..LegCount-1) that come within the radius of the page; <paramref name="candidates"/> null = all.</summary>
    public List<int> LegsNear(PageKey key, IReadOnlyList<int>? candidates)
    {
        var quad = new PageQuad(key);
        var result = new List<int>();
        if (candidates == null)
        {
            for (int i = 0; i < LegCount; i++) if (quad.DistanceTo(Leg(i)) <= RadiusRad) result.Add(i);
        }
        else
        {
            foreach (int i in candidates) if (quad.DistanceTo(Leg(i)) <= RadiusRad) result.Add(i);
        }
        return result;
    }

    /// <summary>
    /// Ordering value for the page: km from the centre for an area, km along the route at the nearest point for a route
    /// (used to bake nearer or earlier pages first within a level). Uses only the given legs.
    /// </summary>
    public double OrderKm(PageKey key, IReadOnlyList<int> legs)
    {
        Vec3d c = PageGeometry.GetBounds(key).CentreDirection;
        double best = double.MaxValue, along = 0;
        foreach (int i in legs)
        {
            var (a, b) = Leg(i);
            double d = Geometry.PointArcDistance(c, a, b);
            if (d < best)
            {
                best = d;
                double len = Vec3d.AngleBetween(a, b);
                along = _p.Length == 1 || len <= 0 ? 0 : _cum[i] + Math.Min(len, Vec3d.AngleBetween(a, Geometry.NearestOnArc(c, a, b)));
            }
        }
        double rad = _p.Length == 1 ? best : along;
        return rad * CubeMap.EarthRadiusMeters / 1000.0;
    }
}

/// <summary>The four corners of a page as unit directions, and distance tests against arcs.</summary>
internal readonly struct PageQuad
{
    private readonly int _face;
    private readonly double _u0, _v0, _u1, _v1;
    private readonly Vec3d _c0, _c1, _c2, _c3;

    public PageQuad(PageKey key)
    {
        var b = PageGeometry.GetBounds(key);
        _face = key.Face;
        _u0 = b.U0; _v0 = b.V0; _u1 = b.U1; _v1 = b.V1;
        _c0 = CubeMap.FaceUvToDirection(_face, _u0, _v0);
        _c1 = CubeMap.FaceUvToDirection(_face, _u1, _v0);
        _c2 = CubeMap.FaceUvToDirection(_face, _u1, _v1);
        _c3 = CubeMap.FaceUvToDirection(_face, _u0, _v1);
    }

    public bool Contains(Vec3d dir)
    {
        if (!CubeMap.DirectionToUvOnFace(dir, _face, out double u, out double v)) return false;
        return u >= _u0 && u <= _u1 && v >= _v0 && v <= _v1;
    }

    /// <summary>Angle between the page and the arc a..b: 0 if they touch or overlap.</summary>
    public double DistanceTo((Vec3d A, Vec3d B) leg)
    {
        var (a, b) = leg;
        if (Contains(a) || Contains(b)) return 0;
        double best = double.MaxValue;
        Span<Vec3d> corners = [_c0, _c1, _c2, _c3];
        for (int i = 0; i < 4; i++)
        {
            Vec3d p = corners[i], q = corners[(i + 1) & 3];
            if (Geometry.ArcsCross(a, b, p, q)) return 0;
            best = Math.Min(best, Math.Min(Geometry.PointArcDistance(a, p, q), Geometry.PointArcDistance(b, p, q)));
            best = Math.Min(best, Geometry.PointArcDistance(p, a, b));
        }
        return best;
    }
}

internal static class Geometry
{
    private const double Eps = 1e-14;

    /// <summary>The point of the arc a..b (shorter way) nearest to p.</summary>
    public static Vec3d NearestOnArc(Vec3d p, Vec3d a, Vec3d b)
    {
        Vec3d n = Vec3d.Cross(a, b);
        double nl = n.Length;
        if (nl < Eps) return a;
        n /= nl;
        Vec3d q = p - n * Vec3d.Dot(p, n);
        double ql = q.Length;
        if (ql > Eps)
        {
            q /= ql;
            if (Vec3d.Dot(Vec3d.Cross(a, q), n) >= 0 && Vec3d.Dot(Vec3d.Cross(q, b), n) >= 0) return q;
        }
        return Vec3d.AngleBetween(p, a) <= Vec3d.AngleBetween(p, b) ? a : b;
    }

    /// <summary>Angle from p to the nearest point of the arc a..b (a == b allowed).</summary>
    public static double PointArcDistance(Vec3d p, Vec3d a, Vec3d b) => Vec3d.AngleBetween(p, NearestOnArc(p, a, b));

    /// <summary>True if the arcs a..b and c..d (each the shorter way) share a point other than by colinear overlap.</summary>
    public static bool ArcsCross(Vec3d a, Vec3d b, Vec3d c, Vec3d d)
    {
        Vec3d n1 = Vec3d.Cross(a, b), n2 = Vec3d.Cross(c, d);
        if (n1.Length < Eps || n2.Length < Eps) return false;
        Vec3d t = Vec3d.Cross(n1, n2);
        double tl = t.Length;
        if (tl < Eps) return false;
        t /= tl;
        return OnArc(t, a, b, n1) && OnArc(t, c, d, n2) || OnArc(-t, a, b, n1) && OnArc(-t, c, d, n2);
    }

    private static bool OnArc(Vec3d s, Vec3d a, Vec3d b, Vec3d n) =>
        Vec3d.Dot(Vec3d.Cross(a, s), n) >= 0 && Vec3d.Dot(Vec3d.Cross(s, b), n) >= 0;
}

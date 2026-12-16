namespace EarthStream.Core;

/// <summary>
/// Where a page sits: its (u, v) rectangle on the face and a bounding cap on the unit sphere.
/// </summary>
/// <param name="U0">Inclusive lower u.</param>
/// <param name="V0">Inclusive lower v.</param>
/// <param name="U1">Exclusive upper u.</param>
/// <param name="V1">Exclusive upper v.</param>
/// <param name="CentreDirection">Unit direction of the page centre.</param>
/// <param name="CapAngle">Largest angle (radians) from the centre direction to any point of the page.</param>
public readonly record struct PageBounds(double U0, double V0, double U1, double V1, Vec3d CentreDirection, double CapAngle)
{
    public double CentreU => 0.5 * (U0 + U1);
    public double CentreV => 0.5 * (V0 + V1);
    public bool ContainsUv(double u, double v) => u >= U0 && u < U1 && v >= V0 && v < V1;
}

/// <summary>Geometry helpers for pages: bounds, texel sizes and neighbours across face edges.</summary>
public static class PageGeometry
{
    public static PageBounds GetBounds(PageKey key)
    {
        double size = 1.0 / key.PagesPerEdge;
        double u0 = key.X * size, v0 = key.Y * size;
        double u1 = u0 + size, v1 = v0 + size;
        var centre = CubeMap.FaceUvToDirection(key.Face, 0.5 * (u0 + u1), 0.5 * (v0 + v1));

        // Page edges are lines of constant u or v on the face plane, i.e. great-circle arcs on the sphere.
        // The page is convex and lies within 55° of its centre, so the farthest point is a corner. Compare
        // chord lengths (cheap) and convert only the longest to an angle; the chord form 2·asin(c/2) stays
        // accurate for the micro-radian caps of deep levels.
        double chord = 0;
        chord = Math.Max(chord, ChordLength(centre, CubeMap.FaceUvToCubePoint(key.Face, u0, v0)));
        chord = Math.Max(chord, ChordLength(centre, CubeMap.FaceUvToCubePoint(key.Face, u1, v0)));
        chord = Math.Max(chord, ChordLength(centre, CubeMap.FaceUvToCubePoint(key.Face, u0, v1)));
        chord = Math.Max(chord, ChordLength(centre, CubeMap.FaceUvToCubePoint(key.Face, u1, v1)));
        return new PageBounds(u0, v0, u1, v1, centre, ChordToAngle(chord));
    }

    /// <summary>Distance between unit vector <paramref name="unit"/> and the normalised <paramref name="p"/>.</summary>
    private static double ChordLength(Vec3d unit, Vec3d p) => (unit - p / p.Length).Length;

    /// <summary>Angle subtended by a chord of the unit sphere.</summary>
    internal static double ChordToAngle(double chord) => 2.0 * Math.Asin(Math.Min(1.0, 0.5 * chord));

    /// <summary>
    /// Angle between two unit vectors via the chord. Cheaper than atan2(|a×b|, a·b) and as accurate except
    /// within ~1e-8 rad of antipodal, which no caller cares about.
    /// </summary>
    internal static double AngleBetweenUnit(Vec3d a, Vec3d b) => ChordToAngle((a - b).Length);

    /// <summary>
    /// Largest ground size of one texel anywhere in the page. Texels shrink away from the face centre, so the
    /// largest is at the page point nearest the face centre.
    /// </summary>
    public static double MaxTexelSize(PageKey key, double radius = CubeMap.EarthRadiusMeters)
    {
        double size = 1.0 / key.PagesPerEdge;
        double u = Math.Clamp(0.5, key.X * size, (key.X + 1) * size);
        double v = Math.Clamp(0.5, key.Y * size, (key.Y + 1) * size);
        return CubeMap.TexelSize(key.Level, u, v, radius);
    }

    /// <summary>
    /// The same-level page next to <paramref name="key"/> in direction (dx, dy), each in {-1, 0, 1}.
    /// Inside a face this is plain index arithmetic. Across a face edge we take a point just past the middle
    /// of the shared edge (or just past the corner, for diagonals) on this face's extended plane, turn it into
    /// a direction and find the page containing it on whichever face it lands. The game's faces meet edge to
    /// edge, so that page shares the edge with ours.
    /// <para>
    /// At a cube corner only three faces meet, so a diagonal step across the corner lands on one of the two
    /// edge neighbours; <see cref="Neighbours8"/> de-duplicates.
    /// </para>
    /// </summary>
    public static PageKey Neighbour(PageKey key, int dx, int dy)
    {
        if (dx is < -1 or > 1 || dy is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(dx), "steps must be -1, 0 or 1");
        int n = key.PagesPerEdge;
        int nx = key.X + dx, ny = key.Y + dy;
        if (nx >= 0 && nx < n && ny >= 0 && ny < n) return new PageKey(key.Face, key.Level, nx, ny);

        // Step a tiny fraction of a page beyond our edge so the point is unambiguously on the other side,
        // but nowhere near the far side of the neighbouring page.
        const double nudge = 1e-4;
        double size = 1.0 / n;
        double u = (key.X + 0.5 + dx * (0.5 + nudge)) * size;
        double v = (key.Y + 0.5 + dy * (0.5 + nudge)) * size;
        var dir = CubeMap.FaceUvToCubePoint(key.Face, u, v);
        return PageKey.FromDirection(dir, key.Level);
    }

    /// <summary>The distinct pages around <paramref name="key"/>: up to 8, fewer next to a cube corner.</summary>
    /// <remarks>At level 0 a face's neighbours are the four adjacent faces.</remarks>
    public static IEnumerable<PageKey> Neighbours8(PageKey key)
    {
        var seen = new HashSet<ulong> { key.Value };
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            var nb = Neighbour(key, dx, dy);
            if (seen.Add(nb.Value)) yield return nb;
        }
    }

    /// <summary>The four edge-sharing neighbours, in order -x, +x, -y, +y.</summary>
    public static PageKey[] Neighbours4(PageKey key) =>
        [Neighbour(key, -1, 0), Neighbour(key, 1, 0), Neighbour(key, 0, -1), Neighbour(key, 0, 1)];
}

namespace EarthStream.Core;

/// <summary>
/// Cube-face addressing exactly as the game does it (docs/format.md §1).
/// <para>
/// Forward mapping mirrors <c>DirectionToCubemap</c> (KSAsource.cs:16419-16460, SamplingFunctions.glsl:195-230):
/// pick the dominant axis (ties resolved X, then Y, then Z, because the game tests with <c>&gt;=</c> in that
/// order), divide the two remaining components by it (gnomonic projection) and map [-1, 1] to [0, 1].
/// The inverse mirrors <c>CalculateUnitNormalFromCubemapFace</c> (KSAsource.cs:16480-16492).
/// </para>
/// <para>
/// Throughout, <c>a = 2u - 1</c> and <c>b = 2v - 1</c> are the face-plane coordinates in [-1, 1].
/// </para>
/// </summary>
public static class CubeMap
{
    public const int FaceCount = 6;

    /// <summary>Earth's MeanRadius from Content/Core/Astronomicals.xml (6371 km).</summary>
    public const double EarthRadiusMeters = 6_371_000.0;

    /// <summary>
    /// Direction (any length, non-zero) to face and (u, v) in [0, 1]. The arithmetic order matches the
    /// game's double path: (component / |dominant|) * 0.5 + 0.5.
    /// </summary>
    public static int DirectionToFaceUv(Vec3d dir, out double u, out double v)
    {
        double ax = Math.Abs(dir.X), ay = Math.Abs(dir.Y), az = Math.Abs(dir.Z);
        int face;
        double a, b;
        if (ax >= ay && ax >= az)
        {
            if (dir.X > 0.0) { face = 0; a = -dir.Z / ax; b = -dir.Y / ax; }
            else { face = 1; a = dir.Z / ax; b = -dir.Y / ax; }
        }
        else if (ay >= ax && ay >= az)
        {
            if (dir.Y > 0.0) { face = 2; a = dir.X / ay; b = dir.Z / ay; }
            else { face = 3; a = dir.X / ay; b = -dir.Z / ay; }
        }
        else if (dir.Z > 0.0) { face = 4; a = dir.X / az; b = -dir.Y / az; }
        else { face = 5; a = -dir.X / az; b = -dir.Y / az; }

        u = a * 0.5 + 0.5;
        v = b * 0.5 + 0.5;
        return face;
    }

    /// <summary>
    /// Point on the cube surface (not normalised) for a face and (u, v). Values of u, v outside [0, 1]
    /// extend the face's plane, which is how page neighbours and gutters cross face edges.
    /// </summary>
    public static Vec3d FaceUvToCubePoint(int face, double u, double v)
    {
        double a = u * 2.0 - 1.0;
        double b = v * 2.0 - 1.0;
        return face switch
        {
            0 => new Vec3d(1.0, -b, -a),
            1 => new Vec3d(-1.0, -b, a),
            2 => new Vec3d(a, 1.0, b),
            3 => new Vec3d(a, -1.0, -b),
            4 => new Vec3d(a, -b, 1.0),
            5 => new Vec3d(-a, -b, -1.0),
            _ => throw new ArgumentOutOfRangeException(nameof(face), face, "face must be 0..5"),
        };
    }

    /// <summary>Unit direction for a face and (u, v).</summary>
    public static Vec3d FaceUvToDirection(int face, double u, double v) => FaceUvToCubePoint(face, u, v).Normalized();

    /// <summary>
    /// CCF unit direction from geodetic latitude/longitude in degrees, east positive (format.md §1;
    /// same formula as the game's <c>GetDirCcfFromLatLon</c>, KSAsource.cs:13227).
    /// </summary>
    public static Vec3d LatLonToDirection(double latitudeDeg, double longitudeDeg)
    {
        double lat = latitudeDeg * (Math.PI / 180.0);
        double lon = longitudeDeg * (Math.PI / 180.0);
        double c = Math.Cos(lat);
        return new Vec3d(c * Math.Cos(lon), c * Math.Sin(lon), Math.Sin(lat));
    }

    /// <summary>Latitude/longitude in degrees for any non-zero direction. Longitude is in (-180, 180].</summary>
    public static (double LatitudeDeg, double LongitudeDeg) DirectionToLatLon(Vec3d dir)
    {
        double horizontal = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
        double lat = Math.Atan2(dir.Z, horizontal);
        double lon = Math.Atan2(dir.Y, dir.X);
        return (lat * (180.0 / Math.PI), lon * (180.0 / Math.PI));
    }

    /// <summary>
    /// Ground size of one payload texel at the face centre: 2R / (240 · 2^L) (format.md §2).
    /// </summary>
    public static double TexelSizeAtFaceCentre(int level, double radius = EarthRadiusMeters) =>
        2.0 * radius / (PageLayout.PayloadSize * Math.Pow(2.0, level));

    /// <summary>
    /// How much smaller than at the face centre a texel is at (u, v), separately along u and along v.
    /// For the gnomonic point p = (a, b, 1)/√(1+a²+b²), |∂p/∂a| = √(1+b²)/(1+a²+b²) and symmetrically for b.
    /// Both are 1 at the centre and fall to √2/3 ≈ 0.47 at the corners.
    /// </summary>
    public static (double AlongU, double AlongV) GnomonicStretch(double u, double v)
    {
        double a = u * 2.0 - 1.0;
        double b = v * 2.0 - 1.0;
        double q = 1.0 + a * a + b * b;
        return (Math.Sqrt(1.0 + b * b) / q, Math.Sqrt(1.0 + a * a) / q);
    }

    /// <summary>Largest ground size (metres) of a level-L texel at (u, v): the conservative value for LOD.</summary>
    public static double TexelSize(int level, double u, double v, double radius = EarthRadiusMeters)
    {
        var (su, sv) = GnomonicStretch(u, v);
        return TexelSizeAtFaceCentre(level, radius) * Math.Max(su, sv);
    }

    /// <summary>
    /// Coarsest level whose texels at (u, v) are no larger than <paramref name="requiredMeters"/>,
    /// clamped to [minLevel, maxLevel].
    /// </summary>
    public static int LevelForTexelSize(double requiredMeters, double u, double v, int minLevel, int maxLevel,
        double radius = EarthRadiusMeters)
    {
        if (!(requiredMeters > 0)) return maxLevel;
        var (su, sv) = GnomonicStretch(u, v);
        double centreTexelAtL0 = 2.0 * radius / PageLayout.PayloadSize * Math.Max(su, sv);
        // texel(L) = centreTexelAtL0 / 2^L <= required  <=>  L >= log2(centreTexelAtL0 / required)
        double exact = Math.Log2(centreTexelAtL0 / requiredMeters);
        int level = (int)Math.Ceiling(exact - 1e-12);
        return Math.Clamp(level, minLevel, maxLevel);
    }

    /// <summary>The outward axis of a face (0 +X, 1 -X, 2 +Y, 3 -Y, 4 +Z, 5 -Z).</summary>
    public static Vec3d FaceAxis(int face) => face switch
    {
        0 => new Vec3d(1, 0, 0),
        1 => new Vec3d(-1, 0, 0),
        2 => new Vec3d(0, 1, 0),
        3 => new Vec3d(0, -1, 0),
        4 => new Vec3d(0, 0, 1),
        5 => new Vec3d(0, 0, -1),
        _ => throw new ArgumentOutOfRangeException(nameof(face), face, "face must be 0..5"),
    };

    /// <summary>
    /// (u, v) of <paramref name="dir"/> on the plane of <paramref name="face"/>, extended past the face if need be:
    /// the same per-face projection as <see cref="DirectionToFaceUv"/>, but for a chosen face (so the result can lie
    /// outside [0, 1]). False, with u = v = NaN, when the direction does not point into that face's half-space.
    /// </summary>
    public static bool DirectionToUvOnFace(Vec3d dir, int face, out double u, out double v)
    {
        double q = Vec3d.Dot(dir, FaceAxis(face));
        if (!(q > 0))
        {
            u = v = double.NaN;
            return false;
        }
        double a, b;
        switch (face)
        {
            case 0: a = -dir.Z / q; b = -dir.Y / q; break;
            case 1: a = dir.Z / q; b = -dir.Y / q; break;
            case 2: a = dir.X / q; b = dir.Z / q; break;
            case 3: a = dir.X / q; b = -dir.Z / q; break;
            case 4: a = dir.X / q; b = -dir.Y / q; break;
            default: a = -dir.X / q; b = -dir.Y / q; break;
        }
        u = a * 0.5 + 0.5;
        v = b * 0.5 + 0.5;
        return true;
    }

    /// <summary>Edges of a face, in the order <see cref="EdgeNeighbour"/> uses: u = 0, u = 1, v = 0, v = 1.</summary>
    public enum Edge { U0 = 0, U1 = 1, V0 = 2, V1 = 3 }

    private static readonly int[] EdgeTable = BuildEdgeTable();

    /// <summary>The face across <paramref name="edge"/> of <paramref name="face"/>.</summary>
    public static int EdgeNeighbour(int face, Edge edge) => EdgeTable[face * 4 + (int)edge];

    /// <summary>Derived once from the mapping itself: step just past the middle of each edge and see where it lands.</summary>
    private static int[] BuildEdgeTable()
    {
        var table = new int[FaceCount * 4];
        for (int f = 0; f < FaceCount; f++)
        {
            table[f * 4 + 0] = DirectionToFaceUv(FaceUvToCubePoint(f, -1e-3, 0.5), out _, out _);
            table[f * 4 + 1] = DirectionToFaceUv(FaceUvToCubePoint(f, 1 + 1e-3, 0.5), out _, out _);
            table[f * 4 + 2] = DirectionToFaceUv(FaceUvToCubePoint(f, 0.5, -1e-3), out _, out _);
            table[f * 4 + 3] = DirectionToFaceUv(FaceUvToCubePoint(f, 0.5, 1 + 1e-3), out _, out _);
        }
        return table;
    }
}

using System.Runtime.CompilerServices;

namespace EarthStream.Predict;

/// <summary>
/// A small double-precision 3-vector. The predictor keeps its own type so it has no dependency on the game's
/// math library; the mod converts at the snapshot boundary.
/// </summary>
public readonly record struct Vec3d(double X, double Y, double Z)
{
    public static readonly Vec3d Zero = new(0, 0, 0);
    public static readonly Vec3d UnitX = new(1, 0, 0);
    public static readonly Vec3d UnitY = new(0, 1, 0);
    public static readonly Vec3d UnitZ = new(0, 0, 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator +(Vec3d a, Vec3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator -(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator -(Vec3d a) => new(-a.X, -a.Y, -a.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator *(Vec3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator *(double s, Vec3d a) => new(a.X * s, a.Y * s, a.Z * s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator /(Vec3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Dot(Vec3d a, Vec3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d Cross(Vec3d a, Vec3d b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    public double LengthSquared
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => X * X + Y * Y + Z * Z;
    }

    public double Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Math.Sqrt(X * X + Y * Y + Z * Z);
    }

    /// <summary>Unit vector, or zero when the length is zero or not finite.</summary>
    public Vec3d NormalizedOrZero()
    {
        double len = Length;
        return len > 0 && double.IsFinite(len) ? this / len : Zero;
    }

    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

    public static double Distance(Vec3d a, Vec3d b) => (a - b).Length;

    /// <summary>Angle between two vectors in radians, robust near 0 and pi (atan2 of cross and dot).</summary>
    public static double AngleBetween(Vec3d a, Vec3d b) => Math.Atan2(Cross(a, b).Length, Dot(a, b));

    /// <summary>Rotates <paramref name="v"/> about the unit <paramref name="axis"/> by <paramref name="angle"/> (right hand).</summary>
    public static Vec3d RotateAbout(Vec3d v, Vec3d axis, double angle)
    {
        // Rodrigues' rotation formula.
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return v * c + Cross(axis, v) * s + axis * (Dot(axis, v) * (1 - c));
    }

    /// <summary>Any unit vector perpendicular to the unit vector <paramref name="n"/>.</summary>
    public static Vec3d AnyPerpendicular(Vec3d n)
    {
        // Cross with the world axis least aligned with n, so the result is never degenerate.
        Vec3d helper = Math.Abs(n.X) < 0.6 ? UnitX : Math.Abs(n.Y) < 0.6 ? UnitY : UnitZ;
        return Cross(n, helper).NormalizedOrZero();
    }

    public override string ToString() => $"({X:G9}, {Y:G9}, {Z:G9})";
}

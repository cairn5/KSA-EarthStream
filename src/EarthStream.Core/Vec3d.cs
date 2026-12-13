namespace EarthStream.Core;

/// <summary>
/// Minimal double-precision 3-vector. The core deliberately avoids the game's numerics types so it
/// stays testable without the game; the mod converts at the boundary.
/// </summary>
public readonly record struct Vec3d(double X, double Y, double Z)
{
    public static Vec3d Zero => default;

    public static Vec3d operator +(Vec3d a, Vec3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3d operator -(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3d operator -(Vec3d a) => new(-a.X, -a.Y, -a.Z);
    public static Vec3d operator *(Vec3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Vec3d operator *(double s, Vec3d a) => new(a.X * s, a.Y * s, a.Z * s);
    public static Vec3d operator /(Vec3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public double LengthSquared => X * X + Y * Y + Z * Z;

    public Vec3d Normalized()
    {
        double len = Length;
        return len > 0 ? this / len : this;
    }

    public static double Dot(Vec3d a, Vec3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Vec3d Cross(Vec3d a, Vec3d b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    /// <summary>
    /// Angle between two (not necessarily unit) vectors in radians. Uses atan2(|a×b|, a·b), which
    /// stays accurate for tiny angles where acos(dot) would lose everything below ~1e-8 rad.
    /// </summary>
    public static double AngleBetween(Vec3d a, Vec3d b) => Math.Atan2(Cross(a, b).Length, Dot(a, b));

    public override string ToString() => $"({X:R}, {Y:R}, {Z:R})";
}

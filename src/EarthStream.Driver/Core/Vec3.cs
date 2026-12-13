namespace EarthStream.Driver.Core;

/// <summary>
/// Minimal double-precision vector so the pure driver logic (and its tests) need no game assembly.
/// The game host converts Brutal.Numerics.double3 to and from this at the boundary.
/// </summary>
public readonly record struct Vec3(double X, double Y, double Z)
{
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(double s, Vec3 v) => new(s * v.X, s * v.Y, s * v.Z);
    public static Vec3 operator *(Vec3 v, double s) => s * v;

    public static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public double Length => Math.Sqrt(Dot(this, this));

    /// <summary>Unit vector, or zero for a zero-length input (callers treat zero as "undefined").</summary>
    public Vec3 Normalized()
    {
        double len = Length;
        return len > 0.0 ? new Vec3(X / len, Y / len, Z / len) : default;
    }
}

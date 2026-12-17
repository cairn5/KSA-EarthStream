using EarthStream.Core.Buildings;

namespace EarthStream.Core.Props;

public enum PropKind { Car, Van, Container20, Container40 }

/// <summary>One prop on the ground of a block: where, which way its front points (radians, anticlockwise from east), colour.</summary>
/// <param name="Colour">A cell of the city texture's roof colours (<see cref="CityGrid.Roofs"/>).</param>
public readonly record struct Prop(PropKind Kind, double East, double North, double Heading, int Colour);

/// <summary>
/// Cars, vans and shipping containers made by rule (design 08, F6), in the city texture: no models and no textures of their
/// own, so they go into the same mesh space and the same draw call as the buildings. Near: a body and a cabin with dark
/// glass. Far: one box.
/// </summary>
public static class PropMesh
{
    public const int NearVertices = 40, FarVertices = 20;

    /// <summary>Roof colour cells of glass and rubber.</summary>
    private const int Glass = 0;

    /// <summary>Length, width and height in metres.</summary>
    public static (double Length, double Width, double Height) Size(PropKind kind) => kind switch
    {
        PropKind.Car => (4.4, 1.8, 1.45),
        PropKind.Van => (5.4, 2.0, 2.3),
        PropKind.Container20 => (6.06, 2.44, 2.59),
        _ => (12.19, 2.44, 2.59),
    };

    public const double FenceM = 2.1, PostEveryM = 3;

    /// <summary>A chain-link fence: posts, a top rail and line wires, over the ground at every post. Up, east, north in the block's frame.</summary>
    public static void Fence(List<MeshVertex> vertices, List<uint> indices, IReadOnlyList<Vec3d> posts)
    {
        const int Galvanised = 6;
        var mesh = new SolidWriter(vertices, indices);
        Vec3d up = new(1, 0, 0);
        for (int i = 0; i < posts.Count; i++)
        {
            mesh.Beam(posts[i] - up * 0.4, posts[i] + up * FenceM, 0.07, 0.06, Galvanised, 4);
            if (i == 0) continue;
            foreach (double at in new[] { FenceM - 0.05, 1.05, 0.12 })
                mesh.Beam(posts[i - 1] + up * at, posts[i] + up * at, at > 2 ? 0.05 : 0.025, at > 2 ? 0.05 : 0.025, Galvanised, 3);
        }
    }

    /// <summary>Adds one prop, standing at height <paramref name="ground"/> over the block's plane.</summary>
    public static void Add(List<MeshVertex> vertices, List<uint> indices, Prop prop, double ground, bool far)
    {
        var mesh = new SolidWriter(vertices, indices);
        var (length, width, height) = Size(prop.Kind);
        double x = length / 2, y = width / 2, cos = Math.Cos(prop.Heading), sin = Math.Sin(prop.Heading);
        bool box = far || prop.Kind is PropKind.Container20 or PropKind.Container40;
        if (box)
        {
            Frustum((-x, x, y, 0), (-x, x, y, height), prop.Colour, prop.Colour);
            return;
        }
        // The wheels are the dark gap under the body: nothing smaller shows from the air.
        double waist = prop.Kind == PropKind.Car ? 0.85 : 1.15;
        var (back, front, backTop, frontTop) = prop.Kind == PropKind.Car ? (-0.92, 0.45, -0.62, 0.12) : (-0.99, 0.72, -0.97, 0.45);
        Frustum((-x, x, y, 0.2), (-x, x, y, waist), prop.Colour, prop.Colour);
        Frustum((back * x, front * x, y * 0.94, waist), (backTop * x, frontTop * x, y * 0.78, height), prop.Kind == PropKind.Car ? Glass : prop.Colour, prop.Colour);

        void Frustum((double Back, double Front, double Half, double Up) low, (double Back, double Front, double Half, double Up) top, int side, int lid)
        {
            Vec3d[] a = [Turn(low.Back, -low.Half, low.Up), Turn(low.Front, -low.Half, low.Up), Turn(low.Front, low.Half, low.Up), Turn(low.Back, low.Half, low.Up)];
            Vec3d[] b = [Turn(top.Back, -top.Half, top.Up), Turn(top.Front, -top.Half, top.Up), Turn(top.Front, top.Half, top.Up), Turn(top.Back, top.Half, top.Up)];
            for (int i = 0; i < 4; i++) mesh.Face(a[i], a[(i + 1) % 4], b[(i + 1) % 4], b[i], side);
            mesh.Face(b[0], b[1], b[2], b[3], lid);
        }

        Vec3d Turn(double px, double py, double up) => new(ground + up, prop.East + px * cos - py * sin, prop.North + px * sin + py * cos);
    }
}

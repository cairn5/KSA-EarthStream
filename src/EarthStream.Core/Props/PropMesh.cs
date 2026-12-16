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

    /// <summary>Adds one prop, standing at height <paramref name="ground"/> over the block's plane.</summary>
    public static void Add(List<MeshVertex> vertices, List<uint> indices, Prop prop, double ground, bool far)
    {
        var (length, width, height) = Size(prop.Kind);
        double x = length / 2, y = width / 2;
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
            (double X, double Y, double Up)[] a = [(low.Back, -low.Half, low.Up), (low.Front, -low.Half, low.Up), (low.Front, low.Half, low.Up), (low.Back, low.Half, low.Up)];
            (double X, double Y, double Up)[] b = [(top.Back, -top.Half, top.Up), (top.Front, -top.Half, top.Up), (top.Front, top.Half, top.Up), (top.Back, top.Half, top.Up)];
            for (int i = 0; i < 4; i++) Face(a[i], a[(i + 1) % 4], b[(i + 1) % 4], b[i], side);
            Face(b[0], b[1], b[2], b[3], lid);
        }

        void Face((double X, double Y, double Up) p, (double X, double Y, double Up) q, (double X, double Y, double Up) r, (double X, double Y, double Up) s, int cell)
        {
            var (a, b, c, d) = (Turn(p), Turn(q), Turn(r), Turn(s));
            Vec3d n = Vec3d.Cross(b - a, d - a).Normalized();
            uint o = (uint)vertices.Count;
            // A little of the colour's cell, not a point of it: the shader needs a direction.
            const double cellW = (double)CityMesh.TextureWidth / CityMesh.RoofColumns, cellH = (double)CityMesh.BandRows / CityMesh.RoofRows;
            double u = (cell % CityMesh.RoofColumns + 0.5) * cellW, v = CityMesh.RoofBand * CityMesh.BandRows + (cell / CityMesh.RoofColumns + 0.5) * cellH;
            Put(a, u - 4, v + 4);
            Put(b, u + 4, v + 4);
            Put(c, u + 4, v - 4);
            Put(d, u - 4, v - 4);
            indices.AddRange([o, o + 1, o + 2, o, o + 2, o + 3]);

            void Put(Vec3d at, double tu, double tv) => vertices.Add(new MeshVertex
            {
                X = (float)at.X, Y = (float)at.Y, Z = (float)at.Z, Nx = (float)n.X, Ny = (float)n.Y, Nz = (float)n.Z,
                U = (float)(tu / CityMesh.TextureWidth), V = (float)(tv / CityMesh.TextureHeight),
            });
        }

        Vec3d Turn((double X, double Y, double Up) p)
        {
            double c = Math.Cos(prop.Heading), s = Math.Sin(prop.Heading);
            return new Vec3d(ground + p.Up, prop.East + p.X * c - p.Y * s, prop.North + p.X * s + p.Y * c);
        }
    }
}

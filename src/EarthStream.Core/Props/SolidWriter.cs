using EarthStream.Core.Buildings;

namespace EarthStream.Core.Props;

/// <summary>
/// Plain flat-shaded solids in one colour of the city texture (<see cref="CityGrid.Roofs"/>), in a block's frame: x up,
/// y east, z north.
/// </summary>
internal sealed class SolidWriter(List<MeshVertex> vertices, List<uint> indices)
{
    private const double CellW = (double)CityMesh.TextureWidth / CityMesh.RoofColumns, CellH = (double)CityMesh.BandRows / CityMesh.RoofRows;

    /// <summary>A flat quad; its corners run anticlockwise seen from outside.</summary>
    public void Face(Vec3d a, Vec3d b, Vec3d c, Vec3d d, int cell)
    {
        // A little of the colour's cell, not a point of it: the shader needs a direction.
        double u = (cell % CityMesh.RoofColumns + 0.5) * CellW, v = CityMesh.RoofBand * CityMesh.BandRows + (cell / CityMesh.RoofColumns + 0.5) * CellH;
        Face(a, b, c, d, u, v, 4);
    }

    /// <summary>A box in the texture's red patch, which glows at night where buildings do.</summary>
    public void Beacon(Vec3d at, double size)
    {
        double h = size / 2;
        Vec3d[] low = [at + new Vec3d(0, -h, -h), at + new Vec3d(0, h, -h), at + new Vec3d(0, h, h), at + new Vec3d(0, -h, h)];
        var up = new Vec3d(size, 0, 0);
        for (int i = 0; i < 4; i++) Face(low[i], low[(i + 1) % 4], low[(i + 1) % 4] + up, low[i] + up, CityMesh.BeaconX, CityMesh.BeaconY, 2);
        Face(low[0] + up, low[1] + up, low[2] + up, low[3] + up, CityMesh.BeaconX, CityMesh.BeaconY, 2);
    }

    private void Face(Vec3d a, Vec3d b, Vec3d c, Vec3d d, double u, double v, double reach)
    {
        Vec3d n = Vec3d.Cross(c - a, d - b);
        if (n.Length < 1e-9) return;
        n = n.Normalized();
        uint o = (uint)vertices.Count;
        Put(a, u - reach, v + reach);
        Put(b, u + reach, v + reach);
        Put(c, u + reach, v - reach);
        Put(d, u - reach, v - reach);
        indices.AddRange([o, o + 1, o + 2, o, o + 2, o + 3]);

        void Put(Vec3d at, double tu, double tv) => vertices.Add(new MeshVertex
        {
            X = (float)at.X, Y = (float)at.Y, Z = (float)at.Z, Nx = (float)n.X, Ny = (float)n.Y, Nz = (float)n.Z,
            U = (float)(tu / CityMesh.TextureWidth), V = (float)(tv / CityMesh.TextureHeight),
        });
    }

    /// <summary>A beam between two points, open at its ends, with <paramref name="sides"/> sides; it may narrow.</summary>
    public void Beam(Vec3d from, Vec3d to, double widthFrom, double widthTo, int cell, int sides = 3)
    {
        Vec3d along = (to - from).Normalized();
        Vec3d side = Vec3d.Cross(along, Math.Abs(along.X) > 0.9 ? new Vec3d(0, 1, 0) : new Vec3d(1, 0, 0)).Normalized();
        Tube(from, to, side * (widthFrom / 2), Vec3d.Cross(along, side) * (widthFrom / 2), side * (widthTo / 2), Vec3d.Cross(along, side) * (widthTo / 2), cell, sides);
    }

    /// <summary>A tube between two ellipses given by their half axes; a x b points along it.</summary>
    public void Tube(Vec3d from, Vec3d to, Vec3d a0, Vec3d b0, Vec3d a1, Vec3d b1, int cell, int sides)
    {
        for (int i = 0; i < sides; i++)
        {
            var (c, s) = Turn(i, sides);
            var (d, t) = Turn(i + 1, sides);
            Face(from + a0 * c + b0 * s, from + a0 * d + b0 * t, to + a1 * d + b1 * t, to + a1 * c + b1 * s, cell);
        }
    }

    /// <summary>An upright round body from its outline: radius and height over <paramref name="foot"/>, from the foot up.</summary>
    public void Round(Vec3d foot, ReadOnlySpan<(double Radius, double Up)> outline, int cell, int sides)
    {
        var (a, b) = (new Vec3d(0, 1, 0), new Vec3d(0, 0, 1));
        for (int i = 1; i < outline.Length; i++)
        {
            var (low, high) = (outline[i - 1], outline[i]);
            Tube(foot + new Vec3d(low.Up, 0, 0), foot + new Vec3d(high.Up, 0, 0), a * low.Radius, b * low.Radius, a * high.Radius, b * high.Radius, cell, sides);
        }
    }

    /// <summary>As <see cref="Round"/>, shaded as one curved skin. Two points at one place in the outline make an edge there.</summary>
    public void Smooth(Vec3d foot, ReadOnlySpan<(double Radius, double Up)> outline, int cell, int sides)
    {
        double u = (cell % CityMesh.RoofColumns + 0.5) * CellW, v = CityMesh.RoofBand * CityMesh.BandRows + (cell / CityMesh.RoofColumns + 0.5) * CellH;
        uint first = (uint)vertices.Count;
        for (int i = 0; i < outline.Length; i++)
        {
            // Across the outline, from the points before and after that are not this one.
            var (from, to) = (i > 0 && outline[i - 1] != outline[i] ? outline[i - 1] : outline[i], i + 1 < outline.Length && outline[i + 1] != outline[i] ? outline[i + 1] : outline[i]);
            double run = to.Radius - from.Radius, rise = to.Up - from.Up, length = Math.Sqrt(run * run + rise * rise);
            var (outward, up) = (rise / length, -run / length);
            for (int k = 0; k <= sides; k++)
            {
                var (c, s) = Turn(k, sides);
                vertices.Add(new MeshVertex
                {
                    X = (float)(foot.X + outline[i].Up), Y = (float)(foot.Y + outline[i].Radius * c), Z = (float)(foot.Z + outline[i].Radius * s),
                    Nx = (float)up, Ny = (float)(outward * c), Nz = (float)(outward * s),
                    // A little way round its colour's cell: the shader needs a direction.
                    U = (float)((u - 4 + 8.0 * k / sides) / CityMesh.TextureWidth), V = (float)((v + 4 - 8.0 * i / (outline.Length - 1)) / CityMesh.TextureHeight),
                });
            }
        }
        uint ring = (uint)sides + 1;
        for (uint i = 0; i + 1 < outline.Length; i++)
        {
            if (outline[(int)i] == outline[(int)i + 1]) continue;
            for (uint k = first + i * ring; k < first + i * ring + sides; k++)
            {
                if (outline[(int)i].Radius > 0) indices.AddRange([k, k + 1, k + 1 + ring]);
                if (outline[(int)i + 1].Radius > 0) indices.AddRange([k, k + 1 + ring, k + ring]);
            }
        }
    }

    private static (double, double) Turn(int i, int sides) => (Math.Cos((i + 0.5) * 2 * Math.PI / sides), Math.Sin((i + 0.5) * 2 * Math.PI / sides));
}

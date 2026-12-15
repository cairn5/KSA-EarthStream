using System.Runtime.InteropServices;

namespace EarthStream.Core.Buildings;

/// <summary>One vertex of the game's interleaved mesh format: position, normal, texture coordinate.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MeshVertex
{
    public float X, Y, Z, Nx, Ny, Nz, U, V;
    public const int Size = 32;
}

/// <summary>How a wall looks: a band of the city texture (tools/buildings/make_city_atlas.py, in this order).</summary>
public enum WallStyle { PlasterLight, PlasterWarm, Brick, Concrete, Glass, Metal, House }

/// <summary>A mapped building: outline first, then holes, as latitude and longitude; height over its ground.</summary>
public sealed record CityBuilding(string Id, IReadOnlyList<LatLon>[] Rings, double HeightM, WallStyle Wall, bool Gable)
{
    /// <summary>Footprint area, m².</summary>
    public required double AreaM2 { get; init; }

    /// <summary>Middle of the footprint's box.</summary>
    public required LatLon Centre { get; init; }

    /// <summary>Drawn from far off (design 11 §3).</summary>
    public bool Large => AreaM2 >= 400 || HeightM >= 20;
}

/// <summary>Triangles of one block, in <see cref="Frame"/> (x up, y east, z north).</summary>
public sealed record CityBlockMesh(MeshVertex[] Vertices, uint[] Indices, SurfaceFrame Frame, double Radius, int Buildings, int Skipped)
{
    /// <summary>Where the roofs begin in <see cref="Indices"/> when they use the tile's photo; -1 = they are in the city texture.</summary>
    public int RoofStart { get; init; } = -1;

    /// <summary>From the lowest wall to the highest roof, metres.</summary>
    public double HeightM { get; init; }
}

/// <summary>
/// Turns mapped buildings into one mesh: walls with storeys from a texture band, flat roofs or simple gables, each
/// building standing on the terrain under it (<see cref="BasePlacement"/>). Pure: runs on any thread.
/// </summary>
public static class CityMesh
{
    // The city texture: 1024 x 2048, bands of 256 rows. A wall band is 8 storeys; a storey is 32 rows, so 10 px a metre.
    public const int TextureWidth = 1024, TextureHeight = 2048, BandRows = 256, Storeys = 8, RoofBand = 7, RoofColumns = 8, RoofRows = 4;
    public const double StoreyM = 3.2;
    private const double PixelsPerM = BandRows / (Storeys * StoreyM);
    private const double PlinthM = 8;

    /// <summary>A tile's roof photo reaches this far past the tile on each side, in tiles: roofs overhang it.</summary>
    public const double RoofMargin = 1.0 / 16;

    /// <summary>A place in the roof photo of a map tile: 0..1, right and down, held at the edge.</summary>
    public static (double U, double V) RoofTexture(double lat, double lon, int tileX, int tileY)
    {
        var (x, y) = CityGrid.Position(lat, lon);
        return (Math.Clamp((x - tileX + RoofMargin) / (1 + 2 * RoofMargin), 0, 1), Math.Clamp((y - tileY + RoofMargin) / (1 + 2 * RoofMargin), 0, 1));
    }

    /// <param name="centre">The block's middle: its frame stands on the ground there.</param>
    /// <param name="ground">Terrain height over the mean radius at a unit direction, metres.</param>
    /// <param name="roof">Roof colour cell of a building, 0..31.</param>
    /// <param name="minBaseM">Buildings whose ground is lower are under the sea: left out.</param>
    /// <param name="photoTile">Roofs take their colour from this map tile's photo (<see cref="RoofTexture"/>), as a part of their own.</param>
    /// <returns>Null when the terrain is not there yet.</returns>
    public static CityBlockMesh? Build(IReadOnlyList<CityBuilding> buildings, LatLon centre, double meanRadius,
        Func<Vec3d, double> ground, Func<CityBuilding, int> roof, double minBaseM = BasePlacement.MinBaseM, (int X, int Y)? photoTile = null)
    {
        double middle = ground(SurfaceFrame.DirCcf(centre.Lat, centre.Lon));
        if (!BasePlacement.LandmarkReadyAnyDatum(middle)) return null;
        var frame = SurfaceFrame.At(centre, meanRadius, middle);
        var mesh = new Builder();
        if (photoTile is { } tile)
            mesh.Photo = p =>
            {
                // Straight down, not along the block's own up: the two differ by metres at a block's edge.
                var (lat, lon) = CubeMap.DirectionToLatLon(frame.ToCcf(0, p.X, p.Y).Normalized());
                return RoofTexture(lat, lon, tile.X, tile.Y);
            };
        int built = 0, skipped = 0;
        foreach (var b in buildings)
        {
            if (Add(mesh, b, frame, meanRadius, middle, ground, roof(b), minBaseM)) built++;
            else skipped++;
        }
        float lowest = 0, highest = 0;
        foreach (MeshVertex v in mesh.Vertices) (lowest, highest) = (Math.Min(lowest, v.X), Math.Max(highest, v.X));
        return new CityBlockMesh([.. mesh.Vertices], [.. mesh.Indices, .. mesh.Roofs], frame, Math.Sqrt(mesh.RadiusSquared), built, skipped)
        {
            RoofStart = photoTile == null ? -1 : mesh.Indices.Count,
            HeightM = highest - lowest,
        };
    }

    private static bool Add(Builder mesh, CityBuilding b, SurfaceFrame frame, double meanRadius, double middle, Func<Vec3d, double> ground, int roof, double minBaseM)
    {
        var rings = new List<(double X, double Y)[]>();
        foreach (var ring in b.Rings)
        {
            var flat = new (double X, double Y)[ring.Count];
            for (int i = 0; i < flat.Length; i++)
            {
                EastNorth en = frame.ProjectEastNorth(SurfaceFrame.DirCcf(ring[i].Lat, ring[i].Lon) * (meanRadius + middle));
                flat[i] = (en.East, en.North);
            }
            var simple = Polygons.Simplify(flat, Math.Clamp(Math.Sqrt(b.AreaM2) * 0.03, 0.4, 1.2));
            if (simple.Length < 3) { if (rings.Count == 0) return false; continue; }
            // Anticlockwise outline, clockwise holes: then a wall's outside is always on the right.
            if (Polygons.SignedArea(simple) > 0 != (rings.Count == 0)) Array.Reverse(simple);
            rings.Add(simple);
        }
        if (rings.Count == 0) return false;

        // The ground at the corners (at most eight) and the middle.
        var outline = rings[0];
        int step = (outline.Length + 7) / 8;
        Span<double> heights = stackalloc double[9];
        int n = 0;
        heights[n++] = ground(SurfaceFrame.DirCcf(b.Centre.Lat, b.Centre.Lon));
        for (int i = 0; i < outline.Length && n < heights.Length; i += step) heights[n++] = ground(Direction(outline[i]));
        BaseResult at = BasePlacement.Compute(heights[..n], PlinthM, minBaseM);
        if (at.Status != BaseStatus.Ok) return false;

        // Height over the block's plane: the planet curves away under it.
        double floor = Vec3d.Dot(SurfaceFrame.DirCcf(b.Centre.Lat, b.Centre.Lon) * (meanRadius + at.Base) - frame.OriginCcf, frame.Up);
        double low = floor - Math.Clamp(at.Base - at.Min + 0.3, 0.3, PlinthM), eaves = floor + b.HeightM;
        // On level ground the wall itself goes down to the foundation; on a slope a plain strip does, so storeys stay level.
        double foot = floor - low > 1.2 ? floor : low;
        double ridge = 0;
        bool gable = b.Gable && rings.Count == 1 && outline.Length == 4 && IsBox(outline);
        if (gable)
        {
            double width = Math.Min(Length(outline[0], outline[1]), Length(outline[1], outline[2]));
            ridge = Math.Min(3.5, width * 0.32);
            eaves = Math.Max(floor + 2.2, eaves - ridge * 0.5); // a given height is usually the mean of the roof
        }

        double top = eaves - foot, storeys = Math.Max(1, Math.Round((eaves - floor) / StoreyM));
        double rowsPerM = b.Wall == WallStyle.Metal ? PixelsPerM : storeys * (BandRows / Storeys) / top;
        double along = Math.Abs(b.Centre.Lat * 7919 + b.Centre.Lon * 104729) % 1 * TextureWidth / PixelsPerM; // no two start alike
        foreach (var ring in rings)
            for (int i = 0; i < ring.Length; i++)
            {
                var p = ring[i];
                var q = ring[(i + 1) % ring.Length];
                along = mesh.Wall(p, q, low, foot, eaves, (int)b.Wall, rowsPerM, along);
            }

        if (gable) mesh.Gable(outline, eaves, ridge, roof, (int)b.Wall);
        else mesh.FlatRoof(rings, eaves, roof);
        return true;

        Vec3d Direction((double X, double Y) p) => frame.ToCcf(0, p.X, p.Y).Normalized();
    }

    private static double Length((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>Four corners, each within about 8 degrees of square.</summary>
    internal static bool IsBox((double X, double Y)[] p)
    {
        for (int i = 0; i < 4; i++)
        {
            var (ax, ay) = (p[(i + 1) % 4].X - p[i].X, p[(i + 1) % 4].Y - p[i].Y);
            var (bx, by) = (p[(i + 2) % 4].X - p[(i + 1) % 4].X, p[(i + 2) % 4].Y - p[(i + 1) % 4].Y);
            double c = (ax * bx + ay * by) / Math.Max(1e-9, Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by)));
            if (Math.Abs(c) > 0.14) return false;
        }
        return true;
    }

    private sealed class Builder
    {
        // A thread's lists are used again for its next block: growing new ones made megabytes of garbage each time.
        [ThreadStatic] private static (List<MeshVertex>, List<uint>, List<uint>)? _kept;
        public readonly List<MeshVertex> Vertices;
        public readonly List<uint> Indices, Roofs;

        public Builder()
        {
            (Vertices, Indices, Roofs) = _kept ??= ([], [], []);
            Vertices.Clear();
            Indices.Clear();
            Roofs.Clear();
        }

        /// <summary>Set: where a point of a roof is in the tile's photo.</summary>
        public Func<(double X, double Y), (double U, double V)>? Photo;
        public double RadiusSquared;

        /// <summary>A wall from the ground to the eaves, in pieces of at most eight storeys. Returns the texture position at its end.</summary>
        public double Wall((double X, double Y) p, (double X, double Y) q, double low, double floor, double top, int band, double rowsPerM, double along)
        {
            double dx = q.X - p.X, dy = q.Y - p.Y, length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 0.05) return along;
            float ny = (float)(dy / length), nz = (float)(-dx / length); // right of the way it runs
            float u0 = (float)(along * PixelsPerM / TextureWidth), u1 = (float)((along + length) * PixelsPerM / TextureWidth);
            double bottom = (band + 1) * BandRows - 0.5, piece = BandRows / rowsPerM;
            for (double from = floor; from < top - 0.01; from += piece)
            {
                double to = Math.Min(top, from + piece);
                // The lowest piece reaches down into the ground and repeats its last row there.
                if (from == floor && low < floor) Quad(low, floor, bottom, bottom - 0.5);
                Quad(from, to, bottom, Math.Max(bottom - (to - from) * rowsPerM, bottom - BandRows + 1));
            }
            return along + length;

            void Quad(double x0, double x1, double row0, double row1)
            {
                uint o = (uint)Vertices.Count;
                float v0 = (float)(row0 / TextureHeight), v1 = (float)(row1 / TextureHeight);
                Add(x0, p, 0, ny, nz, u0, v0);
                Add(x0, q, 0, ny, nz, u1, v0);
                Add(x1, q, 0, ny, nz, u1, v1);
                Add(x1, p, 0, ny, nz, u0, v1);
                Indices.AddRange([o, o + 1, o + 2, o, o + 2, o + 3]);
            }
        }

        public void FlatRoof(List<(double X, double Y)[]> rings, double height, int roof)
        {
            var triangles = Polygons.Triangulate(rings);
            uint o = (uint)Vertices.Count;
            foreach (var ring in rings)
                foreach (var p in ring)
                {
                    var (u, v) = RoofUv(p, roof);
                    Add(height, p, 1, 0, 0, u, v);
                }
            foreach (int t in triangles) Roofs.Add(o + (uint)t);
        }

        /// <summary>Two slopes over a box and the two wall triangles under them; the ridge runs the long way.</summary>
        public void Gable((double X, double Y)[] box, double eaves, double rise, int roof, int wall)
        {
            int s = Length(box[0], box[1]) >= Length(box[1], box[2]) ? 0 : 1;
            var (a, b, c, d) = (box[s], box[(s + 1) % 4], box[(s + 2) % 4], box[(s + 3) % 4]); // ab and cd are the long sides
            var r0 = ((a.X + d.X) / 2, (a.Y + d.Y) / 2);
            var r1 = ((b.X + c.X) / 2, (b.Y + c.Y) / 2);
            double half = Length(b, c) / 2, slope = Math.Sqrt(half * half + rise * rise);
            Slope(a, b, r1, r0);
            Slope(c, d, r0, r1);
            End(b, c, r1);
            End(d, a, r0);

            void Slope((double X, double Y) p, (double X, double Y) q, (double X, double Y) q1, (double X, double Y) p1)
            {
                double dx = q.X - p.X, dy = q.Y - p.Y, l = Math.Max(1e-6, Math.Sqrt(dx * dx + dy * dy));
                float up = (float)(half / slope), ny = (float)(dy / l * rise / slope), nz = (float)(-dx / l * rise / slope);
                uint o = (uint)Vertices.Count;
                foreach (var (at, h) in new[] { (p, eaves), (q, eaves), (q1, eaves + rise), (p1, eaves + rise) })
                {
                    var (u, v) = RoofUv(at, roof);
                    Add(h, at, up, ny, nz, u, v);
                }
                Roofs.AddRange([o, o + 1, o + 2, o, o + 2, o + 3]);
            }

            void End((double X, double Y) p, (double X, double Y) q, (double X, double Y) ridge)
            {
                double dx = q.X - p.X, dy = q.Y - p.Y, l = Math.Max(1e-6, Math.Sqrt(dx * dx + dy * dy));
                float ny = (float)(dy / l), nz = (float)(-dx / l);
                // The plain strip at the foot of the wall band.
                float v0 = (float)(((wall + 1) * BandRows - 1.0) / TextureHeight), v1 = (float)(((wall + 1) * BandRows - 4.0) / TextureHeight);
                uint o = (uint)Vertices.Count;
                Add(eaves, p, 0, ny, nz, 0, v0);
                Add(eaves, q, 0, ny, nz, (float)(l * PixelsPerM / TextureWidth), v0);
                Add(eaves + rise, ridge, 0, ny, nz, (float)(l / 2 * PixelsPerM / TextureWidth), v1);
                Indices.AddRange([o, o + 1, o + 2]);
            }
        }

        /// <summary>A roof's place in its colour cell: it wanders with the position, so the shader always has a direction.</summary>
        private (float U, float V) RoofUv((double X, double Y) p, int roof)
        {
            if (Photo != null)
            {
                var (pu, pv) = Photo(p);
                return ((float)pu, (float)pv);
            }
            const double cellW = (double)TextureWidth / RoofColumns, cellH = (double)BandRows / RoofRows;
            double x = (roof % RoofColumns + 0.5) * cellW + Math.Clamp(p.X * 0.015, -0.3 * cellW, 0.3 * cellW);
            double y = RoofBand * BandRows + (roof / RoofColumns + 0.5) * cellH + Math.Clamp(-p.Y * 0.015, -0.3 * cellH, 0.3 * cellH);
            return ((float)(x / TextureWidth), (float)(y / TextureHeight));
        }

        private void Add(double up, (double X, double Y) p, float nx, float ny, float nz, float u, float v)
        {
            RadiusSquared = Math.Max(RadiusSquared, up * up + p.X * p.X + p.Y * p.Y);
            Vertices.Add(new MeshVertex { X = (float)up, Y = (float)p.X, Z = (float)p.Y, Nx = nx, Ny = ny, Nz = nz, U = u, V = v });
        }
    }
}

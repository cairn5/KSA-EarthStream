using System.Runtime.InteropServices;

namespace EarthStream.Core.Buildings;

/// <summary>One vertex of the game's interleaved mesh format: position, normal, texture coordinate.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MeshVertex
{
    public float X, Y, Z, Nx, Ny, Nz, U, V;
    public const int Size = 32;
}

/// <summary>Triangles of one block, in <see cref="Frame"/> (x up, y east, z north).</summary>
public sealed record CityBlockMesh(MeshVertex[] Vertices, uint[] Indices, SurfaceFrame Frame, double Radius, int Buildings, int Skipped)
{
    /// <summary>Where the roofs begin in <see cref="Indices"/> when they use the tile's photo; -1 = they are in the city texture.</summary>
    public int RoofStart { get; init; } = -1;

    /// <summary>From the lowest wall to the highest roof, metres.</summary>
    public double HeightM { get; init; }

    /// <summary>How much is left out: <see cref="CityMesh.Full"/> to <see cref="CityMesh.FewBoxes"/>.</summary>
    public int Level { get; init; }
    public bool Far => Level > CityMesh.Full;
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

    /// <summary>Everything; plainer outlines; a box for each building; boxes without the smaller ones.</summary>
    public const int Full = 0, Plain = 1, Boxes = 2, FewBoxes = 3;
    /// <summary>A shed is left out of <see cref="Boxes"/>, a garage and a small cottage of <see cref="FewBoxes"/>: under a pixel or two there.</summary>
    public const double BoxFromM2 = 25, FewBoxFromM2 = 60;
    private const double PixelsPerM = BandRows / (Storeys * StoreyM);
    private const double PlinthM = 8;

    /// <summary>Buildings this high carry a red light on every corner of the roof.</summary>
    public const double BeaconFromM = 60;
    /// <summary>The red patch in the texture: where four roof colour cells meet, which no roof reaches.</summary>
    public const int BeaconX = TextureWidth / RoofColumns, BeaconY = RoofBand * BandRows + BandRows / RoofRows;
    private const double BeaconM = 1.4;
    private const int MostBeacons = 8;
    private const double FarBeaconM = 3;
    /// <summary>Rows at the foot of each wall band that hold the light of the street: only a wall's foot may use them.</summary>
    private const int FootRows = 2 * BandRows / Storeys;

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
    /// <param name="far">For blocks seen from kilometres away: plainer outlines and one roof light, a fraction of the memory.</param>
    /// <returns>Null when the terrain is not there yet.</returns>
    public static CityBlockMesh? Build(IReadOnlyList<CityBuilding> buildings, LatLon centre, double meanRadius,
        Func<Vec3d, double> ground, Func<CityBuilding, int> roof, double minBaseM = BasePlacement.MinBaseM, (int X, int Y)? photoTile = null, bool far = false)
    {
        double middle = ground(SurfaceFrame.DirCcf(centre.Lat, centre.Lon));
        if (!BasePlacement.LandmarkReadyAnyDatum(middle)) return null;
        var frame = SurfaceFrame.At(centre, meanRadius, middle);
        var mesh = new Builder();
        if (photoTile is { } tile) mesh.Photo = PhotoPlace(frame, tile);
        int built = 0, skipped = 0;
        foreach (var b in buildings)
        {
            if (Add(mesh, b, frame, meanRadius, middle, ground, roof(b), minBaseM, far)) built++;
            else skipped++;
        }
        float lowest = 0, highest = 0;
        foreach (MeshVertex v in mesh.Vertices) (lowest, highest) = (Math.Min(lowest, v.X), Math.Max(highest, v.X));
        return new CityBlockMesh([.. mesh.Vertices], [.. mesh.Indices, .. mesh.Roofs], frame, Math.Sqrt(mesh.RadiusSquared), built, skipped)
        {
            RoofStart = photoTile == null ? -1 : mesh.Indices.Count,
            HeightM = highest - lowest,
            Level = far ? Plain : Full,
        };
    }

    /// <summary>
    /// One box of <see cref="BoxVertices"/> vertices for each building, as large as its outline and turned as its longest wall: under
    /// half the memory of a plain house. The rest as <see cref="Build"/>. For small buildings kilometres away.
    /// </summary>
    public static CityBlockMesh? BuildBoxes(IReadOnlyList<CityBuilding> buildings, LatLon centre, double meanRadius,
        Func<Vec3d, double> ground, Func<CityBuilding, int> roof, double minBaseM = BasePlacement.MinBaseM, (int X, int Y)? photoTile = null, bool few = false)
    {
        double middle = ground(SurfaceFrame.DirCcf(centre.Lat, centre.Lon));
        if (!BasePlacement.LandmarkReadyAnyDatum(middle)) return null;
        var frame = SurfaceFrame.At(centre, meanRadius, middle);
        var mesh = new Builder();
        if (photoTile is { } tile) mesh.Photo = PhotoPlace(frame, tile);
        int built = 0, skipped = 0;
        float lowest = 0, highest = 0;
        Span<double> one = stackalloc double[1];
        foreach (var b in buildings)
        {
            if (b.AreaM2 < (few ? FewBoxFromM2 : BoxFromM2)) continue;
            Vec3d dir = SurfaceFrame.DirCcf(b.Centre.Lat, b.Centre.Lon);
            one[0] = ground(dir);
            BaseResult at = BasePlacement.Compute(one, PlinthM, minBaseM);
            if (at.Status != BaseStatus.Ok || Around(b, frame, meanRadius + middle) is not { } corners)
            {
                skipped++;
                continue;
            }
            double floor = Vec3d.Dot(dir * (meanRadius + at.Base) - frame.OriginCcf, frame.Up);
            // Only its middle was measured: on a slope the downhill wall has to reach further.
            mesh.Box(corners, floor - BoxFootM, floor + b.HeightM, (int)b.Wall, roof(b));
            (lowest, highest) = (Math.Min(lowest, (float)(floor - BoxFootM)), Math.Max(highest, (float)(floor + b.HeightM)));
            built++;
        }
        return new CityBlockMesh([.. mesh.Vertices], [.. mesh.Indices, .. mesh.Roofs], frame, Math.Sqrt(mesh.RadiusSquared), built, skipped)
        {
            RoofStart = photoTile == null ? -1 : mesh.Indices.Count,
            HeightM = highest - lowest,
            Level = few ? FewBoxes : Boxes,
        };
    }

    public const int BoxVertices = 12;
    private const double BoxFootM = 3;

    /// <summary>The box round an outline along its longest wall, shrunk to the building's own area; anticlockwise. Null for no outline.</summary>
    private static (double X, double Y)[]? Around(CityBuilding b, SurfaceFrame frame, double radius)
    {
        if (b.Rings.FirstOrDefault() is not { Count: >= 3 } ring) return null;
        var p = new (double X, double Y)[ring.Count];
        for (int i = 0; i < p.Length; i++)
        {
            EastNorth en = frame.ProjectEastNorth(SurfaceFrame.DirCcf(ring[i].Lat, ring[i].Lon) * radius);
            p[i] = (en.East, en.North);
        }
        double longest = 0, ux = 1, uy = 0;
        for (int i = 0; i < p.Length; i++)
        {
            var q = p[(i + 1) % p.Length];
            double l = Length(p[i], q);
            if (l > longest) (longest, ux, uy) = (l, (q.X - p[i].X) / l, (q.Y - p[i].Y) / l);
        }
        double a0 = double.MaxValue, a1 = double.MinValue, b0 = double.MaxValue, b1 = double.MinValue;
        foreach (var (x, y) in p)
        {
            double along = x * ux + y * uy, across = y * ux - x * uy;
            (a0, a1, b0, b1) = (Math.Min(a0, along), Math.Max(a1, along), Math.Min(b0, across), Math.Max(b1, across));
        }
        double area = (a1 - a0) * (b1 - b0);
        if (!(area > 1)) return null;
        double half = 0.5 * Math.Clamp(Math.Sqrt(b.AreaM2 / area), 0.5, 1), w = (a1 - a0) * half, d = (b1 - b0) * half, ma = (a0 + a1) / 2, mb = (b0 + b1) / 2;
        return [At(-w, -d), At(w, -d), At(w, d), At(-w, d)];

        (double, double) At(double da, double db) => ((ma + da) * ux - (mb + db) * uy, (ma + da) * uy + (mb + db) * ux);
    }

    private static Func<(double X, double Y), (double U, double V)> PhotoPlace(SurfaceFrame frame, (int X, int Y) tile) => p =>
    {
        // Straight down, not along the block's own up: the two differ by metres at a block's edge.
        var (lat, lon) = CubeMap.DirectionToLatLon(frame.ToCcf(0, p.X, p.Y).Normalized());
        return RoofTexture(lat, lon, tile.X, tile.Y);
    };

    private static bool Add(Builder mesh, CityBuilding b, SurfaceFrame frame, double meanRadius, double middle, Func<Vec3d, double> ground, int roof, double minBaseM, bool far)
    {
        var rings = new List<(double X, double Y)[]>();
        foreach (var ring in far ? b.Rings.Take(1) : b.Rings) // courtyards do not show from afar
        {
            var flat = new (double X, double Y)[ring.Count];
            for (int i = 0; i < flat.Length; i++)
            {
                EastNorth en = frame.ProjectEastNorth(SurfaceFrame.DirCcf(ring[i].Lat, ring[i].Lon) * (meanRadius + middle));
                flat[i] = (en.East, en.North);
            }
            var simple = Polygons.Simplify(flat, far ? Math.Clamp(Math.Sqrt(b.AreaM2) * 0.08, 1.5, 6) : Math.Clamp(Math.Sqrt(b.AreaM2) * 0.03, 0.4, 1.2));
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
                // No street runs through a courtyard.
                bool street = ReferenceEquals(ring, outline);
                var p = ring[i];
                var q = ring[(i + 1) % ring.Length];
                along = mesh.Wall(p, q, low, foot, eaves, (int)b.Wall, rowsPerM, along, street);
            }

        if (gable) mesh.Gable(outline, eaves, ridge, roof, (int)b.Wall);
        else mesh.FlatRoof(rings, eaves, roof);
        if (b.HeightM >= BeaconFromM)
        {
            if (far) mesh.Beacon((outline.Average(p => p.X), outline.Average(p => p.Y)), eaves, FarBeaconM);
            else foreach (var corner in Corners(outline)) mesh.Beacon(corner, eaves, BeaconM);
        }
        return true;

        Vec3d Direction((double X, double Y) p) => frame.ToCcf(0, p.X, p.Y).Normalized();
    }

    /// <summary>The corners that stand out (a turn of 30 degrees or more); a round tower has none, so four places round it.</summary>
    internal static IReadOnlyList<(double X, double Y)> Corners((double X, double Y)[] outline)
    {
        int n = outline.Length;
        var found = new List<(double X, double Y)>();
        for (int i = 0; i < n; i++)
        {
            var (a, b, c) = (outline[(i + n - 1) % n], outline[i], outline[(i + 1) % n]);
            double ux = b.X - a.X, uy = b.Y - a.Y, vx = c.X - b.X, vy = c.Y - b.Y;
            // Anticlockwise: a left turn is a corner that sticks out.
            if (Math.Atan2(ux * vy - uy * vx, ux * vx + uy * vy) >= Math.PI / 6 && found.All(f => Length(f, b) > 4)) found.Add(b);
        }
        if (found.Count < 3) found = [.. Enumerable.Range(0, 4).Select(i => outline[i * n / 4]).Distinct()];
        return found.Count <= MostBeacons ? found : [.. Enumerable.Range(0, MostBeacons).Select(i => found[i * found.Count / MostBeacons])];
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

        /// <summary>
        /// A wall from the ground to the eaves, in pieces of at most eight storeys. Only the lowest, and only towards a street,
        /// uses the rows with street light. Returns the texture position at its end.
        /// </summary>
        public double Wall((double X, double Y) p, (double X, double Y) q, double low, double floor, double top, int band, double rowsPerM, double along, bool street)
        {
            double dx = q.X - p.X, dy = q.Y - p.Y, length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 0.05) return along;
            float ny = (float)(dy / length), nz = (float)(-dx / length); // right of the way it runs
            float u0 = (float)(along * PixelsPerM / TextureWidth), u1 = (float)((along + length) * PixelsPerM / TextureWidth);
            double to;
            for (double from = floor; from < top - 0.01; from = to)
            {
                int skip = from == floor && street ? 0 : FootRows;
                double bottom = (band + 1) * BandRows - 0.5 - skip;
                to = Math.Min(top, from + (BandRows - skip) / rowsPerM);
                // The lowest piece reaches down into the ground and repeats its last row there.
                if (from == floor && low < floor) Quad(low, floor, bottom, bottom - 0.5);
                Quad(from, to, bottom, Math.Max(bottom - (to - from) * rowsPerM, band * BandRows + 0.5));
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

        /// <summary>
        /// Four walls that share their corners, so the light goes softly round them, and a flat roof. The walls show storeys above
        /// those with street light: windows at night, as near by.
        /// </summary>
        public void Box((double X, double Y)[] c, double low, double top, int band, int roof)
        {
            double row0 = (band + 1) * BandRows - 0.5 - FootRows, row1 = Math.Max(row0 - (top - low) * PixelsPerM, band * BandRows + 0.5);
            float v0 = (float)(row0 / TextureHeight), v1 = (float)(row1 / TextureHeight);
            uint o = (uint)Vertices.Count;
            double w = Length(c[0], c[1]) * PixelsPerM / TextureWidth, d = Length(c[1], c[2]) * PixelsPerM / TextureWidth;
            // The fourth wall runs back to the first corner's place.
            Span<float> u = [0, (float)w, (float)(w + d), (float)(2 * w + d)];
            double ax = (c[1].X - c[0].X) * 0.5, ay = (c[1].Y - c[0].Y) * 0.5, la = Math.Max(1e-6, Math.Sqrt(ax * ax + ay * ay));
            for (int i = 0; i < 4; i++)
            {
                // Half way between the two walls that meet there, whatever the box's shape.
                double s = i is 1 or 2 ? 1 : -1, t = i >= 2 ? 1 : -1;
                float ny = (float)((s * ax - t * ay) / la * Math.Sqrt(0.5)), nz = (float)((s * ay + t * ax) / la * Math.Sqrt(0.5));
                Add(low, c[i], 0, ny, nz, u[i], v0);
                Add(top, c[i], 0, ny, nz, u[i], v1);
            }
            for (uint i = 0; i < 4; i++)
            {
                uint p = o + 2 * i, q = o + 2 * ((i + 1) % 4);
                Indices.AddRange([p, q, q + 1, p, q + 1, p + 1]);
            }
            uint r = (uint)Vertices.Count;
            foreach (var p in c)
            {
                var (ru, rv) = RoofUv(p, roof);
                Add(top, p, 1, 0, 0, ru, rv);
            }
            Roofs.AddRange([r, r + 1, r + 2, r, r + 2, r + 3]);
        }

        /// <summary>A small red box on the roof: its sides and its top.</summary>
        public void Beacon((double X, double Y) at, double height, double size)
        {
            double h = size / 2;
            (double X, double Y)[] c = [(at.X - h, at.Y - h), (at.X + h, at.Y - h), (at.X + h, at.Y + h), (at.X - h, at.Y + h)];
            // A little of the patch, not a point of it: the shader needs a direction.
            const float u0 = (BeaconX - 2f) / TextureWidth, u1 = (BeaconX + 2f) / TextureWidth, v0 = (BeaconY + 2f) / TextureHeight, v1 = (BeaconY - 2f) / TextureHeight;
            for (int i = 0; i < 4; i++)
            {
                var (p, q) = (c[i], c[(i + 1) % 4]);
                Face((height, p), (height, q), (height + size, q), (height + size, p), 0, (float)((q.Y - p.Y) / size), (float)((p.X - q.X) / size));
            }
            Face((height + size, c[0]), (height + size, c[1]), (height + size, c[2]), (height + size, c[3]), 1, 0, 0);

            void Face((double Up, (double, double) At) a, (double Up, (double, double) At) b, (double Up, (double, double) At) d, (double Up, (double, double) At) e, float nx, float ny, float nz)
            {
                uint o = (uint)Vertices.Count;
                Add(a.Up, a.At, nx, ny, nz, u0, v0);
                Add(b.Up, b.At, nx, ny, nz, u1, v0);
                Add(d.Up, d.At, nx, ny, nz, u1, v1);
                Add(e.Up, e.At, nx, ny, nz, u0, v1);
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

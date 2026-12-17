using EarthStream.Core.Buildings;

namespace EarthStream.Core.Props;

/// <summary>A mapped car park in the open: outline first, then holes. Without photo its cars are placed by chance (one a launch site draws over).</summary>
public sealed record CarPark(uint Seed, IReadOnlyList<LatLon>[] Rings, LatLon Centre, bool Photo = true);

/// <summary>A prop the settings of a launch site put somewhere: heading in radians anticlockwise from east.</summary>
public readonly record struct PlacedProp(PropKind Kind, LatLon At, double Heading, int Colour);

/// <summary>Meshes of the props of one block, like <see cref="CityMesh"/> makes them of its buildings. Pure: any thread.</summary>
public static class PropBlocks
{
    public const int MostCars = 1400;
    /// <summary>A car sinks this far into the ground: the drawn ground is a little coarser than the sampled one.</summary>
    private const double SunkM = 0.06;

    /// <param name="buildings">Cars stay out of their footprints.</param>
    /// <param name="keepOut">More places without cars (launch pads); asked once for each car.</param>
    /// <param name="photo">The colour of the ground photo at a place: a car stands on each one the photo shows, in about its
    /// colour (<see cref="PhotoCars"/>). Null, or null at a place = no photo, and the bays are filled by chance.</param>
    /// <returns>Null when the terrain is not there yet.</returns>
    public static CityBlockMesh? Cars(IReadOnlyList<CarPark> parks, IReadOnlyList<CityBuilding> buildings, LatLon centre, double meanRadius, Func<Vec3d, double> ground,
        double minBaseM, bool far, Func<LatLon, bool>? keepOut = null, Func<LatLon, (int R, int G, int B)?>? photo = null, IReadOnlyList<PlacedProp>? placed = null, IReadOnlyList<IReadOnlyList<LatLon>>? fences = null)
    {
        double middle = ground(SurfaceFrame.DirCcf(centre.Lat, centre.Lon));
        if (!BasePlacement.LandmarkReadyAnyDatum(middle)) return null;
        var frame = SurfaceFrame.At(centre, meanRadius, middle);
        var all = new List<(Prop Car, uint Roll)>();
        foreach (var park in parks)
        {
            (double X, double Y)[][] rings = [.. park.Rings.Select(Flat)];
            var (x0, y0, x1, y1) = Box(rings[0]);
            var solid = new List<(double X, double Y)[]>();
            foreach (var b in buildings)
            {
                if (Math.Abs(b.Centre.Lat - park.Centre.Lat) > 0.02) continue;
                var ring = Flat(b.Rings[0]);
                var (u0, v0, u1, v1) = Box(ring);
                if (u0 < x1 && u1 > x0 && v0 < y1 && v1 > y0) solid.Add(ring);
            }
            bool Blocked(double x, double y)
            {
                foreach (var r in solid)
                    if (ParkingLayout.Crossed(r, x, y)) return true;
                return false;
            }
            (int R, int G, int B)? Seen(double x, double y) => photo?.Invoke(Place(x, y));
            var cars = photo == null || !park.Photo ? null : PhotoCars.Find(rings, Seen, solid.Count == 0 ? null : Blocked, park.Seed);
            cars ??= ParkingLayout.Fill(rings, park.Seed, blocked: solid.Count == 0 ? null : Blocked);
            foreach (var car in cars)
                if (keepOut?.Invoke(Place(car.East, car.North)) != true) all.Add((car, unchecked((park.Seed ^ (uint)all.Count) * 2654435761u)));
        }
        foreach (var p in placed ?? [])
        {
            var (x, y) = Flat([p.At])[0];
            all.Add((new Prop(p.Kind, x, y, p.Heading, p.Colour), 0));
        }
        // Too many: thinned evenly, not cut off at the last car park.
        IEnumerable<Prop> kept = all.Count <= MostCars ? all.Select(a => a.Car) : all.OrderBy(a => a.Roll).Take(MostCars).Select(a => a.Car);
        var (vertices, indices) = Lists();
        int built = 0, skipped = 0;
        foreach (Prop car in kept)
        {
            if (Foot(car.East, car.North) is not { } up) { skipped++; continue; }
            PropMesh.Add(vertices, indices, car, up - SunkM, far);
            built++;
        }
        // Too thin to see from afar.
        foreach (var line in far ? [] : fences ?? [])
        {
            var posts = new List<Vec3d>();
            var flat = Flat(line);
            for (int i = 0; i + 1 < flat.Length; i++)
            {
                var (a, b) = (flat[i], flat[i + 1]);
                double length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                int steps = Math.Max(1, (int)Math.Ceiling(length / PropMesh.PostEveryM));
                for (int k = i == 0 ? 0 : 1; k <= steps; k++)
                {
                    double t = (double)k / steps, x = a.X + (b.X - a.X) * t, y = a.Y + (b.Y - a.Y) * t;
                    if (Foot(x, y) is { } foot) posts.Add(new Vec3d(foot, x, y));
                    else if (posts.Count > 0)
                    {
                        PropMesh.Fence(vertices, indices, posts);
                        posts.Clear();
                    }
                }
            }
            if (posts.Count > 1) PropMesh.Fence(vertices, indices, posts);
        }
        return Finish(vertices, indices, frame, built, skipped, far);

        (double X, double Y)[] Flat(IReadOnlyList<LatLon> ring)
        {
            var flat = new (double X, double Y)[ring.Count];
            for (int i = 0; i < flat.Length; i++)
            {
                EastNorth en = frame.ProjectEastNorth(SurfaceFrame.DirCcf(ring[i].Lat, ring[i].Lon) * (meanRadius + middle));
                flat[i] = (en.East, en.North);
            }
            return flat;
        }

        LatLon Place(double east, double north)
        {
            var (lat, lon) = CubeMap.DirectionToLatLon(frame.ToCcf(0, east, north).Normalized());
            return new LatLon(lat, lon);
        }

        double? Foot(double east, double north)
        {
            Vec3d dir = frame.ToCcf(0, east, north).Normalized();
            double at = ground(dir);
            return !double.IsFinite(at) || at < minBaseM ? null : Vec3d.Dot(dir * (meanRadius + at) - frame.OriginCcf, frame.Up);
        }
    }

    /// <returns>Null when the terrain is not there yet.</returns>
    public static CityBlockMesh? Landmarks(IReadOnlyList<Landmark> landmarks, LatLon centre, double meanRadius, Func<Vec3d, double> ground, double minBaseM, bool far)
    {
        double middle = ground(SurfaceFrame.DirCcf(centre.Lat, centre.Lon));
        if (!BasePlacement.LandmarkReadyAnyDatum(middle)) return null;
        var frame = SurfaceFrame.At(centre, meanRadius, middle);
        var (vertices, indices) = Lists();
        int built = 0, skipped = 0;
        foreach (Landmark l in landmarks)
        {
            Vec3d dir = SurfaceFrame.DirCcf(l.At.Lat, l.At.Lon);
            double at = ground(dir);
            // Wind farms and power lines do stand in the sea: those stand on its surface.
            if (!double.IsFinite(at) || (at < minBaseM && l.Kind is not (LandmarkKind.WindTurbine or LandmarkKind.Pylon))) { skipped++; continue; }
            Vec3d from = dir * (meanRadius + Math.Max(0, at)) - frame.OriginCcf;
            LandmarkMesh.Add(vertices, indices, l, new Vec3d(Vec3d.Dot(from, frame.Up), Vec3d.Dot(from, frame.East), Vec3d.Dot(from, frame.North)), far);
            built++;
        }
        return Finish(vertices, indices, frame, built, skipped, far);
    }

    // A thread's lists are used again for its next block, as CityMesh does.
    [ThreadStatic] private static (List<MeshVertex>, List<uint>)? _kept;

    private static (List<MeshVertex>, List<uint>) Lists()
    {
        var (vertices, indices) = _kept ??= ([], []);
        vertices.Clear();
        indices.Clear();
        return (vertices, indices);
    }

    private static CityBlockMesh Finish(List<MeshVertex> vertices, List<uint> indices, SurfaceFrame frame, int built, int skipped, bool far)
    {
        double reach = 0, low = 0, high = 0;
        foreach (MeshVertex v in vertices)
        {
            reach = Math.Max(reach, (double)v.X * v.X + (double)v.Y * v.Y + (double)v.Z * v.Z);
            (low, high) = (Math.Min(low, v.X), Math.Max(high, v.X));
        }
        return new CityBlockMesh([.. vertices], [.. indices], frame, Math.Sqrt(reach), built, skipped) { HeightM = high - low, Level = far ? CityMesh.Plain : CityMesh.Full };
    }

    private static (double, double, double, double) Box((double X, double Y)[] ring) => (ring.Min(p => p.X), ring.Min(p => p.Y), ring.Max(p => p.X), ring.Max(p => p.Y));
}

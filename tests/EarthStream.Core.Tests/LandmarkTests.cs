using EarthStream.Core.Buildings;
using EarthStream.Core.Props;

namespace EarthStream.Core.Tests;

/// <summary>Landmarks, cars found in a photo, and the blocks they are drawn in.</summary>
public static class LandmarkTests
{
    private static readonly LatLon Centre = new(28.6, -80.6);
    private const double Radius = CubeMap.EarthRadiusMeters;

    private static Landmark Of(LandmarkKind kind) => new(kind, Centre, 70, kind == LandmarkKind.WindTurbine ? 90 : kind == LandmarkKind.WaterTower ? 18 : 0, 0.6, 12345);

    [Test]
    public static void LandmarksReachTheirHeightAndTheGround()
    {
        // A water tower under 60 m is the small kind.
        foreach (var l in Enum.GetValues<LandmarkKind>().Select(Of).Append(Of(LandmarkKind.WaterTower) with { HeightM = 38 }))
            foreach (bool far in new[] { false, true })
            {
                var kind = l.Kind;
                var mesh = PropBlocks.Landmarks([l], Centre, Radius, _ => 12, 0.5, far)!;
                double top = mesh.Vertices.Max(v => v.X), foot = mesh.Vertices.Min(v => v.X);
                // A rotor's blades may all point away from straight up; a red light stands on the top.
                Assert.True(top > l.HeightM - 0.01 && top < l.TopM + 4.5, $"{kind}: its top at {top:F1} m");
                Assert.True(foot is < 0 and > -3, $"{kind}: its foot at {foot:F1} m");
                Assert.True(mesh.Vertices.All(v => Math.Abs(v.Nx * v.Nx + v.Ny * v.Ny + v.Nz * v.Nz - 1) < 1e-3 && v.U is > 0 and < 1 && v.V is > 0 and < 1), $"{kind}: sound vertices");
                for (int i = 0; i < mesh.Indices.Length; i += 3)
                {
                    var (a, b, c) = (mesh.Vertices[mesh.Indices[i]], mesh.Vertices[mesh.Indices[i + 1]], mesh.Vertices[mesh.Indices[i + 2]]);
                    var n = Vec3d.Cross(At(b) - At(a), At(c) - At(a));
                    Assert.True(n.Length < 1e-6 || Vec3d.Dot(n, new Vec3d(a.Nx, a.Ny, a.Nz)) > 0, $"{kind}: a triangle turned the wrong way");
                }
            }

        static Vec3d At(MeshVertex v) => new(v.X, v.Y, v.Z);
    }

    [Test]
    public static void SolidsFaceOutwards()
    {
        // Round a tower that stands on the middle, every wall faces away from it.
        var mesh = PropBlocks.Landmarks([Of(LandmarkKind.PowerPole) with { HeightM = 20 }], Centre, Radius, _ => 5, 0.5, false)!;
        int walls = 0;
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            var v = new[] { 0, 1, 2 }.Select(k => mesh.Vertices[mesh.Indices[i + k]]).ToArray();
            if (v.Any(p => Math.Abs(p.Y) > 0.6 || Math.Abs(p.Z) > 0.6) || v.Max(p => p.X) - v.Min(p => p.X) < 10) continue; // the crossarms
            walls++;
            Assert.True(v.Average(p => p.Y) * v[0].Ny + v.Average(p => p.Z) * v[0].Nz > 0, "a wall faces in");
        }
        Assert.True(walls > 4, $"{walls} walls looked at");
    }

    [Test]
    public static void FarLandmarksAreMuchLighter()
    {
        foreach (var kind in new[] { LandmarkKind.Pylon, LandmarkKind.LatticeMast, LandmarkKind.WindTurbine, LandmarkKind.WaterTower })
        {
            int near = PropBlocks.Landmarks([Of(kind)], Centre, Radius, _ => 5, 0.5, false)!.Vertices.Length, far = PropBlocks.Landmarks([Of(kind)], Centre, Radius, _ => 5, 0.5, true)!.Vertices.Length;
            Assert.True(far * 1.5 < near && far < (kind == LandmarkKind.WaterTower ? 420 : 260), $"{kind}: {far} of {near} vertices");
        }
    }

    [Test]
    public static void ABlockWaitsForTheTerrainAndKeepsOutOfTheSea()
    {
        Assert.True(PropBlocks.Landmarks([Of(LandmarkKind.Pylon)], Centre, Radius, _ => 0, 0.5, false) == null, "no heights yet");
        Assert.Equal(0, PropBlocks.Landmarks([Of(LandmarkKind.WaterTower)], Centre, Radius, _ => 0.2, 0.5, false)!.Buildings);
        Assert.Equal(1, PropBlocks.Landmarks([Of(LandmarkKind.WindTurbine)], Centre, Radius, _ => 0.2, 0.5, false)!.Buildings, "wind farms stand in the sea");
    }

    [Test]
    public static void ATowerMappedAsABuildingIsThatTower()
    {
        var tower = Of(LandmarkKind.LightningTower);
        var block = Box(Centre, 18, 146);
        Assert.True(tower.Is(block));
        Assert.Near(146, tower.With([block]).HeightM, 1e-9);
        Assert.Near(70, tower.With([Box(Centre, 18, 8)]).HeightM, 1e-9, "a height the mod made up is not taken");
        Assert.True(!tower.Is(Box(new LatLon(Centre.Lat + 0.001, Centre.Lon), 18, 146)), "one 110 m away is another");
        Assert.True(!Of(LandmarkKind.LatticeMast).Is(Box(Centre, 20, 12)), "a mast on a roof leaves the house");
        Assert.True(!Of(LandmarkKind.Pylon).Is(block) && !Of(LandmarkKind.WindTurbine).Is(block));
    }

    [Test]
    public static void CarsAreFoundWhereThePhotoShowsThem()
    {
        (double X, double Y)[] yard = [(0, 0), (60, 0), (60, 40), (0, 40)];
        // A row of eight, 2.7 m apart, one gap, and one alone. A hedge gives no car; a wide shadow at most one at each corner.
        var real = Enumerable.Range(0, 9).Where(i => i != 4).Select(i => (X: 10 + i * 2.7, Y: 12.0)).Append((X: 50.0, Y: 30.0)).ToArray();
        (int R, int G, int B)? Photo(double x, double y)
        {
            foreach (var (cx, cy) in real)
                if (Math.Abs(x - cx) < 0.95 && Math.Abs(y - cy) < 2.25) return (225, 226, 228);
            if (x is > 5 and < 25 && y is > 22 and < 37) return (70, 72, 78);
            if (x is > 30 and < 58 && y < 6) return (70, 88, 52);
            return (140 + (int)(x * 7 + y * 13) % 5, 141, 140);
        }
        var cars = PhotoCars.Find([yard], Photo)!;
        foreach (var (x, y) in real) Assert.True(cars.Any(c => Math.Abs(c.East - x) < 0.8 && Math.Abs(c.North - y) < 1.2), $"the car at {x:F0}, {y:F0}");
        Assert.True(cars.Count <= real.Length + 4, $"{cars.Count} cars for {real.Length}: " + string.Join("; ", cars.Where(c => !real.Any(r => Math.Abs(c.East - r.X) < 0.8 && Math.Abs(c.North - r.Y) < 1.2)).Select(c => $"{c.East:F1} {c.North:F1} {c.Heading:F2}")));
        Assert.True(cars.Count(c => Math.Abs(Math.Sin(c.Heading)) > 0.95) >= real.Length, "they point along their bays");
        Assert.True(cars.Where(c => real.Any(r => Math.Abs(c.East - r.X) < 0.8 && Math.Abs(c.North - r.Y) < 1.2)).All(c => CityGrid.Roofs[c.Colour].R > 180), "white cars are white");
        Assert.Equal(0, PhotoCars.Find([yard], (_, _) => (140, 141, 140))!.Count, "an empty car park stays empty");
        Assert.True(PhotoCars.Find([yard], (x, _) => x < 40 ? (140, 141, 140) : null) == null, "half a photo is none");
    }

    [Test]
    public static void ABlockOfCarsStaysWithinItsLimits()
    {
        var parks = Enumerable.Range(0, 12).Select(i => new CarPark((uint)i, [Square(new LatLon(Centre.Lat + 0.002 * (i / 4), Centre.Lon + 0.002 * (i % 4)), 170)], new LatLon(Centre.Lat + 0.002 * (i / 4), Centre.Lon + 0.002 * (i % 4)))).ToList();
        var all = PropBlocks.Cars(parks, [], Centre, Radius, _ => 5, 0.5, far: true)!;
        Assert.Equal(PropBlocks.MostCars, all.Buildings);
        var one = PropBlocks.Cars(parks[..1], [], Centre, Radius, _ => 5, 0.5, far: false)!;
        Assert.True(one.Buildings > 100 && one.Radius < 130 && one.HeightM < 3);
        Assert.Equal(0, PropBlocks.Cars(parks[..1], [], Centre, Radius, _ => 5, 0.5, far: false, keepOut: _ => true)!.Buildings, "none on a launch pad");
        // A fence of 30 m: eleven posts and their rails, up from the ground; none from afar.
        LatLon[] fence = [Centre, new(Centre.Lat + 30 / 111_320.0, Centre.Lon)];
        var fenced = PropBlocks.Cars([], [], Centre, Radius, _ => 5, 0.5, far: false, fences: [fence])!;
        Assert.True(fenced.Vertices.Length > 11 * 16 && fenced.HeightM > 2 && fenced.HeightM < 3);
        Assert.Equal(0, PropBlocks.Cars([], [], Centre, Radius, _ => 5, 0.5, far: true, fences: [fence])!.Vertices.Length);
        Assert.Equal(0, PropBlocks.Cars(parks[..1], [Box(Centre, 400, 9)], Centre, Radius, _ => 5, 0.5, far: false)!.Buildings, "none in a building");
        Assert.Equal(0, PropBlocks.Cars(parks[..1], [], Centre, Radius, _ => 5, 0.5, far: false, photo: _ => (120, 120, 121))!.Buildings, "none where the photo shows bare ground");
    }

    private static LatLon[] Square(LatLon at, double side)
    {
        double dy = side / 2 / 111_195, dx = dy / Math.Cos(at.Lat * Math.PI / 180);
        return [new(at.Lat - dy, at.Lon - dx), new(at.Lat - dy, at.Lon + dx), new(at.Lat + dy, at.Lon + dx), new(at.Lat + dy, at.Lon - dx)];
    }

    private static CityBuilding Box(LatLon at, double side, double height) => new("b", [Square(at, side)], height, WallStyle.Metal, false) { AreaM2 = side * side, Centre = at };
}

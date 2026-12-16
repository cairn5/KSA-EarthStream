using EarthStream.Core.Buildings;
using EarthStream.Core.Props;

namespace EarthStream.Core.Tests;

public static class PropTests
{
    private static readonly (double X, double Y)[] Yard = [(0, 0), (80, 0), (80, 50), (0, 50)];

    [Test]
    public static void PropsFaceOutAndHaveTheirSize()
    {
        foreach (var kind in Enum.GetValues<PropKind>())
            foreach (bool far in new[] { false, true })
            {
                var (v, n) = (new List<MeshVertex>(), new List<uint>());
                PropMesh.Add(v, n, new Prop(kind, 100, -50, 0.7, 30), 12, far);
                Assert.True(v.Count <= (far ? PropMesh.FarVertices : PropMesh.NearVertices), $"{kind}: {v.Count} vertices");
                var (length, width, height) = PropMesh.Size(kind);
                Assert.True(Math.Abs(v.Max(p => p.X) - 12 - height) < 1e-3 && v.Min(p => p.X) >= 12, $"{kind}: its height, on the ground");
                double reach = v.Max(p => Math.Sqrt(Math.Pow(p.Y - 100, 2) + Math.Pow(p.Z + 50, 2)));
                Assert.True(Math.Abs(reach - Math.Sqrt(length * length + width * width) / 2) < 1e-3, $"{kind}: its length and width");
                var middle = new Vec3d(12 + height / 2, 100, -50);
                for (int i = 0; i < n.Count; i += 3)
                {
                    var (a, b, c) = (At(v[(int)n[i]]), At(v[(int)n[i + 1]]), At(v[(int)n[i + 2]]));
                    var normal = new Vec3d(v[(int)n[i]].Nx, v[(int)n[i]].Ny, v[(int)n[i]].Nz);
                    Assert.True(Vec3d.Dot(Vec3d.Cross(b - a, c - a), normal) > 0 && Vec3d.Dot(a - middle, normal) > -1e-6 - height / 2, $"{kind}: faces out");
                }
            }

        static Vec3d At(MeshVertex v) => new(v.X, v.Y, v.Z);
    }

    [Test]
    public static void AMastThatIsAlsoABuildingIsDrawnOnce()
    {
        CityBuilding Block(double east, double height) => new($"{east}", [[At(east - 4, -4), At(east + 4, -4), At(east + 4, 4), At(east - 4, 4)]], height, WallStyle.Concrete, false) { AreaM2 = 64, Centre = At(east, 0) };
        static LatLon At(double east, double north) => new(28 + north / 111_000, -80 + east / (111_000 * Math.Cos(28 * Math.PI / 180)));
        var mast = new Landmark(LandmarkKind.LatticeMast, At(0, 0), 100, 0, 0, 1);
        CityBuilding same = Block(3, 100), house = Block(0, 8), other = Block(300, 100);
        Assert.Equal("0,300", string.Join(",", Landmark.Without([same, house, other], [mast]).Select(b => b.Id)));

        // Asked for every building of a city against every mast: nothing may be made for a "no".
        mast.Is(other);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) mast.Is(other);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1000, "Is makes objects");
    }

    [Test]
    public static void CarsStandInRowsInsideTheirCarPark()
    {
        (double X, double Y)[] hole = [(30, 10), (30, 40), (50, 40), (50, 10)];
        var cars = ParkingLayout.Fill([Yard, hole], 7, full: 1);
        Assert.True(cars.Count is > 60 and < 200, $"{cars.Count} cars");
        foreach (var car in cars)
            foreach (var (x, y) in Corners(car))
                Assert.True(x is > -0.2 and < 80.2 && y is > -0.2 and < 50.2 && !(x is > 30.3 and < 49.7 && y is > 10.3 and < 39.7), $"a corner at {x:F1}, {y:F1}");
        for (int i = 0; i < cars.Count; i++)
            for (int j = 0; j < i; j++)
                Assert.True(Math.Abs(cars[i].East - cars[j].East) > 2.3 || Math.Abs(cars[i].North - cars[j].North) > 4.6, "no two in one place");

        int some = ParkingLayout.Fill([Yard], 7).Count, all = ParkingLayout.Fill([Yard], 7, full: 1).Count;
        Assert.True(some > all * 0.3 && some < all * 0.6, $"{some} of {all} bays taken");
        Assert.True(ParkingLayout.Fill([Yard], 7).SequenceEqual(ParkingLayout.Fill([Yard], 7)), "always the same");
        Assert.True(ParkingLayout.Fill([Yard], 7, 1, (x, _) => x < 40).All(c => c.East > 40), "not where a building stands");
    }

    [Test]
    public static void OddCarParksNeitherThrowNorFloodTheScene()
    {
        Assert.Equal(0, ParkingLayout.Fill([], 1).Count);
        Assert.Equal(0, ParkingLayout.Fill([[(0, 0), (3, 0), (3, 3)]], 1, 1).Count, "too small for a car");
        Assert.True(ParkingLayout.Fill([[(0, 0), (5000, 0), (5000, 5000), (0, 5000)]], 1, 1).Count <= ParkingLayout.MostCars, "an airfield is not filled");
    }

    private static IEnumerable<(double, double)> Corners(Prop p)
    {
        var (l, w, _) = PropMesh.Size(p.Kind);
        double c = Math.Cos(p.Heading), s = Math.Sin(p.Heading);
        foreach (var (x, y) in new[] { (l, w), (-l, w), (-l, -w), (l, -w) }) yield return (p.East + x / 2 * c - y / 2 * s, p.North + x / 2 * s + y / 2 * c);
    }
}

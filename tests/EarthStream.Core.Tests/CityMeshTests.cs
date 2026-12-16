using EarthStream.Core.Buildings;

namespace EarthStream.Core.Tests;

/// <summary>Footprints to meshes (design 11 §3): triangles, holes, edges, ground, and which block holds what.</summary>
public static class CityMeshTests
{
    private static readonly LatLon Centre = new(48.86, 2.35);

    private static double Area(IReadOnlyList<(double X, double Y)[]> rings, List<int> t)
    {
        var p = rings.SelectMany(r => r).ToArray();
        double a = 0;
        for (int i = 0; i < t.Count; i += 3)
        {
            double one = Polygons.SignedArea([p[t[i]], p[t[i + 1]], p[t[i + 2]]]);
            Assert.True(one > 0, "every triangle is anticlockwise");
            a += one;
        }
        return a;
    }

    [Test]
    public static void TrianglesCoverTheOutlineWithoutItsHoles()
    {
        (double, double)[] l = [(0, 0), (10, 0), (10, 4), (4, 4), (4, 10), (0, 10)];
        Assert.Near(64, Area([l], Polygons.Triangulate([l])), 1e-9);
        (double, double)[] square = [(0, 0), (20, 0), (20, 20), (0, 20)], a = [(2, 2), (6, 2), (6, 6), (2, 6)], b = [(10, 9), (18, 9), (18, 15), (10, 15)];
        Assert.Near(400 - 16 - 48, Area([square, a, b], Polygons.Triangulate([square, a, b])), 1e-9);
        Array.Reverse(square);
        Array.Reverse(a);
        Assert.Near(400 - 16, Area([square, a], Polygons.Triangulate([square, a])), 1e-9);
    }

    [Test]
    public static void PhotoRoofsAreAPartOfTheirOwnAtTheirPlaceInTheTile()
    {
        var (tx, ty) = CityGrid.Position(Centre.Lat, Centre.Lon);
        var tile = ((int)tx, (int)ty);
        CityBuilding[] town = [Box(0, 0, 30, 12, 6), Box(60, 40, 10, 10, 5)];
        var plain = CityMesh.Build(town, Centre, CubeMap.EarthRadiusMeters, _ => 35, _ => 3)!;
        var photo = CityMesh.Build(town, Centre, CubeMap.EarthRadiusMeters, _ => 35, _ => 3, photoTile: tile)!;
        Assert.Equal(-1, plain.RoofStart);
        Assert.Equal(plain.Indices.Length, photo.Indices.Length);
        Assert.True(photo.RoofStart > 0 && photo.RoofStart % 3 == 0 && photo.RoofStart < photo.Indices.Length, "walls, then roofs");
        for (int i = 0; i < photo.Indices.Length; i++)
        {
            var v = photo.Vertices[photo.Indices[i]];
            Assert.Equal(i >= photo.RoofStart, v.Nx > 0.5f);
            if (i < photo.RoofStart) continue;
            var (lat, lon) = CubeMap.DirectionToLatLon(photo.Frame.ToCcf(0, v.Y, v.Z).Normalized());
            var (x, y) = CityGrid.Position(lat, lon);
            const double span = 1 + 2 * CityMesh.RoofMargin;
            Assert.Near((x - tile.Item1 + CityMesh.RoofMargin) / span, v.U, 1e-5);
            Assert.Near((y - tile.Item2 + CityMesh.RoofMargin) / span, v.V, 1e-5);
        }
    }

    [Test]
    public static void TallRoofsCarryALightOnEveryCorner()
    {
        Assert.False(Build(_ => 35, Box(0, 0, 30, 30, 59)).Vertices.Any(Red), "too low");
        var tower = Build(_ => 35, Box(0, 0, 30, 40, 100));
        MeshVertex[] red = [.. tower.Vertices.Where(Red)];
        Assert.Equal(4 * 5 * 4, red.Length);
        foreach (var (x, y) in new[] { (0, 0), (30, 0), (30, 40), (0, 40) })
            Assert.Equal(20, red.Count(v => Math.Abs(v.Y - x) < 1.5 && Math.Abs(v.Z - y) < 1.5));
        Assert.True(red.All(v => v.X is > 99 and < 103), "on the roof");
        for (int i = 0; i < tower.Indices.Length; i += 3)
        {
            var (a, b, c) = (tower.Vertices[tower.Indices[i]], tower.Vertices[tower.Indices[i + 1]], tower.Vertices[tower.Indices[i + 2]]);
            if (!Red(a)) continue;
            Vec3d face = Vec3d.Cross(new Vec3d(b.X - a.X, b.Y - a.Y, b.Z - a.Z), new Vec3d(c.X - a.X, c.Y - a.Y, c.Z - a.Z));
            Assert.True(Vec3d.Dot(face, new Vec3d(a.Nx, a.Ny, a.Nz)) > 0, "faces out");
        }
        (double, double)[] round = [.. Enumerable.Range(0, 24).Select(i => (20 * Math.Cos(i * Math.PI / 12), 20 * Math.Sin(i * Math.PI / 12)))];
        Assert.Equal(4, CityMesh.Corners(round).Count);
        Assert.Equal(5, CityMesh.Corners([(0, 0), (30, 0), (30, 10), (10, 10), (10, 30), (0, 30)]).Count, "the inner corner has none");
    }

    [Test]
    public static void OnlyTheFootOfAWallShowsStreetLight()
    {
        // The lowest two storeys of every band hold it.
        const double foot = 64;
        double Row(MeshVertex v) => CityMesh.BandRows - v.V * CityMesh.TextureHeight % CityMesh.BandRows;
        var tower = Build(_ => 35, Box(0, 0, 30, 40, 90));
        foreach (var v in tower.Vertices.Where(v => v.Nx == 0 && v.X > 27 && v.V * CityMesh.TextureHeight < CityMesh.RoofBand * CityMesh.BandRows))
            Assert.True(Row(v) >= foot, $"{v.X:F0} m up, row {Row(v):F1}");
        Assert.True(tower.Vertices.Any(v => v.Nx == 0 && v.X < 1 && Row(v) < 2), "but the foot does");
    }

    [Test]
    public static void Bc1KeepsAPictureAndItsMips()
    {
        const int n = 64;
        var rgba = new byte[n * n * 4];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                (rgba[(y * n + x) * 4], rgba[(y * n + x) * 4 + 1], rgba[(y * n + x) * 4 + 2], rgba[(y * n + x) * 4 + 3]) = ((byte)(x * 3 + 20), (byte)(200 - y * 2), (byte)(90 + x), 255);
        byte[] was = [.. rgba], to = new byte[Bc1.ChainBytes(n)];
        Bc1.EncodeChain(rgba, n, to);
        byte[] back = Bc1.Decode(to, n);
        double error = 0;
        for (int i = 0; i < was.Length; i++) error += Math.Abs(was[i] - back[i]);
        Assert.True(error / (n * n * 3) < 4, $"mean error {error / (n * n * 3):F2}");
        byte[] last = Bc1.Decode(to.AsSpan(to.Length - Bc1.LevelBytes(1)), 1);
        for (int c = 0; c < 3; c++) Assert.Near(Enumerable.Range(0, n * n).Average(i => was[i * 4 + c]), last[c], 8);
    }

    [Test]
    public static void DamagedOutlinesNeitherThrowNorHang()
    {
        var random = new Random(5);
        for (int i = 0; i < 300; i++)
        {
            (double, double)[] Ring() => [.. Enumerable.Range(0, random.Next(3, 24)).Select(_ => ((double)random.Next(12), (double)random.Next(12)))];
            Polygons.Triangulate([Ring(), Ring(), Ring()]);
            Polygons.Simplify(Ring(), 0.4);
            Polygons.Clip(Ring(), 3, 9);
        }
    }

    [Test]
    public static void ClippingKeepsThePartInside()
    {
        (double, double)[] r = [(-5, 2), (5, 2), (5, 8), (-5, 8)];
        Assert.Near(30, Math.Abs(Polygons.SignedArea(Polygons.Clip(r, 0, 10))), 1e-9);
        Assert.Equal(0, Polygons.Clip([(20, 20), (30, 20), (30, 30)], 0, 10).Length);
    }

    private static bool Red(MeshVertex v) => Math.Abs(v.U * CityMesh.TextureWidth - CityMesh.BeaconX) < 3 && Math.Abs(v.V * CityMesh.TextureHeight - CityMesh.BeaconY) < 3;

    private static LatLon At(double east, double north)
    {
        double k = Math.PI / 180 * CubeMap.EarthRadiusMeters;
        return new LatLon(Centre.Lat + north / k, Centre.Lon + east / k / Math.Cos(Centre.Lat * Math.PI / 180));
    }

    private static CityBuilding Box(double east, double north, double w, double d, double height, bool gable = false)
    {
        return new CityBuilding($"{east},{north}", [[At(east, north), At(east + w, north), At(east + w, north + d), At(east, north + d)]], height, WallStyle.House, gable)
        { AreaM2 = w * d, Centre = At(east + w / 2, north + d / 2) };
    }

    private static CityBlockMesh Build(Func<Vec3d, double> ground, params CityBuilding[] b) =>
        CityMesh.Build(b, Centre, CubeMap.EarthRadiusMeters, ground, _ => 3)!;

    [Test]
    public static void ABoxIsClosedFacesOutAndHasItsHeight()
    {
        var m = Build(_ => 35, Box(10, 10, 12, 8, 9));
        Assert.Equal(1, m.Buildings);
        Assert.Near(9, m.Vertices.Max(v => v.X), 0.05);
        Assert.True(m.Vertices.Min(v => v.X) < -0.2, "it reaches into the ground");
        foreach (var t in m.Indices.Chunk(3))
        {
            var (a, b, c) = (m.Vertices[t[0]], m.Vertices[t[1]], m.Vertices[t[2]]);
            var ab = new Vec3d(b.X - a.X, b.Y - a.Y, b.Z - a.Z);
            var ac = new Vec3d(c.X - a.X, c.Y - a.Y, c.Z - a.Z);
            Vec3d face = Vec3d.Cross(ab, ac), normal = new(a.Nx, a.Ny, a.Nz);
            Assert.True(Vec3d.Dot(face, normal) > 0, "winding agrees with the normal");
            var middle = new Vec3d((a.X + b.X + c.X) / 3 - 4.5, (a.Y + b.Y + c.Y) / 3 - 16, (a.Z + b.Z + c.Z) / 3 - 14);
            Assert.True(Vec3d.Dot(middle, normal) > 0, "faces point away from the middle");
            double uv = (b.U - a.U) * (c.V - a.V) - (c.U - a.U) * (b.V - a.V);
            Assert.True(Math.Abs(uv) > 1e-12, "no face has a constant texture coordinate");
        }
    }

    [Test]
    public static void FromAfarATowerIsPlainButAsTallAndStillLit()
    {
        CityBuilding round = Box(0, 0, 40, 40, 100);
        round = round with { Rings = [[.. Enumerable.Range(0, 48).Select(i => At(20 * Math.Cos(i * Math.PI / 24), 20 * Math.Sin(i * Math.PI / 24)))]] };
        CityBlockMesh near = Build(_ => 35, round), far = CityMesh.Build([round], Centre, CubeMap.EarthRadiusMeters, _ => 35, _ => 3, far: true)!;
        Assert.True(far.Far && far.Vertices.Length * 2 < near.Vertices.Length, $"{near.Vertices.Length} vertices near, {far.Vertices.Length} far");
        Assert.True(far.Vertices.Any(Red), "its roof light is still there");
        Assert.True(Math.Abs(far.HeightM - near.HeightM) < 2, "as tall");
    }

    [Test]
    public static void FarHousesAreBoxesOfTheirSizeAndTurn()
    {
        // An L of 12 x 10 less 6 x 5, turned by 30 degrees.
        double c = Math.Cos(Math.PI / 6), s = Math.Sin(Math.PI / 6);
        var house = new CityBuilding("l", [[.. new[] { (0, 0), (12, 0), (12, 5), (6, 5), (6, 10), (0, 10) }.Select(p => At(p.Item1 * c - p.Item2 * s, p.Item1 * s + p.Item2 * c))]], 7, WallStyle.House, true)
        { AreaM2 = 90, Centre = At(4 * c - 4 * s, 4 * s + 4 * c) };
        CityBlockMesh Boxes(bool few) => CityMesh.BuildBoxes([house, Box(50, 50, 4, 4, 3), Box(80, 50, 6, 6, 3)], Centre, CubeMap.EarthRadiusMeters, _ => 35, _ => 3, few: few)!;
        Assert.Equal(1, Boxes(few: true).Buildings, "only the house");
        Assert.Equal(CityMesh.FewBoxes, Boxes(few: true).Level);
        Assert.Equal(2, Boxes(few: false).Buildings, "the shed is left out");
        CityBlockMesh m = Boxes(few: true);
        Assert.Equal(CityMesh.BoxVertices, m.Vertices.Length);
        Assert.Equal(30, m.Indices.Length);
        Assert.Near(7, m.Vertices.Max(v => v.X), 0.05, "as tall");
        var roof = m.Vertices.Where(v => v.Nx > 0.9f).Select(v => ((double)v.Y, (double)v.Z)).ToArray();
        Assert.Near(90, Polygons.SignedArea(roof), 1, "its own area, anticlockwise");
        Assert.Near(c, Math.Abs((roof[1].Item1 - roof[0].Item1) / Math.Sqrt(Math.Pow(roof[1].Item1 - roof[0].Item1, 2) + Math.Pow(roof[1].Item2 - roof[0].Item2, 2))), 0.01, "turned as its longest wall");
        foreach (var t in m.Indices.Chunk(3))
        {
            var (a, b, d) = (m.Vertices[t[0]], m.Vertices[t[1]], m.Vertices[t[2]]);
            Vec3d face = Vec3d.Cross(new Vec3d(b.X - a.X, b.Y - a.Y, b.Z - a.Z), new Vec3d(d.X - a.X, d.Y - a.Y, d.Z - a.Z));
            foreach (var v in new[] { a, b, d }) Assert.True(Vec3d.Dot(face, new Vec3d(v.Nx, v.Ny, v.Nz)) > 0, "faces out, as its corners do");
            Assert.True(Math.Abs((b.U - a.U) * (d.V - a.V) - (d.U - a.U) * (b.V - a.V)) > 1e-12, "no face has a constant texture coordinate");
        }
        Assert.True(m.Vertices.Where(v => v.Nx < 0.5f).All(v => v.V < ((int)WallStyle.House + 1) * CityMesh.BandRows / (double)CityMesh.TextureHeight - 60.0 / CityMesh.TextureHeight), "no street light on the walls");
        Assert.True(CityMesh.BuildBoxes([house], Centre, CubeMap.EarthRadiusMeters, _ => 0.0, _ => 0) == null, "no terrain yet: no block");
    }

    [Test]
    public static void AGableAddsARidgeAndStaysClosed()
    {
        var m = Build(_ => 35, Box(0, 0, 12, 8, 6, gable: true));
        Assert.True(m.Vertices.Max(v => v.X) is > 6.5f and < 8.5f, $"ridge at {m.Vertices.Max(v => v.X)}");
        foreach (var t in m.Indices.Chunk(3))
        {
            var (a, b, c) = (m.Vertices[t[0]], m.Vertices[t[1]], m.Vertices[t[2]]);
            Vec3d face = Vec3d.Cross(new Vec3d(b.X - a.X, b.Y - a.Y, b.Z - a.Z), new Vec3d(c.X - a.X, c.Y - a.Y, c.Z - a.Z));
            Assert.True(Vec3d.Dot(face, new Vec3d(a.Nx, a.Ny, a.Nz)) > 0);
        }
    }

    [Test]
    public static void BuildingsStandOnTheirOwnGroundAndNotInTheSea()
    {
        double half = (Centre.Lat + 0.002) * Math.PI / 180;
        double Ground(Vec3d d) => Math.Asin(d.Z) > half ? -4000 : 35;
        var m = CityMesh.Build([Box(0, 0, 10, 10, 5), Box(0, 400, 10, 10, 5)], Centre, CubeMap.EarthRadiusMeters, Ground, _ => 0)!;
        Assert.Equal(1, m.Buildings);
        Assert.Equal(1, m.Skipped);
        Assert.True(CityMesh.Build([Box(0, 0, 10, 10, 5)], Centre, CubeMap.EarthRadiusMeters, _ => 0.0, _ => 0) == null, "no terrain yet: no block");
    }

    [Test]
    public static void TheBlocksOfATileShareItsBuildingsOut()
    {
        var (px, py) = CityGrid.Position(Centre.Lat, Centre.Lon);
        int x = (int)px, y = (int)py;
        var random = new Random(3);
        var all = new List<CityBuilding>();
        for (int i = 0; i < 400; i++)
        {
            LatLon at = CityGrid.At(x + random.NextDouble(), y + random.NextDouble());
            all.Add(new CityBuilding($"{i}", [], 5 + random.Next(30), WallStyle.Brick, false) { AreaM2 = random.Next(20, 900), Centre = at });
        }
        var shared = Enumerable.Range(-2, 6).SelectMany(q => CityGrid.Select(all, x, y, q, 10, 20)).Select(b => b.Id).ToList();
        Assert.Equal(400, shared.Count);
        Assert.Equal(400, shared.Distinct().Count());
        Assert.True(CityGrid.Select(all, x, y, CityGrid.SmallTile, 10, 20).Select(b => b.Id).Order().SequenceEqual(
            Enumerable.Range(0, 4).SelectMany(q => CityGrid.Select(all, x, y, q, 10, 20)).Select(b => b.Id).Order()), "a whole tile is its four quarters");
        Assert.True(CityGrid.Select(all, x, y, CityGrid.Landmarks, 10, 20).Concat(CityGrid.Select(all, x, y, CityGrid.Large, 10, 20)).All(b => b.Large));
    }

    [Test]
    public static void RoofColoursMatchTheTexture()
    {
        for (int i = 0; i < CityGrid.Roofs.Length; i++)
        {
            var (r, g, b) = CityGrid.Roofs[i];
            Assert.Equal(i, CityGrid.NearestRoof(r, g, b));
        }
        Assert.Equal(CityMesh.RoofColumns * CityMesh.RoofRows, CityGrid.Roofs.Length);
    }
}

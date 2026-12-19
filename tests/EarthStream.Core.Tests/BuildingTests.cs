using EarthStream.Core.Buildings;

namespace EarthStream.Core.Tests;

/// <summary>Buildings in game (research 06 §8.3): manifest v2, the datum-A base rule, frames, LOD and pad clearance.</summary>
public static class BuildingTests
{
    /// <summary>The data root, as the tools find it: EARTHSTREAM_DATA, else D:\KSAData. CI points it at tests/sitedata.</summary>
    internal static string DataRoot =>
        Environment.GetEnvironmentVariable("EARTHSTREAM_DATA") is { Length: > 0 } root ? root : @"D:\KSAData";

    private const string Minimal = """
        {
          "format": "earthstream-buildings", "version": 2, "set": "starbase",
          "site": { "origin": { "lat": 25.996143841726674, "lon": -97.15441574026951 } },
          "plinthM": 8.0, "material": "EarthStream_Buildings_Starbase",
          "lod": { "lod0MaxM": 1500, "hysteresis": 0.1, "minPixels": 2.0, "maxDistanceM": 40000 },
          "exclusions": { "ids": ["way/666"] },
          "attribution": ["(c) OpenStreetMap contributors, ODbL 1.0"],
          "tiles": [ { "id": "sb_w014_s005", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": 200, "file": "tiles/sb_w014_s005.glb",
                       "buildings": ["way/984432804", "way/666"] } ],
          "buildings": [
            { "osm": "way/984432804", "name": "Mega Bay", "tile": "sb_w014_s005", "source": "lod2",
              "anchor": { "lat": 25.986355869, "lon": -97.188344407 }, "heightM": 99.11, "radiusM": 104.41,
              "footprint": [[-26, 32], [26, -4], [0, -32], [-26, 0]],
              "terrainSamples": [[25.98635, -97.18834], [25.98640, -97.18830]],
              "meshes": [ { "lod": 0, "mesh": "EarthStream_SB_way_984432804_L0", "key": "EarthStream.SB.way_984432804.L0", "triangles": 2364, "shadow": true },
                          { "lod": 1, "mesh": "EarthStream_SB_way_984432804_L1", "key": "EarthStream.SB.way_984432804.L1", "triangles": 274, "shadow": false } ] },
            { "osm": "way/666", "tile": "sb_w014_s005", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": 5,
              "meshes": [ { "lod": 0, "mesh": "EarthStream_SB_way_666_L0", "key": "k666" } ] }
          ]
        }
        """;

    [Test]
    public static void ManifestParsesAndDropsExcluded()
    {
        var messages = new List<string>();
        BuildingSet set = BuildingSet.Parse(Minimal, messages) ?? throw new AssertionException(string.Join("; ", messages));
        Assert.Equal(1, set.Buildings.Count);
        BuildingInfo b = set.Buildings[0];
        Assert.Equal("way/984432804", b.Osm);
        Assert.Equal(2, b.Meshes.Count);
        Assert.False(b.MeshFor(1)!.Shadow);
        Assert.True(b.MeshFor(0)!.Shadow);
        Assert.Equal(4, b.Footprint.Count);
        Assert.Equal(2, b.TerrainSamples.Count);
        Assert.Near(8.0, set.PlinthM, 0);
        Assert.Near(1500, set.Lod.Lod0MaxM, 0);
        Assert.True(set.ExcludedIds.Contains("way/666"));
        Assert.True(messages.Any(m => m.Contains("way/666") && m.Contains("exclusion")));
    }

    [Test]
    public static void PreparedFolderPrefersShortKeyAndReadsFullHash()
    {
        string set = Path.Combine(Path.GetTempPath(), "es-prepared-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(set);
            File.WriteAllText(Path.Combine(set, "manifest.json"), Minimal);
            string hash = PreparedFolder.Hash(Path.Combine(set, "manifest.json"));
            Assert.Equal(64, hash.Length);
            Assert.Equal(hash[..16], PreparedFolder.Key(hash));
            Assert.True(PreparedFolder.Find(set) == null);

            string Make(string version, string name, bool materials = true)
            {
                string dir = Path.Combine(set, "prepared", version, name);
                Directory.CreateDirectory(Path.Combine(dir, "ground"));
                File.WriteAllText(Path.Combine(dir, "ground", "layer.json"), "{}");
                if (materials)
                {
                    Directory.CreateDirectory(Path.Combine(dir, "materials"));
                    File.WriteAllText(Path.Combine(dir, "materials", "materials.json"), "{}");
                }
                return dir;
            }

            // A folder from before the key was shortened is still read; the short one wins once both are there.
            string full = Make("v2", hash);
            Assert.Equal(full, PreparedFolder.Find(set));
            string shortKey = Make("v2", PreparedFolder.Key(hash));
            Assert.Equal(shortKey, PreparedFolder.Find(set));
            // A newer version wins; one without materials means no preparation, as before.
            string v3 = Make("v3", PreparedFolder.Key(hash));
            Assert.Equal(v3, PreparedFolder.Find(set));
            Directory.Delete(Path.Combine(v3, "materials"), recursive: true);
            Assert.True(PreparedFolder.Find(set) == null);
            // Another manifest's preparation is never picked up.
            Directory.Delete(Path.Combine(set, "prepared"), recursive: true);
            Make("v3", "0123456789ABCDEF");
            Assert.True(PreparedFolder.Find(set) == null);
        }
        finally
        {
            Directory.Delete(set, recursive: true);
        }
    }

    [Test]
    public static void ManifestRejectsWrongFormatOrVersion()
    {
        var m = new List<string>();
        Assert.True(BuildingSet.Parse(Minimal.Replace("\"version\": 2", "\"version\": 1"), m) == null);
        Assert.True(BuildingSet.Parse(Minimal.Replace("earthstream-buildings", "other"), m) == null);
        Assert.True(BuildingSet.Parse("{ not json", m) == null);
        Assert.True(BuildingSet.Parse("[]", m) == null);
        Assert.Equal(4, m.Count);
    }

    [Test]
    public static void ManifestDropsBadBuildingsButKeepsTheRest()
    {
        var m = new List<string>();
        // No LOD0 mesh, a bad radius, an unknown tile and a duplicate mesh name: each dropped on its own.
        string json = Minimal.Replace("""
            { "osm": "way/666", "tile": "sb_w014_s005", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": 5,
                  "meshes": [ { "lod": 0, "mesh": "EarthStream_SB_way_666_L0", "key": "k666" } ] }
            """.Trim(), """
            { "osm": "way/1", "tile": "sb_w014_s005", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": 5,
                  "meshes": [ { "lod": 1, "mesh": "m1", "key": "k1" } ] },
                { "osm": "way/2", "tile": "sb_w014_s005", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": -3,
                  "meshes": [ { "lod": 0, "mesh": "m2", "key": "k2" } ] },
                { "osm": "way/3", "tile": "nowhere", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": 5,
                  "meshes": [ { "lod": 0, "mesh": "m3", "key": "k3" } ] },
                { "osm": "way/4", "tile": "sb_w014_s005", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": 5,
                  "meshes": [ { "lod": 0, "mesh": "EarthStream_SB_way_984432804_L0", "key": "k4" } ] },
                { "osm": "way/5", "tile": "sb_w014_s005", "anchor": { "lat": 25.98, "lon": -97.19 }, "radiusM": 5,
                  "meshes": [ { "lod": 0, "mesh": "_ColBox", "key": "k5" }, { "lod": 0, "mesh": "m5", "key": "k5b" } ] }
            """.Trim());
        BuildingSet set = BuildingSet.Parse(json, m) ?? throw new AssertionException(string.Join("; ", m));
        Assert.Equal("way/984432804,way/5", string.Join(",", set.Buildings.Select(b => b.Osm)));
        Assert.Equal(1, set.Buildings[1].Meshes.Count);
        Assert.Equal(1, set.Buildings[1].TerrainSamples.Count); // the anchor stands in when there are no samples
    }

    [Test]
    public static void ManifestRefusesEscapingTilePaths()
    {
        Assert.True(BuildingSet.IsSafeRelativePath("tiles/a.glb"));
        Assert.False(BuildingSet.IsSafeRelativePath("../a.glb"));
        Assert.False(BuildingSet.IsSafeRelativePath(@"C:\x\a.glb"));
        Assert.False(BuildingSet.IsSafeRelativePath("tiles//a.glb"));
        var m = new List<string>();
        BuildingSet set = BuildingSet.Parse(Minimal.Replace("tiles/sb_w014_s005.glb", "../../evil.glb"), m)!;
        Assert.Equal(0, set.Tiles.Count);
        Assert.Equal(0, set.Buildings.Count);
    }

    [Test]
    public static void RealManifestParses()
    {
        string path = Path.Combine(DataRoot, "buildings", "starbase_merged2", "manifest.json");
        if (!File.Exists(path))
        {
            Console.WriteLine("      (skipped: no merged set on D:)");
            return;
        }
        var m = new List<string>();
        BuildingSet set = BuildingSet.Load(path, m) ?? throw new AssertionException(string.Join("; ", m));
        Assert.Equal(0, m.Count, string.Join("; ", m.Take(3)));
        Assert.True(set.Buildings.Count > 400, $"{set.Buildings.Count} buildings");
        Assert.Equal(set.Buildings.Count, set.Tiles.Sum(t => t.Buildings.Count));
        Assert.True(set.Buildings.All(b => b.MeshFor(0) != null && b.TerrainSamples.Count >= 1));
        Assert.True(set.Buildings.All(b => !set.ExcludedIds.Contains(b.Osm)));
        Assert.Equal(set.MeshNames.Count(), set.MeshNames.Distinct().Count());
    }

    [Test]
    public static void SiteLandmarkPolicyDefaultsToExclusive()
    {
        var messages = new List<string>();
        Assert.True(!BuildingSet.Parse(Minimal, messages)!.KeepLandmarks);
        string shared = Minimal.Replace("\"version\": 2", "\"version\": 2, \"keepLandmarks\": true");
        Assert.True(BuildingSet.Parse(shared, messages)!.KeepLandmarks);
    }

    [Test]
    public static void CapePackCoexistsWithStarbase()
    {
        string root = Path.Combine(DataRoot, "buildings");
        string path = Path.Combine(root, "lc39a", "manifest.json");
        if (!File.Exists(path))
            return;
        var messages = new List<string>();
        var cape = BuildingSet.Load(path, messages) ?? throw new AssertionException(string.Join("; ", messages));
        Assert.Equal(0, messages.Count, string.Join("; ", messages.Take(3)));
        Assert.True(cape.KeepLandmarks);
        Assert.True(cape.Buildings.Any(b => b.Supplement));
        Assert.True(cape.Buildings.Any(b => !b.Supplement));
        // The launch towers are left out (the vehicle brings its own); the integration hangar stands.
        Assert.True(!cape.Buildings.Any(b => b.Osm == "way/1445875980") && cape.Buildings.Any(b => b.Osm == "way/475501780" && b.HeightM > 20));
        Assert.True(cape.Buildings.All(b => b.MeshFor(0) != null && b.TerrainSamples.Count > 0));
        Assert.True(cape.Tiles.All(t => File.Exists(Path.Combine(root, "lc39a", t.File))));
        string texas = Path.Combine(root, "starbase_merged2", "manifest.json");
        if (!File.Exists(texas))
            return;
        var starbase = BuildingSet.Load(texas, messages)!;
        Assert.True(cape.Material != starbase.Material);
        Assert.True(!cape.MeshNames.Intersect(starbase.MeshNames).Any());
        var keys = cape.Buildings.Concat(starbase.Buildings).SelectMany(b => b.Meshes).Select(m => m.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    // ---- base rule ---------------------------------------------------------------------------------------------

    [Test]
    public static void BaseOnFlatGroundIsTheMinimum()
    {
        BaseResult r = BasePlacement.Compute([65.2, 65.9, 66.4, 65.0, 66.9], 8);
        Assert.Equal(BaseStatus.Ok, r.Status);
        Assert.Near(65.0, r.Base, 1e-12);
        Assert.Near(1.9, r.Spread, 1e-9);
    }

    [Test]
    public static void BaseOnASlopeIsCappedByThePlinth()
    {
        // 60..80 m: median 70 is more than plinth - 1.5 = 6.5 m above the minimum, so base = 66.5.
        double[] slope = Enumerable.Range(0, 21).Select(i => 60.0 + i).ToArray();
        BaseResult r = BasePlacement.Compute(slope, 8);
        Assert.Near(66.5, r.Base, 1e-12);
        Assert.True(r.Base >= r.Min && r.Base <= r.Median);
        // Gentle slope: the median is within reach.
        BaseResult g = BasePlacement.Compute([60, 61, 62, 63, 64], 8);
        Assert.Near(62, g.Base, 1e-12);
        Assert.AtMost(8 - BasePlacement.PlinthMarginM, g.Base - g.Min);
    }

    [Test]
    public static void BaseIgnoresASingleHighOutlier()
    {
        BaseResult r = BasePlacement.Compute([65, 65.1, 65.2, 65.1, 90], 8);
        Assert.Near(65.1, r.Base, 1e-12); // spread 25 m: median, not the outlier, and well within the plinth
    }

    [Test]
    public static void BaseNotReadyAndSea()
    {
        Assert.Equal(BaseStatus.NotReady, BasePlacement.Compute([0, 0, 0], 8).Status);
        Assert.Equal(BaseStatus.NoSamples, BasePlacement.Compute([double.NaN], 8).Status);
        Assert.Equal(BaseStatus.NoSamples, BasePlacement.Compute([], 8).Status);
        Assert.Equal(BaseStatus.UnderSea, BasePlacement.Compute([0.2, 0.3, -1], 8).Status);
        Assert.True(BasePlacement.LandmarkReady(65.3));
        Assert.False(BasePlacement.LandmarkReady(0));
        Assert.False(BasePlacement.LandmarkReady(2));
        Assert.Equal("1,1,0,1,0,1", string.Join(",", BasePlacement.SpreadHistogram([0.5, 1.5, 4.5, 12])));
    }

    // ---- frames ------------------------------------------------------------------------------------------------

    [Test]
    public static void AxesAreRightHandedAndPointTheRightWay()
    {
        SurfaceFrame f = SurfaceFrame.At(new LatLon(25.996143841726674, -97.15441574026951), 6_371_000, 65);
        Assert.Near(0, (Vec3d.Cross(f.Up, f.East) - f.North).Length, 1e-12); // up × east = north
        Assert.Near(1, f.Up.Length, 1e-12);
        Assert.Near(0, Vec3d.Dot(f.Up, f.East), 1e-12);
        // East is the direction of increasing longitude, north of increasing latitude (finite differences).
        Vec3d pe = SurfaceFrame.DirCcf(25.996143841726674, -97.15441574026951 + 1e-5);
        Vec3d pn = SurfaceFrame.DirCcf(25.996143841726674 + 1e-5, -97.15441574026951);
        Assert.True(Vec3d.Dot(pe - f.Up, f.East) > 0 && Math.Abs(Vec3d.Dot(pe - f.Up, f.North)) < 1e-12);
        Assert.True(Vec3d.Dot(pn - f.Up, f.North) > 0);
        Assert.Near(6_371_065, f.OriginCcf.Length, 1e-6);
        // At lat 0, lon 0 the frame is the identity: up +X, east +Y, north +Z.
        SurfaceFrame z = SurfaceFrame.At(new LatLon(0, 0), 1, 0);
        Assert.Near(0, (z.East - new Vec3d(0, 1, 0)).Length, 1e-15);
        Assert.Near(0, (z.North - new Vec3d(0, 0, 1)).Length, 1e-15);
    }

    [Test]
    public static void EgoTranslationInDoubleIsExactAt40km()
    {
        // The model matrix carries origin - camera, built in double from ~1.5e11 m ecliptic positions. Composing
        // (origin rotated + body) - camera must agree with a direct difference to well under a millimetre.
        var rng = new Random(7);
        double worst = 0;
        for (int i = 0; i < 1000; i++)
        {
            var body = new Vec3d(1.496e11 * (rng.NextDouble() - 0.5), 1.496e11 * (rng.NextDouble() - 0.5), 1e9 * rng.NextDouble());
            SurfaceFrame f = SurfaceFrame.At(new LatLon(26 + rng.NextDouble(), -97 - rng.NextDouble()), 6_371_000, 65);
            Vec3d cameraCcf = f.ToCcf(3000 * rng.NextDouble(), 40_000 * (rng.NextDouble() - 0.5), 40_000 * (rng.NextDouble() - 0.5));
            Vec3d originEcl = body + f.OriginCcf;
            Vec3d cameraEcl = body + cameraCcf;
            Vec3d ego = originEcl - cameraEcl;      // what the mod computes (EclToEgo)
            Vec3d exact = f.OriginCcf - cameraCcf;  // the same, without the big numbers
            worst = Math.Max(worst, (ego - exact).Length);
        }
        Assert.AtMost(1e-3, worst);
    }

    // ---- LOD and culling ---------------------------------------------------------------------------------------

    [Test]
    public static void LodHysteresisAndCulling()
    {
        var s = new BuildingLodSettings();
        double ppr = 1080 / (60 * Math.PI / 180);
        // A slight zoom or small camera movement cannot make a culled item reappear immediately.
        Assert.Equal(BuildingLod.Culled, BuildingLod.Select(39_000, 104, ppr, BuildingLod.Culled, true, s));
        double edge = 2*5*ppr / (s.MinPixels*1.03);
        Assert.Equal(1, BuildingLod.Select(edge, 5, ppr, 1, true, s));
        Assert.Equal(BuildingLod.Culled, BuildingLod.Select(edge, 5, ppr, BuildingLod.Culled, true, s));
        Assert.Equal(0, BuildingLod.Select(1400, 20, ppr, BuildingLod.Culled, true, s));
        Assert.Equal(1, BuildingLod.Select(1600, 20, ppr, 1, true, s));
        Assert.Equal(0, BuildingLod.Select(1600, 20, ppr, 0, true, s));    // hysteresis keeps LOD0 to 1650 m
        Assert.Equal(1, BuildingLod.Select(1700, 20, ppr, 0, true, s));
        Assert.Equal(BuildingLod.Culled, BuildingLod.Select(1700, 20, ppr, 0, false, s));
        Assert.Equal(BuildingLod.Culled, BuildingLod.Select(41_000, 104, ppr, 1, true, s)); // hard cap
        Assert.Equal(1, BuildingLod.Select(39_000, 104, ppr, 1, true, s));                  // a Mega Bay stays
        Assert.Equal(BuildingLod.Culled, BuildingLod.Select(6000, 5, ppr, 1, true, s));     // a house is under 2 px
        Assert.Equal(0, BuildingLod.Select(10, 50, ppr, BuildingLod.Culled, true, s));      // camera inside the sphere
    }

    [Test]
    public static void HorizonTest()
    {
        const double R = 6_371_000;
        var up = new Vec3d(1, 0, 0);
        Vec3d camera = up * (R + 1000);
        Assert.True(BuildingLod.AboveHorizon(camera, up * (R + 65), 100, R));
        // 200 km away along the surface, 65 m high: far below the horizon of a camera at 1 km.
        double a = 200_000 / R;
        var far = new Vec3d(Math.Cos(a), Math.Sin(a), 0) * (R + 65);
        Assert.False(BuildingLod.AboveHorizon(camera, far, 100, R));
        // 100 km: the horizon from 1 km is ~113 km, so visible.
        double b = 100_000 / R;
        Assert.True(BuildingLod.AboveHorizon(camera, new Vec3d(Math.Cos(b), Math.Sin(b), 0) * (R + 65), 100, R));
    }

    // ---- pad clearance -----------------------------------------------------------------------------------------

    [Test]
    public static void PadClearanceDiscAgainstPolygon()
    {
        EastNorth[] square = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];
        Assert.True(PadClearance.Intersects(square, new EastNorth(5, 5), 1));     // centre inside
        Assert.True(PadClearance.Intersects(square, new EastNorth(15, 5), 5.01)); // touches an edge
        Assert.False(PadClearance.Intersects(square, new EastNorth(15, 5), 4.99));
        Assert.False(PadClearance.Intersects(square, new EastNorth(14, 14), 5.6)); // corner at 5.66 m
        Assert.True(PadClearance.Intersects(square, new EastNorth(14, 14), 5.7));
        Assert.True(PadClearance.Intersects([], new EastNorth(3, 4), 5));          // no footprint: the anchor
    }
}

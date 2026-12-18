using System.Diagnostics;
using System.Runtime.CompilerServices;
using EarthStream.Core.Heights;

namespace EarthStream.Core.Tests;

/// <summary>The launch-site ground in <c>mod\Ground</c>, as a game without a network and with an empty cache sees it.</summary>
public static class BundledGroundTests
{
    private const string Glo = "ondemand_glo30", Lidar = "ondemand_3dep", Starbase = "starbase_heights";
    private static readonly Vec3d PadA = CubeMap.LatLonToDirection(25.996143841726674, -97.15441574026951);

    private static string Folder([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "mod", "Ground"));

    private sealed class Game : IDisposable
    {
        public readonly BundledGround Ground = BundledGround.Open(Folder(), _ => false, m => throw new InvalidDataException(m));
        public readonly DynamicHeightLayer Glo30 = new(Glo, 5, 11, 50, _ => null), Dep = new(Lidar, 11, 15, 60, _ => null), Relief = CapeRelief.Create(61, 0), Site;
        public readonly HeightLayerSet Set;
        public readonly HeightPageStore Store;
        public readonly HeightField Field;

        public Game()
        {
            Ground.AddTo(Glo30);
            Ground.AddTo(Dep);
            Site = Ground.CreateLayer(Starbase);
            Set = HeightLayerSet.Open([], [Glo30, Dep, Relief, Site]);
            Store = new HeightPageStore(Set);
            Store.LoadPinned();
            Field = new HeightField(Set, Store) { Active = true };
        }

        public (float H, float C) At(Vec3d dir) => Field.TrySample(dir, out float h, out float c) ? (h, c) : (float.NaN, 0);

        public void Dispose()
        {
            Store.Dispose();
            Ground.Dispose();
        }
    }

    private static Vec3d Offset(Vec3d up, double e, double n)
    {
        var east = Vec3d.Cross(new Vec3d(0, 0, 1), up).Normalized();
        return (up + (east * e + Vec3d.Cross(up, east) * n) / CubeMap.EarthRadiusMeters).Normalized();
    }

    [Test]
    public static void EveryPageLoadsAndHasItsParent()
    {
        using var ground = BundledGround.Open(Folder(), _ => false, m => throw new InvalidDataException(m));
        Assert.True(ground.Names.Order().SequenceEqual([Lidar, Glo, Starbase]));
        foreach (string name in ground.Names)
        {
            int min = ground.Info(name).MinLevel;
            foreach (PageKey key in ground.Keys(name))
            {
                Assert.True(ground.Load(name, key) is { Length: PageLayout.PageBytes }, $"{name} {key}");
                Assert.True(key.Level == min || ground.Holds(name, key.Parent), $"{name} {key} has no parent");
            }
        }
    }

    [Test]
    public static void TheFirstLookUnderACraftFindsRealGround()
    {
        (string Name, Vec3d Dir, double Min, double Max)[] pads =
        [
            ("LC-39B", CubeMap.LatLonToDirection(28.62716, -80.62085), 1, 20), ("SLC-41", CubeMap.LatLonToDirection(28.58341, -80.58303), 1, 20),
            ("SLC-40", CubeMap.LatLonToDirection(28.56197, -80.57718), 1, 20), ("Starbase Pad A", PadA, 2.85, 2.95),
        ];
        foreach (var (name, dir, min, max) in pads)
        {
            using var game = new Game();
            var sw = Stopwatch.StartNew();
            // As the game places a craft: the four corners of its bottom, the highest counts.
            double top = double.NegativeInfinity;
            foreach (double e in (double[])[-6, 6])
            foreach (double n in (double[])[-6, 6])
            {
                var (h, c) = game.At(Offset(dir, e, n));
                Assert.Near(1, c, 1e-6, name);
                top = Math.Max(top, h);
            }
            double ms = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine($"    {name}: {top:F2} m, four corners from a cold start in {ms:F1} ms");
            Assert.True(top >= min && top <= max, $"{name} at {top}");
            Assert.Equal(15, game.Field.FinestLevelAt(dir));
            Assert.AtMost(500, ms, name);
        }
    }

    [Test]
    public static void StreamingMovesNothingUnderACraftOnThePad()
    {
        using var game = new Game();
        Vec3d pad = PadGround.CapeDirection, slc40 = CubeMap.LatLonToDirection(28.56197, -80.57718);
        // On the survey nothing of the streamed layers can be felt, so the coast need not wait; elsewhere finer lidar would be, so it waits.
        Assert.True(game.Field.ShieldedAbove(pad, 60, 100) && game.Field.ShieldedAbove(pad, 50, 100));
        Assert.False(game.Field.ShieldedAbove(pad, 61, 100));
        Assert.False(game.Field.ShieldedAbove(slc40, 60, 100));
        Assert.True(game.Field.ShieldedAbove(slc40, 50, 100), "30 m pages under lidar");
        var before = game.At(slc40);
        Assert.Equal(0, game.Dep.Publish(game.Ground.Keys(Lidar)).Count);
        // The page cache joins later, with whatever it holds: the pages that came with the mod stay.
        var other = new byte[PageLayout.PageBytes];
        for (int t = 0; t < other.Length; t += 4) HeightCodec.Write(other.AsSpan(t, 4), HeightCodec.Encode(50, 1));
        game.Dep.Loader = game.Ground.Over(Lidar, _ => other);
        using var fresh = new HeightPageStore(game.Set);
        Assert.True(new HeightField(game.Set, fresh) { Active = true }.TrySample(slc40, out float h, out _));
        Assert.Equal(before.H, h);
    }

    [Test]
    public static void ASaveGetsItsOldGroundBackAndLaterTheNew()
    {
        using var game = new Game();
        Vec3d dir = CubeMap.LatLonToDirection(28.56197, -80.57718);
        var now = game.At(dir);
        var near = game.Ground.Keys(Lidar).Where(k => k == PageKey.FromDirection(dir, k.Level)).ToList();
        Assert.Equal(5, near.Count);
        game.Dep.Replace(near, []);
        Assert.Equal(11, game.Field.FinestLevelAt(dir));
        Assert.False(game.Field.ShieldedAbove(dir, 50, 100), "with the lidar taken back, the 30 m ground is guarded too");
        game.Dep.Publish(near);
        Assert.Equal(now, game.At(dir));
    }

    [Test]
    public static void TheGroundHasNoStepsWhereTheDetailChanges()
    {
        using var game = new Game();
        // Out of SLC-40's 1 m disc over the 5 m ground, and out of the embedded survey at LC-39A, a metre at a time.
        foreach (var (name, centre, from, to) in ((string, Vec3d, double, double)[])
            [("SLC-40", CubeMap.LatLonToDirection(28.56197, -80.57718), 500, 1300), ("LC-39A", PadGround.CapeDirection, 300, 1300)])
        foreach (var (e, n) in ((double, double)[])[(-1, 0), (0, 1), (0, -1)])
        {
            float last = float.NaN;
            int level = 15;
            for (double m = from; m <= to; m++)
            {
                Vec3d p = Offset(centre, e * m, n * m);
                var (h, c) = game.At(p);
                if (c < 1) { last = float.NaN; continue; }
                int at = game.Dep.FinestPublished(CubeMap.DirectionToFaceUv(p, out double u, out double v), u, v);
                if (at != level && !float.IsNaN(last)) Assert.Near(last, h, 0.75, $"{name}, {m} m towards ({e}, {n}), L{level} to L{at}");
                (last, level) = (h, at);
            }
        }
    }

    [Test]
    public static void WhatIsDrawnIsWhatACraftStandsOn()
    {
        using var game = new Game();
        var tile = new byte[ClipmapLayout.TileBytes];
        var composer = new ClipmapComposer(game.Set, game.Store);
        foreach (Vec3d centre in (Vec3d[])[PadA, CubeMap.LatLonToDirection(28.56197, -80.57718)])
        {
            int face = CubeMap.DirectionToFaceUv(centre, out double cu, out double cv);
            int x0 = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(cu, 15)), y0 = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(cv, 15));
            Assert.True(composer.ComposeTile(15, face, x0, y0, tile, pinnedOnly: false));
            for (int j = 4; j < ClipmapLayout.TileSize; j += 37)
            for (int i = 4; i < ClipmapLayout.TileSize; i += 37)
            {
                uint code = HeightCodec.Read(tile.AsSpan((j * ClipmapLayout.TileSize + i) * 4, 4));
                var (h, c) = game.At(CubeMap.FaceUvToDirection(face, HeightLevelMath.TexelCentre(x0 + i, 15), HeightLevelMath.TexelCentre(y0 + j, 15)));
                Assert.Near(c, HeightCodec.DecodeCoverage(code), 0.002);
                if (c > 0.01) Assert.Near(h, HeightCodec.DecodeHeight(code), 0.01);
            }
        }
    }

    [Test]
    public static void StarbaseEndsInASlopeAndOtherPlacesHaveNothing()
    {
        using var game = new Game();
        Assert.Near(1, game.At(Offset(PadA, -9900, 0)).C, 1e-6);
        Assert.Near(0.5, game.At(Offset(PadA, -10250, 0)).C, 0.02);
        Assert.Near(0, game.At(Offset(PadA, -10600, 0)).C, 1e-6);
        Assert.Near(0, game.At(CubeMap.LatLonToDirection(34.632054, -120.610651)).C, 1e-6, "Vandenberg");
        Assert.Near(0, game.At(CubeMap.LatLonToDirection(51.5, 0)).C, 1e-6, "London");
    }

    [Test]
    public static void ADamagedLayerIsLeftOutAndAFullOneWins()
    {
        string copy = Path.Combine(Path.GetTempPath(), "es-ground-" + Guid.NewGuid().ToString("N"));
        try
        {
            string glo = Path.Combine(copy, "cape", Glo), site = Path.Combine(copy, "starbase", Starbase);
            foreach (string dir in (string[])[glo, site])
            {
                string from = Path.Combine(Folder(), Path.GetRelativePath(copy, dir));
                foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                {
                    string to = Path.Combine(dir, Path.GetRelativePath(from, f));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(f, to);
                }
            }
            string pack = Path.Combine(glo, "f3", "L10.pack");
            File.WriteAllBytes(pack, File.ReadAllBytes(pack)[..2000]);
            var log = new List<string>();
            using (var ground = BundledGround.Open(copy, _ => false, log.Add))
                Assert.True(ground.Names.SequenceEqual([Starbase]) && log.Count == 1 && log[0].Contains(Glo), string.Join("; ", log));
            using (var ground = BundledGround.Open(copy, n => n == Starbase, log.Add))
                Assert.False(ground.Names.Any());
            using (var ground = BundledGround.Open(Path.Combine(copy, "nothing"), _ => false, log.Add))
                Assert.False(ground.Names.Any());
        }
        finally
        {
            if (Directory.Exists(copy)) Directory.Delete(copy, true);
        }
    }
}

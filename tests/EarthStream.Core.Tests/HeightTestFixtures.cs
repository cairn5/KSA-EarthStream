using EarthStream.Core.Heights;
using EarthStream.Core.Packs;

namespace EarthStream.Core.Tests;

/// <summary>
/// Synthetic height layers written from the spec (format.md §3c), so the readers are tested without the baker.
/// Every texel, gutters included, is the field at its own texel centre on the face's extended plane: the same rule the
/// baker follows, so gutters equal their neighbours' payload exactly.
/// </summary>
internal static class HeightTestFixtures
{
    public const int Face = 3;

    internal sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "EarthStreamTests", Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public string Sub(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    public static LayerInfo Info(string name, int min, int max, int priority = 100) => new()
    {
        Name = name, Kind = LayerInfo.KindHeight, MinLevel = min, MaxLevel = max, Priority = priority,
        HeightCoding = new LayerInfo.HeightCodingInfo { Name = HeightCodec.Name, StepM = HeightCodec.StepM, ZeroCode = HeightCodec.ZeroCode },
    };

    /// <summary>The page of (face, level) at every texel centre of which <paramref name="field"/> is evaluated.</summary>
    public static byte[] Page(PageKey key, Func<Vec3d, (double H, double C)> field)
    {
        var rgba = new byte[PageLayout.PageBytes];
        for (int row = 0; row < PageLayout.PageSize; row++)
        {
            double v = PageLayout.TexelCentre(key.Level, key.Y, row);
            for (int col = 0; col < PageLayout.PageSize; col++)
            {
                double u = PageLayout.TexelCentre(key.Level, key.X, col);
                var (h, c) = field(CubeMap.FaceUvToCubePoint(key.Face, u, v).Normalized());
                HeightCodec.Write(rgba.AsSpan((row * PageLayout.PageSize + col) * 4, 4), HeightCodec.Encode(h, c));
            }
        }
        return rgba;
    }

    /// <summary>Writes a layer; pages in <paramref name="corrupt"/> get a blob that does not inflate.</summary>
    public static PackLayer Write(string dir, LayerInfo info, IEnumerable<PageKey> keys, Func<Vec3d, (double H, double C)> field,
        ISet<PageKey>? corrupt = null)
    {
        var pages = keys.Distinct().Select(k => corrupt?.Contains(k) == true
            ? new PackWriter.Page(k, [0x12, 0x34, 0x56, 0x78, 0x9A], false)
            : PackWriter.FromRgba(k, Page(k, field)));
        PackWriter.WriteLayer(dir, info, pages);
        return PackLayer.Open(dir);
    }

    /// <summary>Every page of <paramref name="level"/> on <paramref name="face"/> that meets the uv box.</summary>
    public static IEnumerable<PageKey> Covering(int face, int level, double u0, double v0, double u1, double v1)
    {
        int n = 1 << level;
        int x0 = (int)Math.Floor(u0 * n), x1 = (int)Math.Min(n - 1, Math.Ceiling(u1 * n) - 1);
        int y0 = (int)Math.Floor(v0 * n), y1 = (int)Math.Min(n - 1, Math.Ceiling(v1 * n) - 1);
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
            yield return new PageKey(face, level, x, y);
    }

    /// <summary>Starbase (OLM A) on face 3.</summary>
    public static (double U, double V) StarbaseUv()
    {
        CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(25.9969, -97.1549), out double u, out double v);
        return (u, v);
    }

    /// <summary>
    /// The ramp layer: an L12 page R at Starbase with all its ancestors (L5..L12), all of R at L13 and L14, and the
    /// left half of R at L15 (the level-availability border runs down the middle). Height is linear in face uv
    /// around -95 m (a sea bed), so bilinear reproduces it exactly at every level; coverage is 1.
    /// </summary>
    public sealed class Ramp
    {
        public const double SlopeU = 1e5, SlopeV = 6e4, BaseM = -95.0;
        public readonly double U0, V0, U1, V1, UMid, Uc, Vc;
        public readonly PackLayer Layer;
        public readonly List<PageKey> Keys = new();

        public Ramp(string dir, ISet<PageKey>? corrupt = null)
        {
            var (su, sv) = StarbaseUv();
            const double r = 1.0 / 4096;
            U0 = Math.Floor(su / r) * r; V0 = Math.Floor(sv / r) * r; U1 = U0 + r; V1 = V0 + r;
            UMid = U0 + r / 2; Uc = UMid; Vc = V0 + r / 2;
            for (int l = 5; l <= 14; l++) Keys.AddRange(Covering(Face, l, U0, V0, U1, V1));
            Keys.AddRange(Covering(Face, 15, U0, V0, UMid, V1));
            Layer = Write(dir, Info("ramp", 5, 15), Keys, Field, corrupt);
        }

        public double Height(double u, double v) => BaseM + SlopeU * (u - Uc) + SlopeV * (v - Vc);

        public (double H, double C) Field(Vec3d dir)
        {
            CubeMap.DirectionToUvOnFace(dir, Face, out double u, out double v);
            return (Height(u, v), 1.0);
        }

        public Vec3d Dir(double u, double v) => CubeMap.FaceUvToDirection(Face, u, v);
    }

    /// <summary>One store and field over a set, with the field switched on.</summary>
    public static (HeightLayerSet Set, HeightPageStore Store, HeightField Field) Open(params PackLayer[] layers)
    {
        var set = HeightLayerSet.Open(layers);
        var store = new HeightPageStore(set);
        var field = new HeightField(set, store) { Active = true };
        return (set, store, field);
    }
}
